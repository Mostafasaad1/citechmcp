using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_backups</c>: list <b>Snapshot Backups</b> for one
    /// <b>Project</b> (scanning <c>backups\&lt;project&gt;\</c> and
    /// <c>backups\&lt;project&gt;\pages\</c> recursively), newest first.
    /// </summary>
    public static class ListBackupsTool
    {
        public const string ToolName = "list_backups";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List Snapshot Backups for one Project, newest first. Arguments: project_name (required, a single name without path separators; the Project need not exist on disk). "
                + "The reserved project_name '__citechmcp_registry__' instead lists the MASTER.DBF registry backups. "
                + "Returns entries ([{backup_id, operation_id, kind ('table'|'page'), source_name, timestamp, size_bytes}]), the same rows as backups, operations grouped by operation_id ([{operation_id, count, entries}]), operation_count, and total_count. "
                + "backup_id is the backup filename without '.bak' and is the handle restore_backup accepts. operation_id in listings is the 8-character operation token recoverable from disk (full operation GUIDs only exist in write results). "
                + "Files under pages\\ and .ctg sources are kind 'page'; everything else parseable is 'table'. Unparseable files in a backup folder are ignored.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Backups.BackupLifecycleService(context).ListBackups(arguments);
                });
        }
    }
}
