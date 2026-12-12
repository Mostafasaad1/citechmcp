using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_alarm_categories</c>: searches a Project and its recursive
    /// Include chain for Alarm Categories (category.DBF), returning
    /// domain-shaped rows annotated with <c>source_project</c> and
    /// <c>duplicate_in_chain</c>.
    /// </summary>
    public static class ListAlarmCategoriesTool
    {
        public const string ToolName = "list_alarm_categories";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List Alarm Categories across a Project and its recursive Include chain (own Project first, then chain DFS order, then name). "
                + "Arguments: project_name (required), optional include_deleted (default false), limit (default 500, clamped to max 5000), offset (default 0). "
                + "Broken/circular Include links do not fail the query; they surface as warnings while resolvable Projects are searched. "
                + "Returns categories (name, priority, log_device, display_format, summary_display_format, summary_device, action, off_action, ack_action, mode, comment, ack_on_color, ack_off_color, unack_on_color, unack_off_color, disabled_color, log_on, log_off, log_ack, show_alarm, show_summary, soe_display_format, soe_font, source_project, duplicate_in_chain; DBF fields CATEGORY, PRIORITY, LOGDEVICE, DSPFMT, SUMDSPFMT, SUMDEVICE, ACTION, OFF_ACTION, ACK_ACTION, MODE, COMMENT, ACKON_COL, ACKOFF_COL, UNON_COL, UNOFF_COL, DIS_COL, LOG_ON, LOG_OFF, LOG_ACK, SHOW_ALM, SHOW_SUM, SOEDSPFMT, SOEFONT), total_count, truncated, limit, offset.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "include_deleted", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" } } },
                            { "offset", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Alarms.AlarmService(context).ListAlarmCategories(arguments);
                });
        }
    }
}
