using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_parameters</c>: searches a Project and (by default) its
    /// recursive Include chain in param.dbf, returning the lean domain
    /// shape annotated with <c>source_project</c>.
    /// </summary>
    public static class ListParametersTool
    {
        public const string ToolName = "list_parameters";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List Project Parameters across a Project and (by default) its recursive Include chain in param.dbf (own Project first, then chain DFS order, then section, then name). "
                + "Arguments: project_name (required), optional section, name (case-insensitive exact matches on SECTION/NAME), include_inherited (default true; when false only the own Project is searched), limit (default 500, clamped to max 5000), offset (default 0). "
                + "Broken/circular Include links do not fail the query; they surface as warnings while resolvable Projects are searched. "
                + "Returns parameters (section, name, value [DBF DATA], comment, source_project), total_count, truncated, limit, offset, include_inherited, chain_projects. Only live (non-deleted) rows are returned.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "section", new Dictionary<string, object> { { "type", "string" } } },
                            { "name", new Dictionary<string, object> { { "type", "string" } } },
                            { "include_inherited", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" } } },
                            { "offset", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Parameters.ParameterService(context).ListParameters(arguments);
                });
        }
    }
}
