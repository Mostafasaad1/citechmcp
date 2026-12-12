using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_trends</c>: searches a Project and its recursive Include
    /// chain in trend.dbf, returning the lean domain shape annotated
    /// with <c>source_project</c> and <c>duplicate_in_chain</c>.
    /// </summary>
    public static class ListTrendsTool
    {
        public const string ToolName = "list_trends";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List Trends (Trend Tags) across a Project and its recursive Include chain in trend.dbf (own Project first, then chain DFS order, then name). "
                + "Arguments: project_name (required), optional name_pattern (against NAME; without * or ? a case-insensitive substring match, with * or ? an anchored whole-name match), cluster, equipment (case-insensitive exact matches on CLUSTER/EQUIP), include_deleted (default false), limit (default 500, clamped to max 5000), offset (default 0). "
                + "Broken/circular Include links do not fail the query; they surface as warnings while resolvable Projects are searched. "
                + "Returns trends (name, cluster, expr, trig, sample_period, period, format, eng_units, filename, type, equipment, item, area, comment, eng_zero, eng_full, deadband, source_project, duplicate_in_chain), total_count, truncated, limit, offset. duplicate_in_chain flags a NAME live more than once anywhere in the chain.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "name_pattern", new Dictionary<string, object> { { "type", "string" } } },
                            { "cluster", new Dictionary<string, object> { { "type", "string" } } },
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
                    return new Trends.TrendService(context).ListTrends(arguments);
                });
        }
    }
}
