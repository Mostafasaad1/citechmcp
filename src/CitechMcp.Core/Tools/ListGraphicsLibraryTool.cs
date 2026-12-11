using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_graphics_library</c>: Templates, Genie libraries, Super
    /// Genie libraries, and Symbols across the Include chain.
    /// </summary>
    public static class ListGraphicsLibraryTool
    {
        public const string ToolName = "list_graphics_library";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List the graphics library across a Project and its recursive Include chain (own Project first, then chain DFS order). "
                + "Filesystem/SYMBOL.DBF reading only; Graphics Builder is not attached. "
                + "Arguments: project_name (required), optional limit (default 500, clamped to max 5000), offset (default 0). "
                + "Returns entries (kind: template for *.ctt files, genie_library for *.ctl files, super_genie_library for *.ctm files, "
                + "symbol for live SYMBOL.DBF rows [type/project/library/symbol_name as stored]; name, source_project, plus file_name for file libraries), "
                + "total_count, truncated, limit, offset, kind_counts, chain_projects.",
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
                    return new Graphics.GraphicsLibraryService(context).ListGraphicsLibrary(arguments);
                });
        }
    }
}
