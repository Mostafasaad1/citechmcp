using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_capture_screenshot</c>: PrintWindow capture of the
    /// live <b>Runtime</b> Client window (ticket #29, spec story 24).
    /// </summary>
    public static class RuntimeCaptureScreenshotTool
    {
        public const string ToolName = "runtime_capture_screenshot";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Capture the live Citect Runtime Client window with PrintWindow (whole client area, PNG) and return it via the standard image transport: envelope data {project_name, mime_type, width, height, capture_source:\"runtime_window\"} plus a real MCP image content block with the image bytes. Read-only; no CtAPI connection and no process is launched, killed, or disturbed. "
                + "Arguments: project_name (optional; when provided it must be a single segment and narrows window-title matching to that Project's Client window — a window for another Project is never captured, and Runtime tools never switch projects). Window selection prefers a visible Citect32.exe Client window (title containing the project name when given); Citect Studio and Graphics Builder windows are never captured. "
                + "When no Runtime Client window is up the call fails validation_failed with reason=runtime_not_running.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeCaptureScreenshot(arguments);
                });
        }
    }
}
