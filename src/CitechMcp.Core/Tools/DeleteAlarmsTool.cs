using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_alarms</c>: logical (dBASE deleted-flag) deletes of DIGITAL
    /// alarms in the own Project, all-or-nothing per batch. Analog/advanced
    /// deletes arrive with their writes in a later ticket.
    /// </summary>
    public static class DeleteAlarmsTool
    {
        public const string ToolName = "delete_alarms";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Logically delete DIGITAL Alarms from one Project in a single atomic batch (all-or-nothing, no force parameter: alarms are leaf records). "
                + "Arguments: project_name (required), names (required array of digital alarm names = TAG, matched case-insensitively against live digalm rows in the own Project only). "
                + "Every name must be a live digital row in the own Project or the whole batch fails listing the missing names; duplicate names in the input fail validation. Names living only on analog/advanced rows are not_found in this ticket. "
                + "Returns deleted names, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, stale .ndx removal and index rebuild.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "names", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "names" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Alarms.AlarmService(context).DeleteAlarms(arguments);
                });
        }
    }
}
