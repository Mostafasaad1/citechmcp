using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_graphics_pages</c>: union of <c>.ctg</c> files and live
    /// PAGES.DBF rows across a Project and its recursive Include chain.
    /// </summary>
    public static class ListGraphicsPagesTool
    {
        public const string ToolName = "list_graphics_pages";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List Graphics Pages across a Project and its recursive Include chain (own Project first, then chain DFS order, then name). "
                + "Arguments: project_name (required), optional limit (default 500, clamped to max 5000), offset (default 0). "
                + "Page identity is the page NAME equal to its .ctg file stem, matched case-insensitively; canonical stored casing is returned. "
                + "Broken/circular Include links surface as warnings while resolvable Projects are listed. "
                + "Returns pages (name, source_project, has_file, has_pages_row, orphan_file, missing_file, status, template [PAGES PAGE_INCL when present], title, alias, duplicate_in_chain, file_name), total_count, truncated, limit, offset, chain_projects.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" } } },
                            { "offset", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).ListGraphicsPages(arguments);
                });
        }
    }
}
