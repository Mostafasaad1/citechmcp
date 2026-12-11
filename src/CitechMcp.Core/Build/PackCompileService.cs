using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Build
{
    /// <summary>
    /// Service behind the <c>pack_project</c> and <c>compile_project</c>
    /// tools (stories 23–25): explicit <b>Pack</b> and Graphics Builder
    /// compile over the <see cref="IGraphicsBuilderBridge"/> seam, behind
    /// the same write-guard family as the DBF tools (per-service duplication
    /// of the lock/backup helpers, as in the existing services).
    ///
    /// Guard order for <c>pack_project</c>: <b>System Project</b> block
    /// (<c>system_project_readonly</c>) → <b>Studio Lockout</b>
    /// (<c>studio_lockout</c>; Pack rewrites tables/indexes, so the
    /// DBF-write rationale applies) → per-<b>Project</b> write lock held for
    /// the whole operation (fail-fast <c>validation_failed</c> +
    /// <c>reason=project_write_lock_held</c>, the #5/#6 pattern) →
    /// <b>Snapshot Backup</b> of every <c>*.dbf</c> file in the Project
    /// directory under one <c>operation_id</c> (#5 naming scheme) → bridge
    /// <c>PackProject</c> under the bridge's same-Project attach rule.
    /// Bridge mismatch/modal/timeout failures propagate with their frozen
    /// codes (details augmented with the snapshot manifest). Nothing else
    /// in the server triggers Pack implicitly.
    ///
    /// <c>compile_project</c> blocks <b>System Projects</b> and holds the
    /// per-Project write lock across the whole call, but <b>Studio Lockout
    /// does not block Compile itself</b> — compiling alongside a running
    /// Citect Studio is the normal Citect workflow; only Pack and DBF
    /// writes are lockout-guarded. With <c>pack_first=true</c> the Pack
    /// phase (including its lockout guard and snapshot) runs first inside
    /// the same lock; a Pack failure aborts the call with that failure
    /// (pack diagnostics in details) and Compile is never invoked.
    /// A compile that ran but failed is data, not a tool error:
    /// <c>ok:true</c> with <c>success:false</c>, structured
    /// <b>Compile Diagnostics</b>, and the raw compile text preserved.
    /// </summary>
    public sealed class PackCompileService
    {
        private readonly ToolContext _context;

        public PackCompileService(ToolContext context)
        {
            _context = context;
        }

        private sealed class PackSnapshot
        {
            public string OperationId;
            public List<string> PackedFiles = new List<string>();
            public List<string> Backups = new List<string>();
        }

        // ------------------------------------------------------------------
        // pack_project
        // ------------------------------------------------------------------

        public ToolResult PackProject(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            ThrowIfSystemProject(projectName);
            ThrowIfStudioRunning(projectName);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string directory = ResolveProjectDirectoryOrThrow(projectName);
                PackSnapshot snapshot = SnapshotAllDbfFiles(projectName, directory);

                try
                {
                    RequireBridge().PackProject(projectName);
                }
                catch (ToolException ex)
                {
                    throw AugmentPackFailure(ex, projectName, snapshot);
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "operation_id", snapshot.OperationId },
                    { "packed_files", snapshot.PackedFiles.Cast<object>().ToList() },
                    { "packed_count", snapshot.PackedFiles.Count },
                    { "backups", snapshot.Backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // compile_project
        // ------------------------------------------------------------------

        public ToolResult CompileProject(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            bool packFirst = TopologyToolArguments.GetBool(arguments, "pack_first", false);

            ThrowIfSystemProject(projectName);
            if (packFirst)
            {
                // Studio Lockout guards the Pack phase only; Compile itself
                // is never lockout-blocked (see class remarks).
                ThrowIfStudioRunning(projectName);
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                PackSnapshot snapshot = null;
                if (packFirst)
                {
                    string directory = ResolveProjectDirectoryOrThrow(projectName);
                    snapshot = SnapshotAllDbfFiles(projectName, directory);
                    try
                    {
                        RequireBridge().PackProject(projectName);
                    }
                    catch (ToolException ex)
                    {
                        // Pack failure aborts: Compile is never called.
                        throw AugmentPackFailure(ex, projectName, snapshot, packFirst: true);
                    }
                }

                CompileReport report;
                try
                {
                    report = RequireBridge().ProjectCompile(projectName);
                }
                catch (ToolException ex)
                {
                    throw AugmentCompileFailure(ex, projectName, packFirst, snapshot);
                }

                if (report == null)
                {
                    Dictionary<string, object> nullDetails = new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "pack_first", packFirst },
                        { "packed", packFirst }
                    };
                    AddPackManifest(nullDetails, snapshot);
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Builder bridge returned no compile report for Project '" + projectName + "'.",
                        nullDetails);
                }

                IReadOnlyList<CompileDiagnostic> diagnostics = ResolveDiagnostics(report);
                List<object> diagnosticRows = new List<object>();
                foreach (CompileDiagnostic diagnostic in diagnostics)
                {
                    if (diagnostic == null)
                    {
                        continue;
                    }

                    diagnosticRows.Add(new Dictionary<string, object>
                    {
                        { "table", diagnostic.Table },
                        { "record", diagnostic.Record },
                        { "field", diagnostic.Field },
                        { "code", diagnostic.Code },
                        { "message", diagnostic.Message },
                        { "severity", diagnostic.Severity },
                        { "context", diagnostic.Context }
                    });
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "success", report.Passed },
                    { "pack_first", packFirst },
                    { "packed", packFirst },
                    { "diagnostics", diagnosticRows },
                    { "diagnostic_count", diagnosticRows.Count },
                    { "raw_text", report.RawOutput ?? string.Empty }
                };
                AddPackManifest(data, snapshot);
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // Diagnostics resolution: bridge-parsed when present, otherwise the
        // tolerant Core parser over the preserved raw text.
        // ------------------------------------------------------------------

        private static IReadOnlyList<CompileDiagnostic> ResolveDiagnostics(CompileReport report)
        {
            if (report.Diagnostics != null && report.Diagnostics.Count > 0)
            {
                return report.Diagnostics;
            }

            return CompileDiagnosticParser.Parse(report.RawOutput);
        }

        // ------------------------------------------------------------------
        // Guards (system block → studio lockout → write lock; lock/studio
        // helpers mirror the #5/#6 services)
        // ------------------------------------------------------------------

        private static string RequireProjectName(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'project_name' must be a single Project name without path separators.", "project_name"))
                        }
                    }));
            }

            return projectName;
        }

        private static void ThrowIfSystemProject(string projectName)
        {
            if (SystemProjectClassifier.IsSystemProject(projectName))
            {
                throw new ToolException(
                    ToolErrorCode.SystemProjectReadonly,
                    "Project '" + projectName + "' is a System Project and is read-only.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "system_project" }
                    });
            }
        }

        private void ThrowIfStudioRunning(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Pack/Compile tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectStudioRunning())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; Pack rewrites configuration tables and is blocked (Studio Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "studio_running" }
                    });
            }
        }

        private ProjectWriteLock AcquireWriteLockOrThrow(string projectName)
        {
            ProjectLockOwnerInfo owner;
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), projectName, out owner);
            if (writeLock == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Project '" + projectName + "' is already being written by another CitechMCP process (write lock held).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "project_write_lock_held" },
                        { "lock_file", owner != null ? owner.LockFilePath : null },
                        { "owner_pid", owner != null && owner.OwnerPid.HasValue ? (object)owner.OwnerPid.Value : null },
                        { "owner_timestamp", owner != null ? owner.OwnerTimestamp : null },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "The per-Project write lock is held by another process; retry after it completes.", "project_name"))
                        }
                    });
            }

            return writeLock;
        }

        private IGraphicsBuilderBridge RequireBridge()
        {
            if (_context == null || _context.GraphicsBuilder == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Pack/Compile tools require a Graphics Builder bridge, which is not configured.");
            }

            return _context.GraphicsBuilder;
        }

        private string ResolveProjectDirectoryOrThrow(string projectName)
        {
            string directory = null;
            try
            {
                directory = _context != null && _context.HostEnvironment != null
                    ? _context.HostEnvironment.ResolveProjectDirectory(projectName)
                    : null;
            }
            catch (Exception)
            {
                directory = null;
            }

            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectName + "' was not found.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "project_directory_not_found" }
                    });
            }

            return directory;
        }

        // ------------------------------------------------------------------
        // Snapshot Backup of all *.dbf files (one operation_id, #5 naming)
        // ------------------------------------------------------------------

        private PackSnapshot SnapshotAllDbfFiles(string projectName, string projectDirectory)
        {
            var snapshot = new PackSnapshot
            {
                OperationId = Guid.NewGuid().ToString("N")
            };
            string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            string operationToken = snapshot.OperationId.Length >= 8 ? snapshot.OperationId.Substring(0, 8) : snapshot.OperationId;

            List<string> dbfFiles = Directory.GetFiles(projectDirectory)
                .Where(file => string.Equals(Path.GetExtension(file), ".dbf", StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
                .ThenBy(file => Path.GetFileName(file), StringComparer.Ordinal)
                .ToList();

            string backupDirectory = Path.Combine(ResolveBackupsRoot(), projectName.Trim());
            Directory.CreateDirectory(backupDirectory);

            foreach (string file in dbfFiles)
            {
                string actualFileName = Path.GetFileName(file);
                string destination = Path.Combine(
                    backupDirectory,
                    actualFileName + "." + operationTimestamp + "." + operationToken + ".bak");
                int suffix = 2;
                string candidate = destination;
                while (File.Exists(candidate))
                {
                    candidate = Path.Combine(
                        backupDirectory,
                        actualFileName + "." + operationTimestamp + "." + operationToken + "-" + suffix + ".bak");
                    suffix++;
                }

                File.Copy(file, candidate);
                snapshot.PackedFiles.Add(actualFileName);
                snapshot.Backups.Add(candidate);
            }

            return snapshot;
        }

        // ------------------------------------------------------------------
        // Failure augmentation: the original frozen code/message survive;
        // details gain the pack manifest and the nested pack error.
        // ------------------------------------------------------------------

        private static void AddPackManifest(Dictionary<string, object> target, PackSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            target["operation_id"] = snapshot.OperationId;
            target["packed_files"] = snapshot.PackedFiles.Cast<object>().ToList();
            target["backups"] = snapshot.Backups.Cast<object>().ToList();
        }

        private static ToolException AugmentPackFailure(ToolException ex, string projectName, PackSnapshot snapshot, bool packFirst = false)
        {
            Dictionary<string, object> details = FlattenDetails(ex.Details);
            details["project_name"] = projectName;
            details["pack_first"] = packFirst;
            details["packed"] = false;
            details["pack_error"] = new Dictionary<string, object>
            {
                { "code", ex.Code.ToWireString() },
                { "message", ex.Message },
                { "details", ex.Details }
            };
            AddPackManifest(details, snapshot);
            return new ToolException(ex.Code, ex.Message, details);
        }

        private static ToolException AugmentCompileFailure(ToolException ex, string projectName, bool packFirst, PackSnapshot snapshot)
        {
            if (snapshot == null && !packFirst)
            {
                return ex;
            }

            Dictionary<string, object> details = FlattenDetails(ex.Details);
            details["project_name"] = projectName;
            details["pack_first"] = packFirst;
            details["packed"] = snapshot != null;
            details["compile_error"] = new Dictionary<string, object>
            {
                { "code", ex.Code.ToWireString() },
                { "message", ex.Message },
                { "details", ex.Details }
            };
            AddPackManifest(details, snapshot);
            return new ToolException(ex.Code, ex.Message, details);
        }

        private static Dictionary<string, object> FlattenDetails(object original)
        {
            var details = new Dictionary<string, object>();
            IDictionary<string, object> dictionary = original as IDictionary<string, object>;
            if (dictionary != null)
            {
                foreach (KeyValuePair<string, object> pair in dictionary)
                {
                    details[pair.Key] = pair.Value;
                }
            }
            else if (original != null)
            {
                details["bridge_details"] = original;
            }

            return details;
        }

        // ------------------------------------------------------------------
        // Directory resolution (same seams as the #5/#10 services)
        // ------------------------------------------------------------------

        private string ResolveLocksDirectory()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.LocksDirectoryOverride))
            {
                return _context.LocksDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "locks");
        }

        private string ResolveBackupsRoot()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.BackupsDirectoryOverride))
            {
                return _context.BackupsDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "backups");
        }
    }
}
