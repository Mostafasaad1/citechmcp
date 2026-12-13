using System;
using System.Collections.Generic;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Provenance codes for a captured <b>Graphics Page</b> preview
    /// (ticket #16): which evidenced lane produced the image bytes.
    /// </summary>
    public static class PreviewCaptureSources
    {
        /// <summary><c>PageGetThumbnail(Project, Page)</c> SAFEARRAY lane (TLB-proven).</summary>
        public const string ComThumbnail = "com_thumbnail";

        /// <summary><c>PageThumbnailToClipboard(Size)</c> + clipboard DIB lane (TLB + Extensibility help).</summary>
        public const string ClipboardThumbnail = "clipboard_thumbnail";

        /// <summary>Uncropped full-canvas <c>PageThumbnailToClipboard(page_width)</c> lane (<c>mode:"full"</c>, ticket #60, ADR-0022 Probe 1).</summary>
        public const string ClipboardFull = "clipboard_full";

        /// <summary>Whole Builder client-area <c>PrintWindow</c> lane (<c>mode:"full"</c>, ticket #25, ADR 0015 Lane A).</summary>
        public const string FullWindow = "full_window";

        /// <summary>Runtime Client window <c>PrintWindow</c> lane (<c>runtime_capture_screenshot</c>, ticket #29).</summary>
        public const string RuntimeWindow = "runtime_window";
    }

    /// <summary>
    /// Capture modes for <c>preview_graphics_page</c> (ticket #25):
    /// <c>thumbnail</c> is the exact V1 behavior and the default when
    /// <c>mode</c> is absent; <c>full</c> tries the whole-client-area
    /// <c>PrintWindow</c> lane first and silently falls back to the
    /// thumbnail lanes on any failure.
    /// </summary>
    public static class PreviewModes
    {
        /// <summary>V1 thumbnail lanes only (<c>com_thumbnail</c>, then <c>clipboard_thumbnail</c>).</summary>
        public const string Thumbnail = "thumbnail";

        /// <summary>Restore-first whole-client-area <c>PrintWindow</c> lane, then thumbnail fallback.</summary>
        public const string Full = "full";

        /// <summary>
        /// Canonicalizes a caller-supplied <paramref name="mode"/>:
        /// null (absent) defaults to <see cref="Thumbnail"/>; the two
        /// documented values match case-insensitively after trimming;
        /// anything else (including an explicit empty string) fails
        /// <c>validation_failed</c> before any bridge contact.
        /// </summary>
        public static string Normalize(string mode)
        {
            if (mode == null)
            {
                return Thumbnail;
            }

            string trimmed = mode.Trim();
            if (string.Equals(trimmed, Thumbnail, StringComparison.OrdinalIgnoreCase))
            {
                return Thumbnail;
            }

            if (string.Equals(trimmed, Full, StringComparison.OrdinalIgnoreCase))
            {
                return Full;
            }

            string message = "Argument 'mode' must be \"thumbnail\" or \"full\" but was '" + mode + "'.";
            throw new ToolException(
                ToolErrorCode.ValidationFailed,
                message,
                new Dictionary<string, object>
                {
                    { "mode", mode },
                    {
                        "issues", new List<object>
                        {
                            new Dictionary<string, object>
                            {
                                { "field", "mode" },
                                { "message", message }
                            }
                        }
                    }
                });
        }
    }

    /// <summary>
    /// One decoded <b>Graphics Page</b> preview image returned by
    /// <see cref="IGraphicsBuilderBridge.CapturePreview"/>: the encoded
    /// image bytes (BMP/PNG/JPEG as produced by the Builder lane), its
    /// media type and pixel dimensions (decode-validated by the
    /// production bridge via System.Drawing), and the lane provenance
    /// (<see cref="PreviewCaptureSources"/>). The Core preview tool
    /// re-validates the bytes (magic bytes + dimensions) before
    /// attaching them to the tool result, so a bridge returning
    /// corrupt/empty bytes surfaces as <c>preview_failed</c>, never as
    /// a bogus MCP image block.
    /// </summary>
    public sealed class PreviewCapture
    {
        public byte[] ImageBytes { get; set; }

        /// <summary>Lane provenance: <c>clipboard_full</c>, <c>full_window</c>, <c>com_thumbnail</c> or <c>clipboard_thumbnail</c> (or null when unknown/fake).</summary>
        public string CaptureSource { get; set; }

        /// <summary>Media type of <see cref="ImageBytes"/> (for example <c>image/png</c>), or null when unknown (the tool sniffs it).</summary>
        public string MimeType { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        /// <summary>Ticket #60 (ADR-0022): page-canvas width from <c>PageAppearanceGetEx</c>, or null when unavailable.</summary>
        public int? PageWidth { get; set; }

        /// <summary>Ticket #60 (ADR-0022): page-canvas height from <c>PageAppearanceGetEx</c>, or null when unavailable.</summary>
        public int? PageHeight { get; set; }

        /// <summary>Ticket #60: true when the capture differs from the full page canvas (<c>Width != PageWidth || Height != PageHeight</c>); null when page dimensions are unknown.</summary>
        public bool? Cropped { get; set; }
    }
}
