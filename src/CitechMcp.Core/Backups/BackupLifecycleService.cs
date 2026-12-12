using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Projects;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Backups
{
    /// <summary>
    /// Service behind <c>list_backups</c> and <c>restore_backup</c> (ticket
    /// #13, stories 20/21/31): the <b>Snapshot Backup</b> lifecycle on top of
    /// the per-write snapshots every mutating path already takes.
    ///
    /// Naming/identity decisions:
    /// <list type="bullet">
    /// <item><b>backup_id</b> is the backup filename without <c>.bak</c>, and
    /// is only ever resolved by scanning the scope folders for an exact
    /// filename-stem match — a caller-supplied id is never turned into a
    /// path, so separators/traversal in an id simply never match
    /// (<c>backup_not_found</c>).</item>
    /// <item><b>operation_id in listings</b> is the 8-character token segment
    /// recoverable from disk (first 8 hex chars of the per-call operation
    /// GUID). Full GUIDs only ever existed in write results; grouping by the
    /// token still groups every file of one mutating call.</item>
    /// <item><b>kind</b> is <c>page</c> for files under <c>pages\</c> (named
    /// <c>&lt;pageStem&gt;.ctg.&lt;timestamp&gt;.&lt;operation8&gt;[-N].bak</c> —
    /// the contract later graphics tickets adopt for page snapshots) or for
    /// <c>.ctg</c> sources anywhere, and <c>table</c> otherwise.
    /// Unparseable files in a backup folder are ignored.</item>
    /// <item><b>Registry scope:</b> <c>project_name</c> equal to
    /// <c>__citechmcp_registry__</c> (the only sanctioned use of that reserved
    /// key) lists/restores the <c>MASTER.DBF</c> snapshots in the User root
    /// under the registry lock.</item>
    /// </list>
    ///
    /// Restore is itself a guarded write. Table restores run the DBF guard
    /// chain (System Project block except registry scope, <b>Studio
    /// Lockout</b>, <b>Runtime Lockout</b> (ticket #19), per-Project/registry
    /// write lock, schema sanity against
    /// the current target — skipped when the target is recreated — a
    /// pre-restore <b>Snapshot Backup</b>, atomic swap of the backup bytes,
    /// stale <c>.ndx</c> removal). Page restores deliberately do <b>not</b>
    /// apply <b>Studio Lockout</b> or <b>Runtime Lockout</b>: the lockouts guard Studio's/Runtime's configuration
    /// table cache, while a <c>.ctg</c> swap is a Graphics Builder-session
    /// operation (mirroring Compile, which Studio presence does not block);
    /// the Builder attach/modal/reload checks are its guards instead. Page
    /// restore replaces <c>&lt;Project&gt;\&lt;stem&gt;.ctg</c> and reloads it
    /// through the Builder bridge; on reload failure the file is rolled back
    /// to the pre-restore snapshot.
    /// </summary>
    public sealed class BackupLifecycleService
    {
        private const string MasterDbfFileName = "MASTER.DBF";

        private readonly ToolContext _context;

        public BackupLifecycleService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // list_backups
        // ------------------------------------------------------------------

        public ToolResult ListBackups(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            string scopeKey = IsRegistryScope(projectName) ? ProjectEngineeringService.RegistryLockKey : projectName;

            List<SnapshotBackupEntry> entries = SnapshotBackupStore.Scan(ResolveBackupsRoot(), scopeKey);
            List<object> entryRows = entries.Select(ToEntryDictionary).Cast<object>().ToList();

            // Grouped view: one operation per group, in newest-first order of
            // each group's newest entry, entries newest first within the group.
            var operations = new List<object>();
            var operationsByToken = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            var operationEntries = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
            foreach (SnapshotBackupEntry entry in entries)
            {
                Dictionary<string, object> group;
                if (!operationsByToken.TryGetValue(entry.OperationId, out group))
                {
                    group = new Dictionary<string, object>
                    {
                        { "operation_id", entry.OperationId },
                        { "count", 0 },
                        { "entries", new List<object>() }
                    };
                    operationsByToken[entry.OperationId] = group;
                    operationEntries[entry.OperationId] = (List<object>)group["entries"];
                    operations.Add(group);
                }

                operationEntries[entry.OperationId].Add(ToEntryDictionary(entry));
            }

            foreach (Dictionary<string, object> group in operationsByToken.Values)
            {
                group["count"] = ((List<object>)group["entries"]).Count;
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "entries", entryRows },
                { "backups", new List<object>(entryRows) },
                { "operations", operations },
                { "operation_count", operations.Count },
                { "total_count", entries.Count }
            };
            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // restore_backup
        // ------------------------------------------------------------------

        public ToolResult RestoreBackup(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            string backupId = TopologyToolArguments.RequireString(arguments, "backup_id");
            bool isRegistry = IsRegistryScope(projectName);
            string scopeKey = isRegistry ? ProjectEngineeringService.RegistryLockKey : projectName;

            // Resolve ONLY by scanning: the supplied id becomes a path nowhere.
            List<SnapshotBackupEntry> entries = SnapshotBackupStore.Scan(ResolveBackupsRoot(), scopeKey);
            SnapshotBackupEntry entry = entries.FirstOrDefault(
                candidate => string.Equals(candidate.BackupId, backupId, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                throw new ToolException(
                    ToolErrorCode.BackupNotFound,
                    "No Snapshot Backup with id '" + backupId + "' exists for Project '" + projectName + "'.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "backup_id", backupId },
                        { "reason", "backup_not_found" }
                    });
            }

            if (isRegistry && (!string.Equals(entry.Kind, SnapshotBackupStore.TableKind, StringComparison.Ordinal)
                || !string.Equals(entry.SourceName, MasterDbfFileName, StringComparison.OrdinalIgnoreCase)))
            {
                throw TopologyToolArguments.Validation(
                    "Registry-scope restore accepts only MASTER.DBF table backups.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "backup_id", entry.BackupId },
                        { "source_name", entry.SourceName },
                        { "kind", entry.Kind },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Registry backups must be MASTER.DBF table snapshots; this entry is kind '" + entry.Kind + "' source '" + entry.SourceName + "'.", "backup_id"))
                        }
                    }));
            }

            ValidateRestoreSource(entry);

            if (!isRegistry)
            {
                ThrowIfSystemProject(projectName);
            }

            if (string.Equals(entry.Kind, SnapshotBackupStore.TableKind, StringComparison.Ordinal))
            {
                // Table (and registry) restores rewrite configuration tables,
                // so Studio Lockout and Runtime Lockout apply, in the order
                // system-block -> studio_lockout -> runtime_lockout ->
                // write lock (ticket #19). Page restores swap a .ctg file
                // inside the Builder session instead and are deliberately
                // NOT runtime-guarded (documented graphics exemption);
                // see class remarks.
                ThrowIfStudioRunning(projectName);
                ThrowIfRuntimeRunning(projectName);
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName, backupId, isRegistry))
            {
                return string.Equals(entry.Kind, SnapshotBackupStore.TableKind, StringComparison.Ordinal)
                    ? RestoreTable(entry, projectName, scopeKey, isRegistry)
                    : RestorePage(entry, projectName, scopeKey);
            }
        }

        private ToolResult RestoreTable(SnapshotBackupEntry entry, string projectName, string scopeKey, bool isRegistry)
        {
            string targetDirectory = isRegistry
                ? ResolveUserRootDirectoryOrThrow()
                : ResolveProjectDirectoryOrThrow(projectName);
            string existingTarget = FindFileCaseInsensitive(targetDirectory, entry.SourceName);
            string targetPath = existingTarget ?? Path.Combine(targetDirectory, entry.SourceName);
            string actualFileName = Path.GetFileName(targetPath);

            // Schema sanity runs BEFORE any snapshot/swap, so a rejected
            // restore leaves the target (and the backup store) untouched.
            byte[] backupBytes = File.ReadAllBytes(entry.FilePath);
            DbfTableFile backupTable = ParseDbfOrThrow(
                backupBytes,
                "Backup '" + entry.BackupId + "' is not a readable dBASE III table and cannot be restored.",
                entry);
            if (existingTarget != null)
            {
                DbfTableFile currentTable = ParseDbfOrThrow(
                    File.ReadAllBytes(existingTarget),
                    "Current target '" + actualFileName + "' is not a readable dBASE III table; restore refused.",
                    entry);
                ThrowIfSchemaMismatch(backupTable, currentTable, entry, projectName);
            }

            string operationId = Guid.NewGuid().ToString("N");
            string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            List<string> backups = new List<string>();
            if (existingTarget != null)
            {
                string backupDirectory = Path.Combine(ResolveBackupsRoot(), scopeKey);
                string snapshot = SnapshotBackupStore.CopySnapshot(existingTarget, backupDirectory, actualFileName, operationId, operationTimestamp);
                backups.Add(snapshot);
                SnapshotBackupStore.PruneSource(backupDirectory, actualFileName);
            }

            WriteBytesAtomically(targetDirectory, targetPath, backupBytes);
            DeleteStaleIndex(targetDirectory, actualFileName);

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "backup_id", entry.BackupId },
                { "backup_file", entry.FilePath },
                { "operation_id", operationId },
                { "kind", entry.Kind },
                { "source_name", entry.SourceName },
                { "target_path", targetPath },
                { "backups", backups.Cast<object>().ToList() }
            };
            return ToolResult.Success(data);
        }

        private ToolResult RestorePage(SnapshotBackupEntry entry, string projectName, string scopeKey)
        {
            string pageName = Path.GetFileNameWithoutExtension(entry.SourceName);
            IGraphicsBuilderBridge bridge = RequireBridge();

            string targetDirectory = ResolveProjectDirectoryOrThrow(projectName);
            string existingTarget = FindFileCaseInsensitive(targetDirectory, entry.SourceName);
            string targetPath = existingTarget ?? Path.Combine(targetDirectory, entry.SourceName);
            string actualFileName = Path.GetFileName(targetPath);

            byte[] backupBytes = File.ReadAllBytes(entry.FilePath);

            // Builder-session guards run BEFORE the file swap: a modal dialog
            // or a wrong open Project fails the restore with the target and
            // the backup store untouched.
            ModalDialogInfo modal = bridge.DetectModalDialog();
            if (modal != null)
            {
                throw new ToolException(
                    ToolErrorCode.BuilderModalDialog,
                    "Graphics Builder is blocked by a modal dialog (" + (modal.Title ?? string.Empty) + "): " + (modal.Text ?? string.Empty),
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "page_name", pageName },
                        { "backup_id", entry.BackupId },
                        { "title", modal.Title },
                        { "text", modal.Text }
                    });
            }

            bridge.AttachOrLaunch(projectName);

            string operationId = Guid.NewGuid().ToString("N");
            string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            List<string> backups = new List<string>();
            string preRestoreSnapshot = null;
            if (existingTarget != null)
            {
                string pagesDirectory = Path.Combine(ResolveBackupsRoot(), scopeKey, SnapshotBackupStore.PagesDirectoryName);
                preRestoreSnapshot = SnapshotBackupStore.CopySnapshot(existingTarget, pagesDirectory, actualFileName, operationId, operationTimestamp);
                backups.Add(preRestoreSnapshot);
                SnapshotBackupStore.PruneSource(pagesDirectory, actualFileName);
            }

            WriteBytesAtomically(targetDirectory, targetPath, backupBytes);

            try
            {
                bridge.ReloadGraphicsPage(projectName, pageName);
            }
            catch (Exception ex)
            {
                bool rolledBack = TryRollbackPage(targetDirectory, targetPath, existingTarget != null, preRestoreSnapshot);
                ToolException toolException = ex as ToolException;
                if (toolException != null)
                {
                    Dictionary<string, object> details = FlattenDetails(toolException.Details);
                    details["project_name"] = projectName;
                    details["page_name"] = pageName;
                    details["backup_id"] = entry.BackupId;
                    details["source_name"] = entry.SourceName;
                    details["target_path"] = targetPath;
                    details["operation_id"] = operationId;
                    details["backups"] = backups.Cast<object>().ToList();
                    details["rolled_back"] = rolledBack;
                    details["reload_error"] = new Dictionary<string, object>
                    {
                        { "code", toolException.Code.ToWireString() },
                        { "message", toolException.Message },
                        { "details", toolException.Details }
                    };
                    throw new ToolException(toolException.Code, toolException.Message, details);
                }

                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Builder reload after page restore failed: " + ex.Message,
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "page_name", pageName },
                        { "backup_id", entry.BackupId },
                        { "source_name", entry.SourceName },
                        { "target_path", targetPath },
                        { "operation_id", operationId },
                        { "backups", backups.Cast<object>().ToList() },
                        { "rolled_back", rolledBack },
                        { "exception_type", ex.GetType().Name },
                        { "exception_message", ex.Message }
                    });
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "backup_id", entry.BackupId },
                { "backup_file", entry.FilePath },
                { "operation_id", operationId },
                { "kind", entry.Kind },
                { "source_name", entry.SourceName },
                { "page_name", pageName },
                { "target_path", targetPath },
                { "backups", backups.Cast<object>().ToList() }
            };
            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // Schema sanity
        // ------------------------------------------------------------------

        private static DbfTableFile ParseDbfOrThrow(byte[] bytes, string message, SnapshotBackupEntry entry)
        {
            try
            {
                return DbfTableFile.Parse(bytes);
            }
            catch (DbfFormatException ex)
            {
                throw TopologyToolArguments.Validation(
                    message,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "backup_id", entry.BackupId },
                        { "source_name", entry.SourceName },
                        { "kind", entry.Kind },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                message + " Parser detail: " + ex.Message, "source_name"))
                        }
                    }));
            }
        }

        private static void ThrowIfSchemaMismatch(DbfTableFile backupTable, DbfTableFile currentTable, SnapshotBackupEntry entry, string projectName)
        {
            var mismatches = new List<object>();
            var issues = new List<Dictionary<string, object>>();

            int shared = Math.Min(backupTable.Fields.Count, currentTable.Fields.Count);
            for (int i = 0; i < shared; i++)
            {
                DbfFieldDefinition backupField = backupTable.Fields[i];
                DbfFieldDefinition targetField = currentTable.Fields[i];
                var differences = new List<string>();
                if (!string.Equals(backupField.Name, targetField.Name, StringComparison.OrdinalIgnoreCase))
                {
                    differences.Add("name '" + backupField.Name + "' does not match target field name '" + targetField.Name + "'");
                }

                if (backupField.Width != targetField.Width)
                {
                    differences.Add("width " + backupField.Width + " does not match target width " + targetField.Width);
                }

                if (char.ToUpperInvariant(backupField.FieldType) != char.ToUpperInvariant(targetField.FieldType))
                {
                    differences.Add("type '" + backupField.FieldType + "' does not match target type '" + targetField.FieldType + "'");
                }

                if (differences.Count > 0)
                {
                    string message = "Field '" + backupField.Name + "' in backup '" + entry.BackupId + "': " + string.Join("; ", differences) + ".";
                    issues.Add(TopologyToolArguments.Issue(message, backupField.Name));
                    mismatches.Add(new Dictionary<string, object>
                    {
                        { "field", backupField.Name },
                        { "backup_name", backupField.Name },
                        { "target_name", targetField.Name },
                        { "backup_width", backupField.Width },
                        { "target_width", targetField.Width },
                        { "backup_type", backupField.FieldType.ToString() },
                        { "target_type", targetField.FieldType.ToString() },
                        { "message", message }
                    });
                }
            }

            if (backupTable.Fields.Count != currentTable.Fields.Count)
            {
                string message = "Backup '" + entry.BackupId + "' declares " + backupTable.Fields.Count
                    + " field(s) but the current target declares " + currentTable.Fields.Count + ".";
                issues.Add(TopologyToolArguments.Issue(message));
                mismatches.Add(new Dictionary<string, object>
                {
                    { "field", null },
                    { "backup_field_count", backupTable.Fields.Count },
                    { "target_field_count", currentTable.Fields.Count },
                    { "message", message }
                });
            }

            if (mismatches.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Backup '" + entry.BackupId + "' does not match the current schema of '" + entry.SourceName + "'; restore refused and the target was left untouched.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "backup_id", entry.BackupId },
                        { "source_name", entry.SourceName },
                        { "kind", entry.Kind },
                        { "issues", issues.Cast<object>().ToList() },
                        { "mismatches", mismatches }
                    });
            }
        }

        private static void ValidateRestoreSource(SnapshotBackupEntry entry)
        {
            string extension = Path.GetExtension(entry.SourceName) ?? string.Empty;
            bool ok = string.Equals(entry.Kind, SnapshotBackupStore.PageKind, StringComparison.Ordinal)
                ? string.Equals(extension, ".ctg", StringComparison.OrdinalIgnoreCase)
                : string.Equals(extension, ".dbf", StringComparison.OrdinalIgnoreCase);
            if (!ok || !CitectHostEnvironment.IsSinglePathSegment(entry.SourceName))
            {
                throw TopologyToolArguments.Validation(
                    "Backup '" + entry.BackupId + "' source '" + entry.SourceName + "' is not a restorable " + entry.Kind + " file.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "backup_id", entry.BackupId },
                        { "source_name", entry.SourceName },
                        { "kind", entry.Kind },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Source '" + entry.SourceName + "' must be a single .dbf file name for a table backup or a single .ctg file name for a page backup.", "backup_id"))
                        }
                    }));
            }
        }

        // ------------------------------------------------------------------
        // File swap / rollback / index invalidation
        // ------------------------------------------------------------------

        private static bool TryRollbackPage(string targetDirectory, string targetPath, bool existedBefore, string preRestoreSnapshot)
        {
            try
            {
                if (existedBefore)
                {
                    if (preRestoreSnapshot == null || !File.Exists(preRestoreSnapshot))
                    {
                        return false;
                    }

                    WriteBytesAtomically(targetDirectory, targetPath, File.ReadAllBytes(preRestoreSnapshot));
                    return true;
                }

                if (File.Exists(targetPath))
                {
                    File.Delete(targetPath);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void WriteBytesAtomically(string directory, string targetPath, byte[] bytes)
        {
            string tempPath = Path.Combine(
                directory,
                Path.GetFileName(targetPath) + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(targetPath))
                {
                    File.Replace(tempPath, targetPath, null);
                }
                else
                {
                    File.Move(tempPath, targetPath);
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

        private void DeleteStaleIndex(string directory, string actualFileName)
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            string stem = Path.GetFileNameWithoutExtension(actualFileName);
            string expected = stem + ".ndx";
            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), expected, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                }
            }

            ProjectIndexHelper.TryRebuildAfterWrite(_context, directory, actualFileName);
        }

        private static string FindFileCaseInsensitive(string directory, string fileName)
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        // ------------------------------------------------------------------
        // Guards + directory resolution (mirrors the #5/#6/#12 services)
        // ------------------------------------------------------------------

        private static bool IsRegistryScope(string projectName)
        {
            return string.Equals(projectName, ProjectEngineeringService.RegistryLockKey, StringComparison.OrdinalIgnoreCase);
        }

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
                    "Backup lifecycle tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectStudioRunning())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; configuration-table writes are blocked (Studio Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "studio_running" }
                    });
            }
        }

        private void ThrowIfRuntimeRunning(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Backup lifecycle tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; configuration-table writes are blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" }
                    });
            }
        }

        private ProjectWriteLock AcquireWriteLockOrThrow(string projectName, string backupId, bool isRegistry)
        {
            string lockKey = isRegistry ? ProjectEngineeringService.RegistryLockKey : projectName;
            ProjectLockOwnerInfo owner;
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), lockKey, out owner);
            if (writeLock == null)
            {
                Dictionary<string, object> details = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "backup_id", backupId },
                    { "reason", isRegistry ? "registry_write_lock_held" : "project_write_lock_held" },
                    { "lock_file", owner != null ? owner.LockFilePath : null },
                    { "owner_pid", owner != null && owner.OwnerPid.HasValue ? (object)owner.OwnerPid.Value : null },
                    { "owner_timestamp", owner != null ? owner.OwnerTimestamp : null },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                            isRegistry
                                ? "The shared MASTER.DBF registry write lock is held by another process; retry after it completes."
                                : "The per-Project write lock is held by another process; retry after it completes.",
                            "project_name"))
                    }
                };
                if (isRegistry)
                {
                    details["lock_key"] = ProjectEngineeringService.RegistryLockKey;
                }

                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    isRegistry
                        ? "The CitechMCP project registry (MASTER.DBF) is being written by another CitechMCP process (registry write lock held)."
                        : "Project '" + projectName + "' is already being written by another CitechMCP process (write lock held).",
                    details);
            }

            return writeLock;
        }

        private IGraphicsBuilderBridge RequireBridge()
        {
            if (_context == null || _context.GraphicsBuilder == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Page restore requires a Graphics Builder bridge, which is not configured.");
            }

            return _context.GraphicsBuilder;
        }

        private string ResolveProjectDirectoryOrThrow(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Backup lifecycle tools require a host environment, which is not configured.");
            }

            string directory = _context.HostEnvironment.ResolveProjectDirectory(projectName);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                return directory;
            }

            string userRoot = ResolveUserRootOrNull();
            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, projectName);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new ToolException(
                ToolErrorCode.NotFound,
                "Project '" + projectName + "' was not found.",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "reason", "project_directory_not_found" }
                });
        }

        private string ResolveUserRootDirectoryOrThrow()
        {
            string userRoot = ResolveUserRootOrNull();
            if (string.IsNullOrWhiteSpace(userRoot) || !Directory.Exists(userRoot))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "The Citect user-data root was not found; set --user-root or CITECHMCP_USER_ROOT to override discovery.",
                    new Dictionary<string, object>
                    {
                        { "project_name", ProjectEngineeringService.RegistryLockKey },
                        { "reason", "user_root_not_found" }
                    });
            }

            return userRoot;
        }

        private string ResolveUserRootOrNull()
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                return null;
            }

            ResolvedPath resolved = _context.HostEnvironment.ResolveUserRootPath();
            if (resolved != null && !string.IsNullOrWhiteSpace(resolved.Path))
            {
                return resolved.Path;
            }

            return _context.HostEnvironment.ResolveUserRoot();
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

        // ------------------------------------------------------------------

        private static Dictionary<string, object> ToEntryDictionary(SnapshotBackupEntry entry)
        {
            return new Dictionary<string, object>
            {
                { "backup_id", entry.BackupId },
                { "operation_id", entry.OperationId },
                { "kind", entry.Kind },
                { "source_name", entry.SourceName },
                { "timestamp", SnapshotBackupStore.FormatTimestamp(entry.Timestamp) },
                { "size_bytes", entry.SizeBytes }
            };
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
    }
}
