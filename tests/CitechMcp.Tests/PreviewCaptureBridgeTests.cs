using System;
using System.Collections.Generic;
using System.Linq;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #16 bridge preview lanes through the fake COM invoker:
    /// (1) <c>PageGetThumbnail</c> SAFEARRAY bytes (as byte[] from the
    /// invoker) decode-validated; (2) <c>PageThumbnailToClipboard</c> +
    /// injected clipboard reader when lane 1 is corrupt/blank/empty;
    /// both lanes failing yields <c>preview_failed</c> with lane
    /// details; modal fails fast before any COM call; project
    /// mismatch fails before opening/capturing. No real Builder and
    /// no real clipboard are touched (the reader is injected).
    /// </summary>
    public sealed class PreviewCaptureBridgeTests
    {
        private const int DispEException = unchecked((int)0x80020009);

        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment();
        private readonly FakeComInvoker _invoker = new FakeComInvoker();

        private GraphicsBuilderBridge CreateBridge(Func<ModalDialogInfo> modalProbe = null, Func<byte[]> clipboardReader = null)
        {
            return new GraphicsBuilderBridge(
                _host,
                null,
                _invoker,
                new StaComQueue(),
                null,
                modalProbe ?? (delegate { return null; }),
                null,
                null,
                null,
                null,
                null,
                clipboardReader ?? (delegate { return null; }));
        }

        [Fact]
        public void ComThumbnailLaneReturnsValidatedPngCapture()
        {
            byte[] png = TestImages.MakePng(6, 4);
            object[] thumbnailArgs = null;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.On("PageGetThumbnail", delegate(object[] args)
            {
                thumbnailArgs = args;
                return new ComInvocationResult(png, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home");

                Assert.Equal("com_thumbnail", capture.CaptureSource);
                Assert.Equal("image/png", capture.MimeType);
                Assert.Equal(6, capture.Width);
                Assert.Equal(4, capture.Height);
                Assert.Equal(png, capture.ImageBytes);
                Assert.Equal("qq", thumbnailArgs[0]);
                Assert.Equal("Home", thumbnailArgs[1]);
                Assert.Equal(0, _invoker.CallCount("PageThumbnailToClipboard"));
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void CaptureOpensPageWhenNotActive()
        {
            byte[] png = TestImages.MakePng(3, 2);
            string active = "Other";
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.On("PageName", delegate { return new ComInvocationResult(active, null); });
            _invoker.On("PageOpen", delegate(object[] args)
            {
                active = (string)args[1];
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("PageGetThumbnail", png);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home");

                Assert.Equal("com_thumbnail", capture.CaptureSource);
                Assert.Equal(1, _invoker.CallCount("PageOpen"));
            }
        }

        [Fact]
        public void ClipboardLaneUsedWhenComThumbnailIsCorrupt()
        {
            byte[] bmp = TestImages.MakeBmp(5, 3);
            object[] clipboardArgs = null;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", new byte[] { 9, 9, 9, 9 });
            _invoker.On("PageThumbnailToClipboard", delegate(object[] args)
            {
                clipboardArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(clipboardReader: delegate { return bmp; }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home");

                Assert.Equal("clipboard_thumbnail", capture.CaptureSource);
                Assert.Equal("image/bmp", capture.MimeType);
                Assert.Equal(5, capture.Width);
                Assert.Equal(3, capture.Height);
                Assert.Equal(bmp, capture.ImageBytes);
                Assert.Equal((short)512, clipboardArgs[0]);
            }
        }

        [Fact]
        public void ClipboardLaneUsedWhenComThumbnailIsBlank()
        {
            byte[] blankPng = TestImages.MakePng(4, 4, blank: true);
            byte[] goodPng = TestImages.MakePng(4, 4);
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", blankPng);
            _invoker.OnReturns("PageThumbnailToClipboard", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(clipboardReader: delegate { return goodPng; }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home");

                Assert.Equal("clipboard_thumbnail", capture.CaptureSource);
                Assert.Equal(goodPng, capture.ImageBytes);
            }
        }

        [Fact]
        public void BothLanesFailingThrowsPreviewFailedWithLaneDetails()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", new byte[0]);
            _invoker.OnThrows("PageThumbnailToClipboard", DispEException, "no clipboard");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.CapturePreview("qq", "Home"));

                Assert.Equal("preview_failed", ex.Code.ToWireString());
                Dictionary<string, object> details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("qq", details["project_name"]);
                Assert.Equal("Home", details["page_name"]);
                var lanes = Assert.IsType<List<object>>(details["lanes_attempted"]);
                Assert.Contains("com_thumbnail", lanes.Select(o => o.ToString()));
                Assert.Contains("clipboard_thumbnail", lanes.Select(o => o.ToString()));
                var failures = Assert.IsType<List<object>>(details["lane_failures"]);
                Assert.Equal(2, failures.Count);
            }
        }

        [Fact]
        public void ModalDialogFailsFastBeforeAnyComCall()
        {
            var dialog = new ModalDialogInfo { Title = "Citect Graphics Builder", Text = "Save changes?" };

            using (GraphicsBuilderBridge bridge = CreateBridge(modalProbe: delegate { return dialog; }))
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.CapturePreview("qq", "Home"));

                Assert.Equal("builder_modal_dialog", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
                Assert.Equal(0, _invoker.CallCount("PageThumbnailToClipboard"));
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
            }
        }

        [Fact]
        public void ProjectMismatchFailsBeforeOpeningOrCapturing()
        {
            _invoker.OnReturns("ProjectSelected", "Example");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.CapturePreview("qq", "Home"));

                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
                Assert.Equal(0, _invoker.CallCount("PageThumbnailToClipboard"));
            }
        }
    }
}
