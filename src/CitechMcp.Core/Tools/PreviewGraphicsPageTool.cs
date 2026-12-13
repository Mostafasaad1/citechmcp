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
                + "Arguments: project_name, page_name (required); mode (optional, \"thumbnail\" default = exact V1 behavior, or \"full\"). "
                + "The page must exist (live PAGES row or .ctg file across the Project/Include chain) or the call fails not_found before Builder is attached. An unknown mode fails validation_failed before Builder is attached. "
                + "Thumbnail capture lanes in order: COM PageGetThumbnail SAFEARRAY, then clipboard thumbnail (PageThumbnailToClipboard). Mode \"full\" first tries the uncropped full-canvas clipboard lane (PageThumbnailToClipboard at page width, clipboard poll/retry, BMP re-encoded to PNG; capture_source clipboard_full), then a whole Builder client-area PrintWindow capture (PW_RENDERFULLCONTENT after restoring the minimized window; capture_source full_window, sized to the live client rect), then the thumbnail lanes — silently falling back through them on any lane failure (window minimized/offscreen/headless/blank/clipboard unsettled), never erroring solely because a full lane failed. When no lane yields a non-blank decodable image the call fails preview_failed. A blocking modal dialog fails fast with builder_modal_dialog. "
                + "Returns page_name, source_project, mime_type, width, height, capture_source (clipboard_full|full_window|com_thumbnail|clipboard_thumbnail), capture_width, capture_height and, when PageAppearanceGetEx page dimensions are readable, page_width, page_height and cropped (true iff the capture is smaller than the full page canvas) in the standard envelope data, PLUS a real MCP image content block carrying the image bytes.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "mode", new Dictionary<string, object> { { "type", "string" } } }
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
