using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>query_equipment</c>: searches a Project and its recursive
    /// Include chain for Equipment, returning domain-shaped rows
    /// annotated with <c>source_project</c> and <c>duplicate_in_chain</c>.
    /// </summary>
    public static class QueryEquipmentTool
    {
        public const string ToolName = "query_equipment";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Query Equipment across a Project and its recursive Include chain (own Project first, then chain DFS order, then name). "
                + "Arguments: project_name (required), optional name_pattern, cluster, type (case-insensitive exact matches on CLUSTER/TYPE), "
                + "include_deleted (default false), limit (default 500, clamped to max 5000), offset (default 0). "
                + "name_pattern semantics: without * or ? it is a case-insensitive substring match; with * (any run) or ? (one character) it is an anchored whole-name match. "
                + "Broken/circular Include links do not fail the query; they surface as warnings while resolvable Projects are searched. "
                + "Equipment identity is NAME alone, project-wide, case-insensitive. "
                + "Returns equipment (name, cluster, type, area, location, comment, source_project, duplicate_in_chain), total_count, truncated, limit, offset.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "name_pattern", new Dictionary<string, object> { { "type", "string" } } },
                            { "cluster", new Dictionary<string, object> { { "type", "string" } } },
                            { "type", new Dictionary<string, object> { { "type", "string" } } },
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
                    return new Equipment.EquipmentService(context).QueryEquipment(arguments);
                });
        }
    }
}
