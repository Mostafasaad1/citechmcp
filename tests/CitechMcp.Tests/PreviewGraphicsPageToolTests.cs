using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using CitechMcp.Tests.Fakes;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #16 <c>preview_graphics_page</c> through the dispatch
    /// boundary: fake-bridge preview bytes (tiny valid PNG generated
    /// in-test) flow into envelope data + result image payload;
    /// corrupt/empty bytes fail <c>preview_failed</c>; modal and
    /// mismatch propagate; a missing page fails <c>not_found</c>
    /// before any bridge call. Fixture: a temp Project holding one
    /// <c>.ctg</c> file (page existence is file/PAGES based). The
    /// transport wire shape is pinned via
    /// <see cref="McpStdioServer.BuildCallToolResult"/> (the subprocess
    /// protocol tests cover the actual stdio framing).
    /// </summary>
    public sealed class PreviewGraphicsPageToolTests : IDisposable
    {
        private const string Project = "MainProj";
        private const string Page = "Home";

        private readonly string _root;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public PreviewGraphicsPageToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpPreviewTests-" + Guid.NewGuid().ToString("N"));
            string userRoot = Path.Combine(_root, "User");
            string projectDir = Path.Combine(userRoot, Project);
            Directory.CreateDirectory(projectDir);
            File.WriteAllBytes(Path.Combine(projectDir, Page + ".ctg"), new byte[] { 1, 2, 3 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = true
            };
            _host.Projects[Project] = projectDir;

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(PreviewGraphicsPageTool.CreateDefinition());
            _context = new ToolContext(_host, _bridge, null);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        private ToolResult Preview(string pageName = Page, string mode = null)
        {
            var arguments = new Dictionary<string, object>
            {
                { "project_name", Project },
                { "page_name", pageName }
            };
            if (mode != null)
            {
                arguments["mode"] = mode;
            }

            return _registry.Dispatch(PreviewGraphicsPageTool.ToolName, arguments, _context);
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        [Fact]
        public void ValidPreviewReturnsDataAndImagePayload()
        {
            byte[] png = TestImages.MakePng(6, 4);
            _bridge.PreviewBytes = png;
            _bridge.PreviewWidth = 6;
            _bridge.PreviewHeight = 4;
            _bridge.PreviewMimeType = "image/png";
            _bridge.PreviewCaptureSource = PreviewCaptureSources.ComThumbnail;

            ToolResult result = Preview();

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(Page, data["page_name"]);
            Assert.Equal(Project, data["source_project"]);
            Assert.Equal("image/png", data["mime_type"]);
            Assert.Equal(6, data["width"]);
            Assert.Equal(4, data["height"]);
            Assert.Equal("com_thumbnail", data["capture_source"]);
            Assert.Equal(png, result.ImageBytes);
            Assert.Equal("image/png", result.ImageMimeType);
            Assert.Equal(1, _bridge.PreviewCallCount);
            Assert.Equal(Project, _bridge.ActiveProject);
            Assert.Equal(Page, _bridge.ActivePage);
        }

        [Fact]
        public void ValidBmpPreviewSniffsMimeAndDimensionsFromHeader()
        {
            byte[] bmp = TestImages.MakeBmp(5, 3);
            _bridge.PreviewBytes = bmp;
            // Width/Height left 0: the tool must sniff the BMP header.
            _bridge.PreviewCaptureSource = PreviewCaptureSources.ClipboardThumbnail;

            ToolResult result = Preview();

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("image/bmp", data["mime_type"]);
            Assert.Equal(5, data["width"]);
            Assert.Equal(3, data["height"]);
            Assert.Equal("clipboard_thumbnail", data["capture_source"]);
            Assert.Equal(bmp, result.ImageBytes);
            Assert.Equal("image/bmp", result.ImageMimeType);
        }

        [Fact]
        public void CorruptBytesFailPreviewFailed()
        {
            _bridge.PreviewBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            _bridge.PreviewWidth = 4;
            _bridge.PreviewHeight = 4;

            ToolResult result = Preview();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.PreviewFailed, result.Error.Code);
            Assert.Equal("preview_failed", result.Error.WireCode);
        }

        [Fact]
        public void EmptyBytesFailPreviewFailed()
        {
            _bridge.PreviewBytes = new byte[0];

            ToolResult result = Preview();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.PreviewFailed, result.Error.Code);
        }

        [Fact]
        public void ModalDialogFailsBuilderModalDialog()
        {
            _bridge.ModalDialog = new ModalDialogInfo { Title = "Save changes?", Text = "Save before preview?" };

            ToolResult result = Preview();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.BuilderModalDialog, result.Error.Code);
            Assert.Equal("builder_modal_dialog", result.Error.WireCode);
        }

        [Fact]
        public void MissingPageFailsNotFoundBeforeAnyBridgeCall()
        {
            ToolResult result = Preview("NoSuchPage");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("not_found", result.Error.WireCode);
            Assert.Equal(0, _bridge.PreviewCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void ProjectMismatchPropagates()
        {
            _bridge.OpenProjectOverride = "OtherProj";
            _bridge.PreviewBytes = TestImages.MakePng(2, 2);

            ToolResult result = Preview();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.BuilderProjectMismatch, result.Error.Code);
            Assert.Equal("builder_project_mismatch", result.Error.WireCode);
        }

        // ------------------------------------------------------------------
        // Ticket #25: optional mode argument (thumbnail default = V1;
        // full = whole-client-area lane with thumbnail fallback inside
        // the bridge — the fake names the serving lane).
        // ------------------------------------------------------------------

        [Fact]
        public void FullModeReturnsFullWindowCapture()
        {
            byte[] png = TestImages.MakePng(6, 4);
            _bridge.PreviewBytes = png;
            _bridge.PreviewWidth = 6;
            _bridge.PreviewHeight = 4;
            _bridge.PreviewMimeType = "image/png";
            _bridge.PreviewCaptureSource = PreviewCaptureSources.FullWindow;

            ToolResult result = Preview(mode: PreviewModes.Full);

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("full_window", data["capture_source"]);
            Assert.Equal("image/png", data["mime_type"]);
            Assert.Equal(6, data["width"]);
            Assert.Equal(4, data["height"]);
            Assert.Equal(png, result.ImageBytes);
            Assert.Equal(PreviewModes.Full, _bridge.LastPreviewMode);
            Assert.Equal(1, _bridge.PreviewCallCount);
        }

        [Fact]
        public void FullModeFallbackSourceFlowsThroughUnchanged()
        {
            // Bridge-side fallback (full lane failed -> com_thumbnail)
            // surfaces verbatim: the envelope names the serving lane.
            byte[] png = TestImages.MakePng(6, 4);
            _bridge.PreviewBytes = png;
            _bridge.PreviewWidth = 6;
            _bridge.PreviewHeight = 4;
            _bridge.PreviewCaptureSource = PreviewCaptureSources.ComThumbnail;

            ToolResult result = Preview(mode: PreviewModes.Full);

            Assert.True(result.Ok);
            Assert.Equal("com_thumbnail", DataOf(result)["capture_source"]);
            Assert.Equal(PreviewModes.Full, _bridge.LastPreviewMode);
        }

        [Fact]
        public void ThumbnailModePassesThumbnailToBridge()
        {
            _bridge.PreviewBytes = TestImages.MakePng(6, 4);
            _bridge.PreviewWidth = 6;
            _bridge.PreviewHeight = 4;
            _bridge.PreviewCaptureSource = PreviewCaptureSources.ComThumbnail;

            ToolResult result = Preview(mode: PreviewModes.Thumbnail);

            Assert.True(result.Ok);
            Assert.Equal("com_thumbnail", DataOf(result)["capture_source"]);
            Assert.Equal(PreviewModes.Thumbnail, _bridge.LastPreviewMode);
        }

        [Fact]
        public void DefaultModePassesThumbnailToBridge()
        {
            _bridge.PreviewBytes = TestImages.MakePng(6, 4);
            _bridge.PreviewWidth = 6;
            _bridge.PreviewHeight = 4;
            _bridge.PreviewCaptureSource = PreviewCaptureSources.ComThumbnail;

            ToolResult result = Preview();

            Assert.True(result.Ok);
            Assert.Equal(PreviewModes.Thumbnail, _bridge.LastPreviewMode);
        }

        [Fact]
        public void InvalidModeFailsValidationBeforeAnyBridgeCall()
        {
            _bridge.PreviewBytes = TestImages.MakePng(6, 4);

            ToolResult result = Preview(mode: "huge");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Assert.Equal(0, _bridge.PreviewCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void FullModeModalPropagates()
        {
            _bridge.ModalDialog = new ModalDialogInfo { Title = "Save changes?", Text = "Save before preview?" };

            ToolResult result = Preview(mode: PreviewModes.Full);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.BuilderModalDialog, result.Error.Code);
            Assert.Equal("builder_modal_dialog", result.Error.WireCode);
        }

        [Fact]
        public void FullModeClipboardFullEmitsCaptureAndPageMetadataUncropped()
        {
            byte[] png = TestImages.MakePng(6, 4);
            _bridge.PreviewBytes = png;
            _bridge.PreviewWidth = 1920;
            _bridge.PreviewHeight = 1080;
            _bridge.PreviewPageWidth = 1920;
            _bridge.PreviewPageHeight = 1080;
            _bridge.PreviewCropped = false;
            _bridge.PreviewCaptureSource = PreviewCaptureSources.ClipboardFull;

            ToolResult result = Preview(mode: PreviewModes.Full);

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("clipboard_full", data["capture_source"]);
            Assert.Equal(1920, data["width"]);
            Assert.Equal(1080, data["height"]);
            Assert.Equal(1920, data["capture_width"]);
            Assert.Equal(1080, data["capture_height"]);
            Assert.Equal(1920, data["page_width"]);
            Assert.Equal(1080, data["page_height"]);
            Assert.Equal(false, data["cropped"]);
        }

        [Fact]
        public void FullModeMetadataOmitsPageFieldsWhenUnknownButEmitsCaptureDimensions()
        {
            byte[] png = TestImages.MakePng(6, 4);
            _bridge.PreviewBytes = png;
            _bridge.PreviewWidth = 6;
            _bridge.PreviewHeight = 4;
            _bridge.PreviewCaptureSource = PreviewCaptureSources.ComThumbnail;

            ToolResult result = Preview(mode: PreviewModes.Full);

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(6, data["capture_width"]);
            Assert.Equal(4, data["capture_height"]);
            Assert.False(data.ContainsKey("page_width"));
            Assert.False(data.ContainsKey("page_height"));
            Assert.False(data.ContainsKey("cropped"));
        }

        [Fact]
        public void FullModeProjectMismatchPropagates()
        {
            _bridge.OpenProjectOverride = "OtherProj";
            _bridge.PreviewBytes = TestImages.MakePng(2, 2);
            _bridge.PreviewCaptureSource = PreviewCaptureSources.FullWindow;

            ToolResult result = Preview(mode: PreviewModes.Full);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.BuilderProjectMismatch, result.Error.Code);
            Assert.Equal("builder_project_mismatch", result.Error.WireCode);
        }
    }

    /// <summary>
    /// Ticket #16 transport wire shape: a preview result becomes
    /// [text envelope, image block] with the image bytes base64 inside
    /// the block only (never in the JSON text); every other result
    /// keeps the single-text-block shape.
    /// </summary>
    public sealed class PreviewTransportTests
    {
        [Fact]
        public void PreviewResultEmitsTextEnvelopePlusDecodableImageBlock()
        {
            byte[] png = TestImages.MakePng(6, 4);
            var data = new Dictionary<string, object>
            {
                { "page_name", "Home" },
                { "source_project", "MainProj" },
                { "mime_type", "image/png" },
                { "width", 6 },
                { "height", 4 },
                { "capture_source", "com_thumbnail" }
            };
            ToolResult result = ToolResult.Success(data, new string[0], png, "image/png");

            CallToolResult wire = McpStdioServer.BuildCallToolResult(result);

            Assert.False(wire.IsError);
            Assert.Equal(2, wire.Content.Count);

            TextContentBlock text = Assert.IsType<TextContentBlock>(wire.Content[0]);
            JObject envelope = JObject.Parse(text.Text);
            Assert.True((bool)envelope["ok"]);
            Assert.Equal("image/png", (string)envelope["data"]["mime_type"]);
            Assert.Equal(6, (int)envelope["data"]["width"]);
            Assert.False(text.Text.Contains(Convert.ToBase64String(png)),
                "raw image bytes must not appear in the JSON text envelope");

            ImageContentBlock image = Assert.IsType<ImageContentBlock>(wire.Content[1]);
            Assert.Equal("image/png", image.MimeType);
            Assert.Equal(png, ImageBlockBytes(image));
        }

        [Fact]
        public void NonPreviewResultKeepsSingleTextBlock()
        {
            ToolResult result = ToolResult.Success(new Dictionary<string, object> { { "x", 1 } });

            CallToolResult wire = McpStdioServer.BuildCallToolResult(result);

            Assert.Single(wire.Content);
            Assert.IsType<TextContentBlock>(wire.Content[0]);
        }

        [Fact]
        public void PreviewFailureKeepsSingleTextBlock()
        {
            ToolResult result = ToolResult.Failure(ToolErrorCode.PreviewFailed, "no preview");

            CallToolResult wire = McpStdioServer.BuildCallToolResult(result);

            Assert.True(wire.IsError);
            Assert.Single(wire.Content);
        }

        private static byte[] ImageBlockBytes(ImageContentBlock block)
        {
            // Transport contract (live-proved wire probe, ticket #17 demo):
            // ImageContentBlock.Data carries the base64 TEXT bytes — the SDK
            // transport serializer writes that memory verbatim as the JSON
            // string. Decode it back to the original image bytes.
            object data = block.GetType().GetProperty("Data").GetValue(block, null);
            var asBytes = data as byte[];
            byte[] memoryBytes;
            if (asBytes != null)
            {
                memoryBytes = asBytes;
            }
            else
            {
                var toArray = data.GetType().GetMethod("ToArray", Type.EmptyTypes);
                memoryBytes = (byte[])toArray.Invoke(data, null);
            }

            return Convert.FromBase64String(Encoding.ASCII.GetString(memoryBytes));
        }
    }
}
