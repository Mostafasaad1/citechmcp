using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>inspect_graphics_page</c>: one Graphics Page's objects by AN
    /// plus its identity block.
    /// </summary>
    public static class InspectGraphicsPageTool
    {
        public const string ToolName = "inspect_graphics_page";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Inspect a Graphics Page's objects by AN (Animation Number) through the Graphics Builder bridge. "
                + "Arguments: project_name, page_name (required). "
                + "The page must exist (live PAGES row or .ctg file in the Project or its Include chain, resolved own-Project-first) or the call fails not_found before Builder is attached. "
                + "Returns page_name, page identity block (name, source_project, has_file, has_pages_row, orphan_file, missing_file, template, title, alias), "
                + "objects (an/animation_number, object_type, class), object_count. Builder project-mismatch and modal-dialog errors propagate.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "page_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).InspectGraphicsPage(arguments);
                });
        }
    }
}
