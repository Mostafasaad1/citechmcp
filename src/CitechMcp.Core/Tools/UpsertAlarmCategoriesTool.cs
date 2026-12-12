using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>upsert_alarm_categories</c>: atomic fail-all bulk upsert of Alarm
    /// Categories in the own Project with patch semantics (identity
    /// CATEGORY). There is deliberately no category delete tool in V2.
    /// </summary>
    public static class UpsertAlarmCategoriesTool
    {
        public const string ToolName = "upsert_alarm_categories";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch Alarm Categories in one Project in a single atomic batch (all-or-nothing). "
                + "Arguments: project_name (required), categories (required array of domain-shaped objects using ONLY: name, priority, log_device, display_format, summary_display_format, summary_device, action, off_action, ack_action, mode, comment, ack_on_color, ack_off_color, unack_on_color, unack_off_color, disabled_color, log_on, log_off, log_ack, show_alarm, show_summary, soe_display_format, soe_font). "
                + "Identity is name (DBF CATEGORY), matched case-insensitively with caller casing stored. Patch semantics: omitted fields keep existing values, explicit empty/null clears a field, missing fields on create default to blank. "
                + "Duplicate names in the batch or against the Include chain fail the whole batch with no writes; values are width/ANSI validated against the live category.DBF header. "
                + "Returns created and updated category names, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, stale .ndx removal and index rebuild.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "categories", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "categories" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Alarms.AlarmService(context).UpsertAlarmCategories(arguments);
                });
        }
    }
}
