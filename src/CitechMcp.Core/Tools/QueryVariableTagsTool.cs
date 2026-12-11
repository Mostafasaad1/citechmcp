using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>query_variable_tags</c>: searches a Project and its recursive
    /// Include chain for Variable Tags, returning domain-shaped rows
    /// annotated with <c>source_project</c> and <c>duplicate_in_chain</c>.
    /// </summary>
    public static class QueryVariableTagsTool
    {
        public const string ToolName = "query_variable_tags";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Query Variable Tags across a Project and its recursive Include chain (own Project first, then chain DFS order, then name). "
                + "Arguments: project_name (required), optional name_pattern, io_device, cluster, equipment (case-insensitive exact matches on UNIT/CLUSTER/EQUIP), "
                + "include_deleted (default false), limit (default 500, clamped to max 5000), offset (default 0). "
                + "name_pattern semantics: without * or ? it is a case-insensitive substring match; with * (any run) or ? (one character) it is an anchored whole-name match. "
                + "Broken/circular Include links do not fail the query; they surface as warnings while resolvable Projects are searched. "
                + "Returns tags (name, type, io_device, address, cluster, equipment, item, comment, raw_zero, raw_full, eng_zero, eng_full, eng_units, source_project, duplicate_in_chain), total_count, truncated, limit, offset.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "name_pattern", new Dictionary<string, object> { { "type", "string" } } },
                            { "io_device", new Dictionary<string, object> { { "type", "string" } } },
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
                    return new Tags.VariableTagService(context).QueryVariableTags(arguments);
                });
        }
    }
}
