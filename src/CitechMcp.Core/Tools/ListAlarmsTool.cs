using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_alarms</c>: searches a Project and its recursive Include
    /// chain across all three alarm subtype tables (digital digalm,
    /// analog anaalm, advanced advalm), returning the common domain shape
    /// annotated with <c>source_project</c> and <c>duplicate_in_chain</c>,
    /// plus subtype-specific fields on each row.
    /// </summary>
    public static class ListAlarmsTool
    {
        public const string ToolName = "list_alarms";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List Alarms across a Project and its recursive Include chain (all subtypes: digital from digalm.DBF, analog from anaalm.DBF, advanced from advalm.DBF; own Project first, then chain DFS order, then name). "
                + "Arguments: project_name (required), optional type (digital|analog|advanced, case-insensitive), name_pattern (against TAG; without * or ? a case-insensitive substring match, with * or ? an anchored whole-name match), cluster, category, equipment (case-insensitive exact matches on CLUSTER/CATEGORY/EQUIP), include_deleted (default false), limit (default 500, clamped to max 5000), offset (default 0). "
                + "Broken/circular Include links do not fail the query; they surface as warnings while resolvable Projects are searched. "
                + "Returns alarms (name=TAG, type, display_name=NAME, cluster, category, equipment, item, area, comment, source_project, duplicate_in_chain, plus description/var_a/var_b/delay on digital rows, var/setpoint/high_high/high/low/low_low/deviation/rate/deadband/format/hh_delay/h_delay/l_delay/ll_delay/dev_delay/sequence on analog rows, and description/expr/sequence/delay on advanced rows), total_count, truncated, limit, offset. duplicate_in_chain flags a TAG live more than once anywhere in the chain (any Project, any subtype).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "type", new Dictionary<string, object> { { "type", "string" } } },
                            { "name_pattern", new Dictionary<string, object> { { "type", "string" } } },
                            { "cluster", new Dictionary<string, object> { { "type", "string" } } },
                            { "category", new Dictionary<string, object> { { "type", "string" } } },
                            { "equipment", new Dictionary<string, object> { { "type", "string" } } },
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
                    return new Alarms.AlarmService(context).ListAlarms(arguments);
                });
        }
    }
}
