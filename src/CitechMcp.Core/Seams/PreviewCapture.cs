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

        /// <summary>Lane provenance: <c>com_thumbnail</c> or <c>clipboard_thumbnail</c> (or null when unknown/fake).</summary>
        public string CaptureSource { get; set; }

        /// <summary>Media type of <see cref="ImageBytes"/> (for example <c>image/png</c>), or null when unknown (the tool sniffs it).</summary>
        public string MimeType { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }
    }
}
