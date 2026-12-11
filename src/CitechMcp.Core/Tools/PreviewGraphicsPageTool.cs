using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>preview_graphics_page</c>: capture a visual preview image of a
    /// Graphics Page through the Graphics Builder bridge (ticket #16).
    /// </summary>
    public static class PreviewGraphicsPageTool
    {
        public const string ToolName = "preview_graphics_page";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Capture a visual preview image of a Graphics Page through the attached Graphics Builder (view-only navigation: the page is opened/activated in the same-Project Builder session; nothing is mutated, saved, or write-locked, and no Studio Lockout applies). "
                + "Arguments: project_name, page_name (required). "
                + "The page must exist (live PAGES row or .ctg file across the Project/Include chain) or the call fails not_found before Builder is attached. "
                + "Capture lanes in order: COM PageGetThumbnail SAFEARRAY, then clipboard thumbnail (PageThumbnailToClipboard); no cropped full-resolution lane is evidenced in the Builder COM surface, so when neither lane yields a non-blank decodable image the call fails preview_failed. A blocking modal dialog fails fast with builder_modal_dialog. "
                + "Returns page_name, source_project, mime_type, width, height, capture_source (com_thumbnail|clipboard_thumbnail) in the standard envelope data, PLUS a real MCP image content block carrying the image bytes.",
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
                    return new Graphics.GraphicsLibraryService(context).PreviewGraphicsPage(arguments);
                });
        }
    }
}
