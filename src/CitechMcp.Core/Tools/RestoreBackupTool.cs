using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>restore_backup</c>: restore exactly one <b>Snapshot Backup</b> file
    /// (by an id obtained from <c>list_backups</c>) as a guarded write.
    /// </summary>
    public static class RestoreBackupTool
    {
        public const string ToolName = "restore_backup";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Restore exactly one Snapshot Backup by id, as a guarded write. Arguments: project_name (required), backup_id (required, a backup_id from list_backups). "
                + "backup_id is resolved only by scanning the backup folders for an exact filename-stem match; separators or traversal in the id never reach the filesystem and simply yield backup_not_found. "
                + "Guards: System Project block (except registry scope), Studio Lockout for table restores, and the per-Project write lock (registry lock for the reserved '__citechmcp_registry__' scope, which restores MASTER.DBF in the User root). "
                + "Table restores also check that the backup's DBF field names/widths/types equal the current target's (validation_failed listing mismatches, target untouched; a missing target is recreated), take a pre-restore Snapshot Backup, swap the backup bytes atomically, and delete the stale .ndx. "
                + "Page restores (pages\\<pageStem>.ctg.<timestamp>.<operation8>[-N].bak) replace <Project>\\<pageStem>.ctg, take a pre-restore snapshot under pages\\, and reload the page through the Builder session (modal/project-mismatch failures abort before the swap; a reload failure after the swap rolls the file back). Studio Lockout does not guard page restores: it protects Studio's table cache, while .ctg swaps are Builder-session operations. "
                + "Returns project_name, backup_id, backup_file, operation_id (of the pre-restore snapshot), kind, source_name, target_path, and backups (Snapshot Backups created). Restore never deletes other backups beyond normal 20-per-source retention pruning of the pre-restore snapshot.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "backup_id", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "backup_id" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Backups.BackupLifecycleService(context).RestoreBackup(arguments);
                });
        }
    }
}
