using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_alarms</c>: logical (dBASE deleted-flag) deletes of DIGITAL,
    /// ANALOG, and ADVANCED alarms in the own Project, all-or-nothing per
    /// batch. Each name resolves to whichever single subtype table holds it
    /// live in the own Project; names live on multiple own rows (same or
    /// different subtypes) are ambiguous and fail the batch.
    /// </summary>
    public static class DeleteAlarmsTool
    {
        public const string ToolName = "delete_alarms";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Logically delete Alarms (any subtype: digital, analog, or advanced) from one Project in a single atomic batch (all-or-nothing, no force parameter: alarms are leaf records). "
                + "Arguments: project_name (required), names (required array of alarm names = TAG, matched case-insensitively against live rows in the own Project only). "
                + "Each name must be live on exactly one own-Project alarm row (in digalm/anaalm/advalm) or the whole batch fails: missing names are listed as not_found, and names live on multiple own rows (within one subtype or across subtypes) fail as ambiguous duplicates; duplicate names in the input fail validation. "
                + "Every affected subtype table is backed up under one operation_id before any write. "
                + "Returns deleted names, tables/dbf_files affected, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, stale .ndx removal and index rebuild.",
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
