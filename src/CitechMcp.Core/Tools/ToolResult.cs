using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Standard tool envelope returned by every handler and by dispatch:
    /// success is <c>{ok:true, data, warnings[]}</c>; failure is
    /// <c>{ok:false, error:{code, message, details}}</c>. Exactly one of
    /// <see cref="Data"/> (success) or <see cref="Error"/> (failure) is set.
    /// A success result may additionally carry one MCP image payload
    /// (<see cref="ImageBytes"/> + <see cref="ImageMimeType"/>, ticket #16
    /// preview): the transport emits it as a second <c>image</c> content
    /// block and never serializes the raw bytes into the JSON text
    /// envelope. All other tools leave both null and keep the historical
    /// single-text-block wire shape.
    /// </summary>
    public sealed class ToolResult
    {
        private ToolResult(bool ok, object data, IReadOnlyList<string> warnings, ToolError error, byte[] imageBytes, string imageMimeType)
        {
            Ok = ok;
            Data = data;
            Warnings = warnings ?? new string[0];
            Error = error;
            ImageBytes = imageBytes;
            ImageMimeType = imageMimeType;
        }

        public bool Ok { get; }

        public object Data { get; }

        public IReadOnlyList<string> Warnings { get; }

        public ToolError Error { get; }

        /// <summary>Optional MCP image payload bytes (preview only); null for every other tool.</summary>
        public byte[] ImageBytes { get; }

        /// <summary>Optional MCP image media type (for example <c>image/png</c>); null when no image is attached.</summary>
        public string ImageMimeType { get; }

        public static ToolResult Success(object data, IEnumerable<string> warnings = null)
        {
            List<string> warningList = warnings == null ? new List<string>() : new List<string>(warnings);
            return new ToolResult(true, data, warningList, null, null, null);
        }

        /// <summary>
        /// Success carrying one MCP image payload alongside the standard
        /// envelope data (ticket #16 <c>preview_graphics_page</c>). The
        /// handler owns validation; the transport base64-encodes the
        /// bytes into an <c>image</c> content block.
        /// </summary>
        public static ToolResult Success(object data, IEnumerable<string> warnings, byte[] imageBytes, string imageMimeType)
        {
            List<string> warningList = warnings == null ? new List<string>() : new List<string>(warnings);
            return new ToolResult(true, data, warningList, null, imageBytes, imageMimeType);
        }

        public static ToolResult Failure(ToolErrorCode code, string message, object details = null)
        {
            return new ToolResult(false, null, new string[0], new ToolError(code, message, details), null, null);
        }

        public static ToolResult Failure(ToolError error)
        {
            if (error == null)
            {
                throw new ArgumentNullException(nameof(error));
            }

            return new ToolResult(false, null, new string[0], error, null, null);
        }
    }
}
