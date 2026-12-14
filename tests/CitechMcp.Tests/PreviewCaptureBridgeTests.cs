using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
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

        private const int RpcCallFailed = unchecked((int)0x800706BE);

        private GraphicsBuilderBridge CreateBridge(Func<ModalDialogInfo> modalProbe = null, Func<byte[]> clipboardReader = null, Func<byte[]> fullWindowCapture = null, int clipboardRetryAttempts = 5, int clipboardRetryIntervalMs = 0)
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
                clipboardReader ?? (delegate { return null; }),
                fullWindowCapture: fullWindowCapture,
                clipboardRetryAttempts: clipboardRetryAttempts,
                clipboardRetryIntervalMs: clipboardRetryIntervalMs);
        }

        private void ScriptPageAppearance(int width, int height)
        {
            _invoker.On("PageAppearanceGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "qq", "Standard", "blank", (short)7, true, (short)width, (short)height, 0, 0 });
            });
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
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail);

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
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail);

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
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail);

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
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail);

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
                ToolException ex = Assert.Throws<ToolException>(() => bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail));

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
        public void ClipboardReaderThrowingFallsThroughToPreviewFailed()
        {
            // Regression: Lane 2 must catch ANY clipboard-reader
            // failure (not only ComInvocationException) and fall
            // through cleanly to preview_failed.
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", new byte[0]);
            _invoker.OnReturns("PageThumbnailToClipboard", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                clipboardReader: delegate { throw new InvalidOperationException("clipboard exploded"); }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail));

                Assert.Equal("preview_failed", ex.Code.ToWireString());
                Dictionary<string, object> details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("preview_failed", details["reason"]);
                var lanes = Assert.IsType<List<object>>(details["lanes_attempted"]);
                Assert.Contains("clipboard_thumbnail", lanes.Select(o => o.ToString()));
                var failures = Assert.IsType<List<object>>(details["lane_failures"]);
                Assert.Equal(2, failures.Count);
                Assert.Contains("clipboard exploded", failures[1].ToString());
            }
        }

        [Fact]
        public void ClipboardImageReaderOnStaThreadDoesNotThrowEntryPointNotFound()
        {
            // Regression: the P/Invoke must bind the real Win32 export
            // IsClipboardFormatAvailable (the old IsClipboardFormat
            // entry point does not exist). On an STA thread the read
            // either returns bytes or null (no DIB on the clipboard);
            // it must never throw EntryPointNotFoundException.
            Exception failure = null;
            bool completed = false;
            var thread = new Thread((ThreadStart)delegate
            {
                try { ClipboardImageReader.ReadDibAsBmp(); }
                catch (Exception ex) { failure = ex; }
                completed = true;
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
            Assert.True(completed);
            Assert.Null(failure);
            Assert.False(failure is EntryPointNotFoundException);
            Assert.False(failure is ExternalException && failure.Message.Contains("IsClipboardFormat"));
        }

        [Fact]
        public void ModalDialogFailsFastBeforeAnyComCall()
        {
            var dialog = new ModalDialogInfo { Title = "Citect Graphics Builder", Text = "Save changes?" };

            using (GraphicsBuilderBridge bridge = CreateBridge(modalProbe: delegate { return dialog; }))
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail));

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
                ToolException ex = Assert.Throws<ToolException>(() => bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail));

                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
                Assert.Equal(0, _invoker.CallCount("PageThumbnailToClipboard"));
            }
        }

        // ------------------------------------------------------------------
        // Ticket #25: mode:"full" PrintWindow lane (injected delegate;
        // production Win32 lane returns null for no-window/iconic/0-size,
        // exercised here as a null-returning delegate) with silent
        // fallback to the exact V1 thumbnail lane order.
        // ------------------------------------------------------------------

        // Ticket #60 (ADR-0022 Probe 1): mode:"full" now runs the
        // uncropped clipboard_full lane BEFORE full_window, so the old
        // #25 test above (full_window with zero PageThumbnailToClipboard
        // calls) is superseded by the fallback test below plus the new
        // clipboard_full primary-lane tests.

        [Fact]
        public void FullModeClipboardFullIsPrimaryLaneReEncodesBmpToPngAndReportsUncropped()
        {
            byte[] bmp = TestImages.MakeBmp(8, 5);
            object[] clipboardArgs = null;
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            ScriptPageAppearance(8, 5);
            _invoker.On("PageThumbnailToClipboard", delegate(object[] args)
            {
                clipboardArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(
                clipboardReader: delegate { return bmp; },
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal(PreviewCaptureSources.ClipboardFull, capture.CaptureSource);
                Assert.Equal("clipboard_full", capture.CaptureSource);
                Assert.Equal("image/png", capture.MimeType);
                Assert.Equal(8, capture.Width);
                Assert.Equal(5, capture.Height);
                Assert.Equal<int?>(8, capture.PageWidth);
                Assert.Equal<int?>(5, capture.PageHeight);
                Assert.Equal<bool?>(false, capture.Cropped);
                Assert.NotEqual(bmp, capture.ImageBytes);
                Assert.True(capture.ImageBytes.Length >= 8
                    && capture.ImageBytes[0] == 0x89 && capture.ImageBytes[1] == 0x50
                    && capture.ImageBytes[2] == 0x4E && capture.ImageBytes[3] == 0x47,
                    "clipboard_full BMP must be re-encoded to PNG");
                Assert.Equal((short)512, clipboardArgs[0]);
                Assert.Equal(0, fullCalls);
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
            }
        }

        [Fact]
        public void FullModeClipboardFullRequestsPageWidth()
        {
            byte[] bmp = TestImages.MakeBmp(6, 4);
            object[] clipboardArgs = null;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            ScriptPageAppearance(1920, 1080);
            _invoker.On("PageThumbnailToClipboard", delegate(object[] args)
            {
                clipboardArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(clipboardReader: delegate { return bmp; }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal("clipboard_full", capture.CaptureSource);
                Assert.Equal((short)1920, clipboardArgs[0]);
                Assert.Equal<int?>(1920, capture.PageWidth);
                Assert.Equal<int?>(1080, capture.PageHeight);
                Assert.Equal<bool?>(true, capture.Cropped);
            }
        }

        [Fact]
        public void FullModeClipboardFullRetriesUntilClipboardSettles()
        {
            byte[] bmp = TestImages.MakeBmp(8, 5);
            int reads = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            ScriptPageAppearance(8, 5);
            _invoker.OnReturns("PageThumbnailToClipboard", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                clipboardReader: delegate { reads++; return reads < 3 ? null : bmp; },
                clipboardRetryAttempts: 5, clipboardRetryIntervalMs: 0))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal("clipboard_full", capture.CaptureSource);
                Assert.Equal(3, reads);
            }
        }

        [Fact]
        public void FullModePortraitPageRequestsLongerDimensionForClipboardFull()
        {
            byte[] bmp = TestImages.MakeBmp(10, 18);
            object requestedSize = null;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            ScriptPageAppearance(1080, 1920);
            _invoker.On("PageThumbnailToClipboard", delegate (object[] args)
            {
                requestedSize = args != null && args.Length > 0 ? args[0] : null;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(clipboardReader: delegate { return bmp; }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal("clipboard_full", capture.CaptureSource);
                Assert.Equal((short)1920, requestedSize);
            }
        }

        [Fact]
        public void FullModeFallsBackToFullWindowWithCroppedTrueWhenClipboardFullUnavailable()
        {
            byte[] fullPng = TestImages.MakePng(8, 5);
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            ScriptPageAppearance(1920, 1080);
            _invoker.OnReturns("PageThumbnailToClipboard", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return fullPng; }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal("full_window", capture.CaptureSource);
                Assert.Equal("image/png", capture.MimeType);
                Assert.Equal(8, capture.Width);
                Assert.Equal(5, capture.Height);
                Assert.Equal<int?>(1920, capture.PageWidth);
                Assert.Equal<int?>(1080, capture.PageHeight);
                Assert.Equal<bool?>(true, capture.Cropped);
                Assert.Equal(fullPng, capture.ImageBytes);
                Assert.Equal(1, fullCalls);
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
                Assert.Equal(1, _invoker.CallCount("PageThumbnailToClipboard"));
            }
        }

        [Fact]
        public void FullModeRpcSessionLossFromPageAppearancePropagates()
        {
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnThrows("PageAppearanceGetEx", RpcCallFailed, "RPC server unavailable");

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CapturePreview("qq", "Home", PreviewModes.Full));

                Assert.Equal("internal_error", ex.Code.ToWireString());
                Assert.Equal(0, fullCalls);
                Assert.Equal(0, _invoker.CallCount("PageThumbnailToClipboard"));
            }
        }

        [Fact]
        public void FullModeRpcSessionLossFromClipboardFullPropagatesWithoutFallback()
        {
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            ScriptPageAppearance(1920, 1080);
            _invoker.OnThrows("PageThumbnailToClipboard", RpcCallFailed, "RPC call failed");

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CapturePreview("qq", "Home", PreviewModes.Full));

                Assert.Equal("internal_error", ex.Code.ToWireString());
                Assert.Equal(0, fullCalls);
            }
        }

        [Fact]
        public void FullModeUnavailableWindowFallsBackToComThumbnail()
        {
            // The production delegate returns null when there is no
            // ctDraw window (headless), the window stays iconic, or the
            // client rect is 0-sized (ADR 0015 Lane A failure modes).
            byte[] png = TestImages.MakePng(6, 4);
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", png);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return null; }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal("com_thumbnail", capture.CaptureSource);
                Assert.Equal(png, capture.ImageBytes);
                Assert.Equal(1, fullCalls);
                Assert.Equal(1, _invoker.CallCount("PageGetThumbnail"));
            }
        }

        [Fact]
        public void FullModeBlankCaptureFallsBackToComThumbnail()
        {
            byte[] blankPng = TestImages.MakePng(4, 4, blank: true);
            byte[] goodPng = TestImages.MakePng(4, 4);
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", goodPng);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { return blankPng; }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal("com_thumbnail", capture.CaptureSource);
                Assert.Equal(goodPng, capture.ImageBytes);
            }
        }

        [Fact]
        public void FullModeThrowingCaptureFallsBackToComThumbnail()
        {
            byte[] png = TestImages.MakePng(6, 4);
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", png);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { throw new InvalidOperationException("PrintWindow unavailable"); }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Full);

                Assert.Equal("com_thumbnail", capture.CaptureSource);
                Assert.Equal(png, capture.ImageBytes);
            }
        }

        [Fact]
        public void ThumbnailModeNeverInvokesFullCapture()
        {
            byte[] png = TestImages.MakePng(6, 4);
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", png);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", PreviewModes.Thumbnail);

                Assert.Equal("com_thumbnail", capture.CaptureSource);
                Assert.Equal(0, fullCalls);
            }
        }

        [Fact]
        public void AbsentModeDefaultsToThumbnailAndNeverInvokesFullCapture()
        {
            byte[] png = TestImages.MakePng(6, 4);
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", png);

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                PreviewCapture capture = bridge.CapturePreview("qq", "Home", null);

                Assert.Equal("com_thumbnail", capture.CaptureSource);
                Assert.Equal(0, fullCalls);
            }
        }

        [Fact]
        public void FullModeAllLanesFailingReportsClipboardFullFirst()
        {
            // Ticket #60 lane order supersedes #25: clipboard_full first,
            // then full_window, com_thumbnail, clipboard_thumbnail.
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageGetThumbnail", new byte[0]);
            _invoker.OnThrows("PageThumbnailToClipboard", DispEException, "no clipboard");

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { return null; }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CapturePreview("qq", "Home", PreviewModes.Full));

                Assert.Equal("preview_failed", ex.Code.ToWireString());
                Dictionary<string, object> details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                var lanes = Assert.IsType<List<object>>(details["lanes_attempted"]);
                Assert.Equal("clipboard_full", lanes[0].ToString());
                Assert.Equal("full_window", lanes[1].ToString());
                Assert.Contains("com_thumbnail", lanes.Select(o => o.ToString()));
                Assert.Contains("clipboard_thumbnail", lanes.Select(o => o.ToString()));
                var failures = Assert.IsType<List<object>>(details["lane_failures"]);
                Assert.Equal(4, failures.Count);
            }
        }

        [Fact]
        public void FullModeModalFailsFastBeforeFullCapture()
        {
            var dialog = new ModalDialogInfo { Title = "Citect Graphics Builder", Text = "Save changes?" };
            int fullCalls = 0;

            using (GraphicsBuilderBridge bridge = CreateBridge(
                modalProbe: delegate { return dialog; },
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CapturePreview("qq", "Home", PreviewModes.Full));

                Assert.Equal("builder_modal_dialog", ex.Code.ToWireString());
                Assert.Equal(0, fullCalls);
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
                Assert.Equal(0, _invoker.CallCount("PageThumbnailToClipboard"));
            }
        }

        [Fact]
        public void FullModeProjectMismatchFailsBeforeFullCapture()
        {
            int fullCalls = 0;
            _invoker.OnReturns("ProjectSelected", "Example");

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CapturePreview("qq", "Home", PreviewModes.Full));

                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, fullCalls);
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
                Assert.Equal(0, _invoker.CallCount("PageThumbnailToClipboard"));
            }
        }

        [Fact]
        public void UnknownModeFailsValidationBeforeAnyLane()
        {
            int fullCalls = 0;

            using (GraphicsBuilderBridge bridge = CreateBridge(
                fullWindowCapture: delegate { fullCalls++; return TestImages.MakePng(8, 5); }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CapturePreview("qq", "Home", "huge"));

                Assert.Equal("validation_failed", ex.Code.ToWireString());
                Assert.Equal(0, fullCalls);
                Assert.Equal(0, _invoker.CallCount("ProjectSelected"));
                Assert.Equal(0, _invoker.CallCount("PageGetThumbnail"));
            }
        }
    }
}
