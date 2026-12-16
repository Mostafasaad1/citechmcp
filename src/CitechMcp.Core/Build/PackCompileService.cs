using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Build
{
    /// <summary>
    /// Service behind the <c>pack_project</c> and <c>compile_project</c>
    /// tools (ADR 0010):
    ///
    /// <list type="bullet">
    /// <item><b>Native DBF Pack (<c>pack_project</c>)</b>: compacts all
    /// dBASE III <c>*.dbf</c> tables in the Project directory directly via
    /// <see cref="DbfTableFile"/> (removing logically deleted <c>0x2A</c>
    /// rows), swaps each modified table atomically via
    /// <see cref="File.Replace(string, string, string)"/>, and deletes
    /// stale <c>*.ndx</c> index files — behind <b>System Project</b> block,
    /// <b>Studio Lockout</b>, per-Project write lock, and external
    /// <b>Snapshot Backups</b>. This eliminates the Citect 2018 R2 Catch-22
    /// where launching <c>CtDraw32.exe</c> spawns <c>CitectIDE.exe</c> and
    /// triggers Studio Lockout.</item>
    /// <item><b>Compile (<c>compile_project</c>)</b>: invokes
    /// <see cref="IGraphicsBuilderBridge.ProjectCompile"/>, then checks
    /// <c>Errlog.dbf</c> via <see cref="ErrlogDbfReader"/> so compile
    /// errors are surfaced with structured <b>Compile Diagnostics</b> and
    /// <c>success:false</c> even when Graphics Builder COM returns
    /// <c>S_OK</c>.</item>
    /// </list>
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
            public int RemovedRecords;
            public int RemovedIndexes;
            public List<string> RebuiltIndexes = new List<string>();
            public List<string> RebuildWarnings = new List<string>();
        }


        // ------------------------------------------------------------------
        // pack_project (native DBF compaction — no COM required)
        // ------------------------------------------------------------------

        public ToolResult PackProject(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            ThrowIfSystemProject(projectName);
            ThrowIfStudioRunning(projectName);
            ThrowIfRuntimeRunning(projectName);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string directory = ResolveProjectDirectoryOrThrow(projectName);
                PackSnapshot snapshot = ExecuteNativeDbfPack(projectName, directory);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "operation_id", snapshot.OperationId },
                    { "packed_files", snapshot.PackedFiles.Cast<object>().ToList() },
                    { "packed_count", snapshot.PackedFiles.Count },
                    { "removed_records", snapshot.RemovedRecords },
                    { "removed_indexes", snapshot.RemovedIndexes },
                    { "indexes_rebuilt", snapshot.RebuiltIndexes.Cast<object>().ToList() },
                    { "indexes_rebuilt_count", snapshot.RebuiltIndexes.Count },
                    { "backups", snapshot.Backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data, snapshot.RebuildWarnings);
            }
        }

        // ------------------------------------------------------------------
        // compile_project
        // ------------------------------------------------------------------

        public ToolResult CompileProject(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            bool packFirst = TopologyToolArguments.GetBool(arguments, "pack_first", false);
            bool forceFull = TopologyToolArguments.GetBool(arguments, "force_full", false);

            ThrowIfSystemProject(projectName);
            if (packFirst || forceFull)
            {
                // Studio Lockout and Runtime Lockout guard the Pack phase
                // (ticket #19: runtime_lockout) and, for force_full, the
                // *.RDB deletion below (Issue #82: deleting compiled
                // binaries under a live Studio/Runtime would race it),
                // in the order system-block -> studio_lockout ->
                // runtime_lockout -> write lock; a plain Compile itself
                // is never lockout-blocked.
                //
                // Issue #83 live-gate hardening: the lockout probe here
                // is companion-aware AND verified-Builder-aware.
                // Compile dispatches through the resident Graphics
                // Builder: in the standalone shape its CitectIDE
                // Project Editor companion is a CtDraw32 child (not an
                // independent Studio, ticket #61 probe), and in the
                // Studio-first shape the IDE is the Builder's parent
                // host — the very session whose Builder COM dispatch
                // compiles (live-proven lane). With the plain probe,
                // pack_first/force_full could run in neither shape
                // live. So: companion IDE passes outright, and an
                // IDE-parented Builder passes only when the bridge
                // bind-only verification proves that resident Builder
                // has THIS Project selected (checked before any pack
                // or .RDB deletion). Any other Studio still blocks;
                // pack_project keeps the plain probe (its DBF rewrites
                // must never race a resident Builder session).
                ThrowIfStudioRunningForCompile(projectName);
                ThrowIfRuntimeRunning(projectName);
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string projectDirectory = TryResolveProjectDirectory(projectName);

                PackSnapshot snapshot = null;
                if (packFirst)
                {
                    string directory = ResolveProjectDirectoryOrThrow(projectName);
                    projectDirectory = directory;
                    try
                    {
                        snapshot = ExecuteNativeDbfPack(projectName, directory);
                    }
                    catch (ToolException ex)
                    {
                        throw AugmentPackFailure(ex, projectName, snapshot, packFirst: true);
                    }
                }

                // Issue #82 (ADR-0025 Probe 2): force_full deletes the
                // Project ROOT *.RDB binaries (only those — never
                // .DBF/.NDX/.CTG/.CI/PROJECT.CIT or subdirectories)
                // inside the per-Project write lock, after the Studio/
                // Runtime Lockout guards above, so the compile below
                // must regenerate them. The count rides the response.
                int deletedRdbCount = 0;
                if (forceFull)
                {
                    if (projectDirectory == null)
                    {
                        projectDirectory = ResolveProjectDirectoryOrThrow(projectName);
                    }

                    deletedRdbCount = DeleteRootRdbFiles(projectDirectory);
                }

                // Capture Errlog.dbf timestamp prior to compiling so stale
                // diagnostics from an earlier run are not mistaken for new ones.
                DateTime? preCompileErrlogUtc = projectDirectory != null
                    ? ErrlogDbfReader.TryGetLastWriteUtc(projectDirectory)
                    : null;

                CompileReport report;
                try
                {
                    report = RequireBridge().ProjectCompile(projectName, forceFull);
                }
                catch (ToolException ex)
                {
                    throw AugmentCompileFailure(ex, projectName, packFirst, snapshot, forceFull, deletedRdbCount, projectDirectory);
                }

                if (report == null)
                {
                    Dictionary<string, object> nullDetails = new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "pack_first", packFirst },
                        { "packed", packFirst },
                        { "force_full", forceFull },
                        { "force_full_applied", forceFull },
                        { "deleted_rdb_count", deletedRdbCount },
                        { "rdb_count", CountRootRdbFiles(projectDirectory) }
                    };
                    AddPackManifest(nullDetails, snapshot);
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Builder bridge returned no compile report for Project '" + projectName + "'.",
                        nullDetails);
                }

                IReadOnlyList<CompileDiagnostic> diagnostics = ResolveDiagnostics(report);
                string rawText = report.RawOutput ?? string.Empty;

                // ADR 0010: always merge structured diagnostics persisted by
                // CtCmp32.exe into Errlog.dbf (ProjectCompile() returns S_OK
                // on dispatch even when compilation fails, and bridge window
                // text may carry only part of the picture). Dedupe on the
                // diagnostic identity so bridge-parsed duplicates don't double.
                if (projectDirectory != null)
                {
                    string errlogRaw;
                    List<CompileDiagnostic> errlogDiagnostics =
                        ErrlogDbfReader.ReadDiagnostics(projectDirectory, preCompileErrlogUtc, out errlogRaw);
                    if (errlogDiagnostics.Count > 0)
                    {
                        var merged = new List<CompileDiagnostic>(diagnostics);
                        var seen = new HashSet<string>(
                            merged.Select(DiagnosticKey), StringComparer.OrdinalIgnoreCase);
                        int added = 0;
                        foreach (CompileDiagnostic errlogDiagnostic in errlogDiagnostics)
                        {
                            if (seen.Add(DiagnosticKey(errlogDiagnostic)))
                            {
                                merged.Add(errlogDiagnostic);
                                added++;
                            }
                        }

                        if (added > 0)
                        {
                            diagnostics = merged;
                            if (string.IsNullOrWhiteSpace(rawText))
                            {
                                rawText = errlogRaw;
                            }
                            else if (!string.IsNullOrWhiteSpace(errlogRaw))
                            {
                                rawText = rawText.TrimEnd() + global::System.Environment.NewLine + errlogRaw;
                            }
                        }
                    }
                }

                // ADR-0025 Probe 2: on a clean full compile CtCmp32
                // leaves Errlog.dbf untouched (mtime does not advance),
                // so ErrlogDbfReader's stale-mtime read above correctly
                // yields zero diagnostics and the verdict rests on the
                // bridge report plus the re-counted *.RDB binaries —
                // never on Errlog.dbf mtime for force_full.
                bool hasBlockingErrors = ErrlogDbfReader.HasBlockingErrors(diagnostics);
                bool success = report.Passed && !hasBlockingErrors;
                int rdbCount = CountRootRdbFiles(projectDirectory);
                string forceFullNoRdbReason = null;
                if (forceFull && !hasBlockingErrors && rdbCount == 0)
                {
                    forceFullNoRdbReason = "force_full_no_rdb_emitted";
                    success = false;
                    var augmented = new List<CompileDiagnostic>(diagnostics);
                    augmented.Add(new CompileDiagnostic
                    {
                        Severity = "ERROR",
                        Message = "Force full compile completed without emitting any .RDB files (rdb_count=0); "
                            + "no compiled binaries were produced for Project '" + projectName + "'.",
                        Table = null,
                        Record = null,
                        Field = null,
                        Code = null,
                        Context = null
                    });
                    diagnostics = augmented;
                }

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
                    { "success", success },
                    { "pack_first", packFirst },
                    { "packed", packFirst },
                    { "force_full", forceFull },
                    { "force_full_applied", forceFull },
                    { "rdb_count", rdbCount },
                    { "deleted_rdb_count", deletedRdbCount },
                    { "diagnostics", diagnosticRows },
                    { "diagnostic_count", diagnosticRows.Count },
                    { "raw_text", rawText }
                };
                if (forceFullNoRdbReason != null)
                {
                    data["reason"] = forceFullNoRdbReason;
                }
                AddPackManifest(data, snapshot);
                return ToolResult.Success(data,
                    snapshot != null ? snapshot.RebuildWarnings : null);
            }
        }

        // ------------------------------------------------------------------
        // Native DBF Pack implementation (validate -> snapshot -> compact -> .ndx)
        // ------------------------------------------------------------------

        private PackSnapshot ExecuteNativeDbfPack(string projectName, string projectDirectory)
        {
            List<string> dbfFiles = Directory.GetFiles(projectDirectory)
                .Where(file => string.Equals(Path.GetExtension(file), ".dbf", StringComparison.OrdinalIgnoreCase))
                .OrderBy(file => Path.GetFileName(file), StringComparer.OrdinalIgnoreCase)
                .ThenBy(file => Path.GetFileName(file), StringComparer.Ordinal)
                .ToList();

            // Pre-parse all .dbf tables in memory before writing anything.
            var parsedTables = new List<Tuple<string, string, DbfTableFile, int>>();
            foreach (string filePath in dbfFiles)
            {
                string fileName = Path.GetFileName(filePath);
                DbfTableFile table;
                try
                {
                    table = DbfTableFile.ReadFromFile(filePath);
                }
                catch (Exception ex)
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Cannot pack table '" + fileName + "' in Project '" + projectName + "': " + ex.Message,
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "table", fileName },
                            { "reason", "dbf_parse_failed" }
                        });
                }

                int deletedCount = table.Records.Count(r => r != null && r.IsDeleted);
                parsedTables.Add(Tuple.Create(filePath, fileName, table, deletedCount));
            }

            // Snapshot every .dbf file externally under one operation_id.
            PackSnapshot snapshot = SnapshotAllDbfFiles(projectName, projectDirectory, dbfFiles);

            // Rewrite only tables that actually contained logically deleted rows.
            var rewrittenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string, DbfTableFile, int> item in parsedTables)
            {
                if (item.Item4 <= 0)
                {
                    continue;
                }

                item.Item3.Records.RemoveAll(r => r != null && r.IsDeleted);
                WriteTableAtomically(item.Item3, item.Item1, projectDirectory, item.Item2);
                snapshot.RemovedRecords += item.Item4;
                rewrittenStems.Add(Path.GetFileNameWithoutExtension(item.Item2));
            }

            // Remove ONLY the stale .ndx indexes of rewritten tables
            // (ticket #17 Phase M live evidence): deleting every .ndx in
            // the Project directory also destroyed Builder form indexes
            // (pg*.NDX) that no table rewrite touched, leaving a
            // relaunched Builder stuck on "Get Fields Info / Cannot open
            // file" modals. Unrewritten tables keep their indexes; the
            // vendor rebuilds rewritten tables' indexes on next use.
            foreach (string ndxFile in Directory.GetFiles(projectDirectory)
                .Where(file => string.Equals(Path.GetExtension(file), ".ndx", StringComparison.OrdinalIgnoreCase))
                .Where(file => rewrittenStems.Contains(Path.GetFileNameWithoutExtension(file))))
            {
                File.Delete(ndxFile);
                snapshot.RemovedIndexes++;
            }

            RebuildMissingIndexes(projectName, projectDirectory, parsedTables, rewrittenStems, snapshot);
            return snapshot;
        }

        /// <summary>
        /// ADR 0011: after compaction, recreate `.ndx` indexes via the
        /// injected vendor rebuilder for (a) tables rewritten by this
        /// pack whose stale index was just removed and (b) known-key
        /// tables whose index is missing for any reason (earlier Core
        /// writes delete stale indexes per ADR 0003 — e.g. VARIABLE.NDX
        /// after a tag upsert). The vendor tool's unit of work is one
        /// file + key column (live-proved Phase N), so the candidate set
        /// is computed here and executed through the seam. Failures are
        /// warnings on the pack result, never pack errors: compile then
        /// surfaces any still-missing index structurally as F4019.
        /// </summary>
        private void RebuildMissingIndexes(
            string projectName,
            string projectDirectory,
            List<Tuple<string, string, DbfTableFile, int>> parsedTables,
            HashSet<string> rewrittenStems,
            PackSnapshot snapshot)
        {
            IProjectIndexRebuilder rebuilder = _context != null ? _context.IndexRebuilder : null;
            if (rebuilder == null)
            {
                return;
            }

            var existingNdxStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string ndxFile in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetExtension(ndxFile), ".ndx", StringComparison.OrdinalIgnoreCase))
                {
                    existingNdxStems.Add(Path.GetFileNameWithoutExtension(ndxFile));
                }
            }

            var requests = new List<IndexRebuildRequest>();
            var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string, DbfTableFile, int> item in parsedTables)
            {
                string stem = Path.GetFileNameWithoutExtension(item.Item2);
                if (!seenStems.Add(stem))
                {
                    continue;
                }

                bool needsIndex = rewrittenStems.Contains(stem) || !existingNdxStems.Contains(stem);
                string keyColumn;
                if (!needsIndex || !ProjectIndexHelper.TryGetKeyColumn(stem, out keyColumn))
                {
                    continue;
                }

                requests.Add(new IndexRebuildRequest(item.Item2, keyColumn));
            }

            if (requests.Count == 0)
            {
                return;
            }

            IndexRebuildResult result;
            try
            {
                result = rebuilder.RebuildIndexes(projectDirectory, requests);
            }
            catch (Exception ex)
            {
                snapshot.RebuildWarnings.Add(
                    "Index rebuild failed for Project '" + projectName + "': " + ex.Message
                    + " (compile may report F4019 until indexes are rebuilt).");
                return;
            }

            if (result == null)
            {
                return;
            }

            snapshot.RebuiltIndexes.AddRange(result.RebuiltIndexes);
            foreach (IndexRebuildFailure failure in result.Failures)
            {
                snapshot.RebuildWarnings.Add(
                    "Index rebuild failed for '" + failure.DbfFileName + "': " + failure.Reason
                    + " (compile may report F4019 until indexes are rebuilt).");
            }
        }

        private static void WriteTableAtomically(
            DbfTableFile table,
            string targetFilePath,
            string projectDirectory,
            string actualFileName)
        {
            byte[] bytes = table.ToBytes();
            string tempPath = Path.Combine(
                projectDirectory,
                actualFileName + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(targetFilePath))
                {
                    File.Replace(tempPath, targetFilePath, null);
                }
                else
                {
                    File.Move(tempPath, targetFilePath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup; the swapped target is already durable.
                }
            }
        }

        // ------------------------------------------------------------------
        // Diagnostics resolution
        // ------------------------------------------------------------------

        /// <summary>
        /// Issue #82 (ADR-0025 Probe 2): deletes only Project-root
        /// <c>*.RDB</c> files (case-insensitive extension, never
        /// recursive) and returns how many were removed. Callers run
        /// this inside the per-Project write lock after the Studio/
        /// Runtime Lockout guards, immediately before compiling.
        /// </summary>
        private static int DeleteRootRdbFiles(string projectDirectory)
        {
            int deleted = 0;
            foreach (string file in RootRdbFiles(projectDirectory))
            {
                File.Delete(file);
                deleted++;
            }

            return deleted;
        }

        /// <summary>Count of Project-root <c>*.RDB</c> files (case-insensitive); 0 when the directory is unknown.</summary>
        private static int CountRootRdbFiles(string projectDirectory)
        {
            return RootRdbFiles(projectDirectory).Count;
        }

        private static List<string> RootRdbFiles(string projectDirectory)
        {
            var files = new List<string>();
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return files;
            }

            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetExtension(file), ".RDB", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(file);
                }
            }

            return files;
        }

        private static IReadOnlyList<CompileDiagnostic> ResolveDiagnostics(CompileReport report)
        {
            if (report.Diagnostics != null && report.Diagnostics.Count > 0)
            {
                return report.Diagnostics;
            }

            return CompileDiagnosticParser.Parse(report.RawOutput);
        }

        private static string DiagnosticKey(CompileDiagnostic diagnostic)
        {
            if (diagnostic == null)
            {
                return string.Empty;
            }

            return string.Join("|", new[]
            {
                diagnostic.Severity ?? string.Empty,
                diagnostic.Code ?? string.Empty,
                diagnostic.Table ?? string.Empty,
                diagnostic.Record ?? string.Empty,
                diagnostic.Field ?? string.Empty,
                diagnostic.Message ?? string.Empty
            });
        }

        // ------------------------------------------------------------------
        // Guards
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

        /// <summary>
        /// Studio Lockout for the compile lane only (Issue #83):
        /// passes when no independent Studio runs (companion-aware
        /// probe), and also when the resident Graphics Builder is
        /// bind-only-verified to have THIS Project selected — the
        /// Studio-first host session the compile dispatches through.
        /// Verification never launches Builder and runs before any
        /// pack/.RDB side effect. Mirrors
        /// <see cref="ThrowIfStudioRunning"/>'s fail-closed
        /// host-missing behaviour and error shape.
        /// </summary>
        private void ThrowIfStudioRunningForCompile(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Pack/Compile tools require a host environment, which is not configured.");
            }

            if (!_context.HostEnvironment.IsCitectStudioRunningOutsideGraphicsBuilder())
            {
                return;
            }

            bool verified = false;
            try
            {
                verified = _context.GraphicsBuilder != null
                    && _context.GraphicsBuilder.VerifyActiveProject(projectName);
            }
            catch (Exception)
            {
                verified = false;
            }

            if (verified)
            {
                return;
            }

            throw new ToolException(
                ToolErrorCode.StudioLockout,
                "Citect Studio is running; Pack rewrites configuration tables and is blocked (Studio Lockout).",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "reason", "studio_running" }
                });
        }

        private void ThrowIfRuntimeRunning(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Pack/Compile tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; Pack rewrites configuration tables and is blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" }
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
                    "Compile tools require a Graphics Builder bridge, which is not configured.");
            }

            return _context.GraphicsBuilder;
        }

        private string TryResolveProjectDirectory(string projectName)
        {
            try
            {
                string dir = _context != null && _context.HostEnvironment != null
                    ? _context.HostEnvironment.ResolveProjectDirectory(projectName)
                    : null;
                return !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) ? dir : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private string ResolveProjectDirectoryOrThrow(string projectName)
        {
            string directory = TryResolveProjectDirectory(projectName);
            if (directory == null)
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
        // Snapshot Backup of all *.dbf files
        // ------------------------------------------------------------------

        private PackSnapshot SnapshotAllDbfFiles(string projectName, string projectDirectory, List<string> dbfFiles)
        {
            var snapshot = new PackSnapshot
            {
                OperationId = Guid.NewGuid().ToString("N")
            };
            string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);

            string backupDirectory = Path.Combine(ResolveBackupsRoot(), projectName.Trim());
            Directory.CreateDirectory(backupDirectory);

            foreach (string file in dbfFiles)
            {
                string actualFileName = Path.GetFileName(file);
                string candidate = SnapshotBackupStore.CopySnapshot(file, backupDirectory, actualFileName, snapshot.OperationId, operationTimestamp);
                snapshot.PackedFiles.Add(actualFileName);
                snapshot.Backups.Add(candidate);
            }

            SnapshotBackupStore.PruneSources(backupDirectory, snapshot.PackedFiles);
            return snapshot;
        }

        // ------------------------------------------------------------------
        // Failure augmentation
        // ------------------------------------------------------------------

        private static void AddPackManifest(Dictionary<string, object> target, PackSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            target["operation_id"] = snapshot.OperationId;
            target["packed_files"] = snapshot.PackedFiles.Cast<object>().ToList();
            target["removed_records"] = snapshot.RemovedRecords;
            target["removed_indexes"] = snapshot.RemovedIndexes;
            target["indexes_rebuilt"] = snapshot.RebuiltIndexes.Cast<object>().ToList();
            target["indexes_rebuilt_count"] = snapshot.RebuiltIndexes.Count;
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

        private static ToolException AugmentCompileFailure(
            ToolException ex, string projectName, bool packFirst, PackSnapshot snapshot,
            bool forceFull = false, int deletedRdbCount = 0, string projectDirectory = null)
        {
            if (snapshot == null && !packFirst && !forceFull)
            {
                return ex;
            }

            Dictionary<string, object> details = FlattenDetails(ex.Details);
            details["project_name"] = projectName;
            details["pack_first"] = packFirst;
            details["packed"] = snapshot != null;
            details["force_full"] = forceFull;
            details["force_full_applied"] = forceFull;
            details["deleted_rdb_count"] = deletedRdbCount;
            details["rdb_count"] = CountRootRdbFiles(projectDirectory);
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
