using System.Collections.Generic;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #29 read-only Runtime tools (<c>runtime_status</c>,
    /// <c>runtime_read_tags</c>, <c>runtime_capture_screenshot</c>)
    /// through the dispatch boundary against
    /// <see cref="FakeCtApiRuntimeBridge"/>: status-as-data (never an
    /// error), per-tag partial reads with spike-frozen 424→not_found,
    /// verbatim garbage REAL passthrough, Win32 gle 2/233 whole-call
    /// runtime_not_running, load-failure internal_error, argument
    /// validation before bridge contact, and screenshot
    /// success/not-running/wrong-window shapes. Fully offline — no
    /// <c>ctapi.dll</c> load, no live Runtime touched.
    /// </summary>
    public sealed class RuntimeToolTests
    {
        private readonly FakeCtApiRuntimeBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public RuntimeToolTests()
        {
            _bridge = new FakeCtApiRuntimeBridge();
            _registry = new ToolRegistry();
            _registry.Register(RuntimeStatusTool.CreateDefinition());
            _registry.Register(RuntimeReadTagsTool.CreateDefinition());
            _registry.Register(RuntimeCaptureScreenshotTool.CreateDefinition());
            _context = new ToolContext(new FakeCitectHostEnvironment(), new FakeGraphicsBuilderBridge(), null)
            {
                RuntimeBridge = _bridge
            };
        }

        private ToolResult Status(string projectName = null)
        {
            var arguments = new Dictionary<string, object>();
            if (projectName != null)
            {
                arguments["project_name"] = projectName;
            }

            return _registry.Dispatch(RuntimeStatusTool.ToolName, arguments, _context);
        }

        private ToolResult ReadTags(IEnumerable<string> tagNames, string projectName = null)
        {
            var arguments = new Dictionary<string, object>();
            if (projectName != null)
            {
                arguments["project_name"] = projectName;
            }

            if (tagNames != null)
            {
                var list = new List<object>();
                foreach (string name in tagNames)
                {
                    list.Add(name);
                }

                arguments["tag_names"] = list;
            }

            return _registry.Dispatch(RuntimeReadTagsTool.ToolName, arguments, _context);
        }

        private ToolResult Screenshot(string projectName = null)
        {
            var arguments = new Dictionary<string, object>();
            if (projectName != null)
            {
                arguments["project_name"] = projectName;
            }

            return _registry.Dispatch(RuntimeCaptureScreenshotTool.ToolName, arguments, _context);
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static List<Dictionary<string, object>> TagsOf(ToolResult result)
        {
            var tags = Assert.IsType<List<object>>(DataOf(result)["tags"]);
            var entries = new List<Dictionary<string, object>>();
            foreach (object tag in tags)
            {
                entries.Add(Assert.IsType<Dictionary<string, object>>(tag));
            }

            return entries;
        }

        private static Dictionary<string, object> ErrorOf(Dictionary<string, object> entry)
        {
            return Assert.IsType<Dictionary<string, object>>(entry["error"]);
        }

        private static Dictionary<string, object> DetailsOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        // ------------------------------------------------------------------
        // runtime_status — data, never an error (story 19)
        // ------------------------------------------------------------------

        [Fact]
        public void StatusNotRunningIsDataNotError()
        {
            // Fake default: no StatusToReturn => not-running snapshot.
            ToolResult result = Status();

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["running"]);
            Assert.Equal(false, data["connected"]);
            Assert.Null(data["project_name"]);
            Assert.Empty(Assert.IsType<List<object>>(data["servers"]));
        }

        [Fact]
        public void StatusRunningReportsInventoryAndNullProject()
        {
            _bridge.StatusToReturn = new RuntimeStatusSnapshot
            {
                Running = true,
                Connected = true,
                ProjectName = null,
                Servers = new List<RuntimeServerProcess>
                {
                    new RuntimeServerProcess { ProcessName = "Citect32", ProcessId = 20524, WindowTitle = "PumpDemo" },
                    new RuntimeServerProcess { ProcessName = "Citect32", ProcessId = 21428, WindowTitle = null },
                    new RuntimeServerProcess { ProcessName = "RuntimeManager", ProcessId = 13772, WindowTitle = null }
                }
            };

            ToolResult result = Status();

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["running"]);
            Assert.Equal(true, data["connected"]);
            // ADR 0016: no CtAPI project accessor exists; production
            // never infers one — null even while running.
            Assert.Null(data["project_name"]);
            Assert.Null(data["ctapi_load_error"]);

            var servers = Assert.IsType<List<object>>(data["servers"]);
            Assert.Equal(3, servers.Count);
            var client = Assert.IsType<Dictionary<string, object>>(servers[0]);
            Assert.Equal("Citect32", client["process_name"]);
            Assert.Equal(20524, client["pid"]);
            Assert.Equal("PumpDemo", client["window_title"]);
        }

        [Fact]
        public void StatusLoadFailureStillReturnsData()
        {
            _bridge.LoadFailure = new ToolException(
                ToolErrorCode.InternalError,
                "CtAPI library could not be loaded: LoadLibrary failed (gle=126).",
                new Dictionary<string, object> { { "gle", 126u } });

            ToolResult result = Status();

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.False((bool)data["running"]);
            Assert.False((bool)data["connected"]);
            Assert.Contains("gle=126", (string)data["ctapi_load_error"]);
        }

        [Fact]
        public void StatusWithoutBridgeConfiguredStillReturnsData()
        {
            _context.RuntimeBridge = null;

            ToolResult result = Status();

            Assert.True(result.Ok);
            Assert.Equal(false, DataOf(result)["running"]);
            Assert.Contains("not configured", string.Join(" ", result.Warnings));
        }

        [Fact]
        public void StatusInvalidProjectNameFailsValidation()
        {
            ToolResult result = Status("../evil");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Empty(_bridge.CallLog);
        }

        // ------------------------------------------------------------------
        // runtime_read_tags — partials, verbatim, frozen mapping (story 22)
        // ------------------------------------------------------------------

        [Fact]
        public void ReadPartialOneGoodOneUnknownTagOkOverall()
        {
            _bridge.TagValues["Bool_MotorRun"] = "1";
            // __NoSuchTag__ not configured => fake 424 (spike-frozen).

            ToolResult result = ReadTags(new[] { "Bool_MotorRun", "__NoSuchTag__" });

            Assert.True(result.Ok);
            List<Dictionary<string, object>> tags = TagsOf(result);
            Assert.Equal(2, tags.Count);

            Assert.Equal("Bool_MotorRun", tags[0]["name"]);
            Assert.Equal(true, tags[0]["ok"]);
            Assert.Equal("1", tags[0]["value"]);
            Assert.Null(tags[0]["error"]);

            Assert.Equal("__NoSuchTag__", tags[1]["name"]);
            Assert.Equal(false, tags[1]["ok"]);
            Assert.Null(tags[1]["value"]);
            Dictionary<string, object> error = ErrorOf(tags[1]);
            Assert.Equal("not_found", error["code"]);
            Assert.Equal(424, error["citect_status"]);
            Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 424u, error["gle"]);

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(2, data["tag_count"]);
            Assert.Equal(1, data["succeeded_count"]);
            Assert.Equal(1, data["failed_count"]);
        }

        [Fact]
        public void ReadVerbatimGarbageRealStringPassthrough()
        {
            // ADR 0016 Lane D anomaly: a garbage-but-ok string must
            // surface byte-for-byte, never parsed or sanitised.
            const string garbage = "1.42031000505912E+31";
            _bridge.TagValues["Real_SpeedRpm"] = garbage;

            ToolResult result = ReadTags(new[] { "Real_SpeedRpm" }, projectName: "PumpDemoLive");

            Assert.True(result.Ok);
            List<Dictionary<string, object>> tags = TagsOf(result);
            Assert.Equal(garbage, tags[0]["value"]);
            Assert.Equal("PumpDemoLive", DataOf(result)["project_name"]);
        }

        [Fact]
        public void ReadOtherCitectStatusMapsToPerTagValidationFailed()
        {
            _bridge.TagValues["Good"] = "0";
            _bridge.TagErrorGles["Bad"] = RuntimeCtApiErrors.CitectErrorBase + 999u;

            ToolResult result = ReadTags(new[] { "Good", "Bad" });

            Assert.True(result.Ok);
            List<Dictionary<string, object>> tags = TagsOf(result);
            Assert.Equal("0", tags[0]["value"]);
            Dictionary<string, object> error = ErrorOf(tags[1]);
            Assert.Equal("validation_failed", error["code"]);
            Assert.Equal(999, error["citect_status"]);
        }

        [Fact]
        public void ReadWin32Gle2WholeCallRuntimeNotRunning()
        {
            _bridge.ConnectGle = RuntimeCtApiErrors.ErrorFileNotFound;

            ToolResult result = ReadTags(new[] { "Bool_MotorRun" });

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_not_running", details["reason"]);
            Assert.Equal(2u, details["gle"]);
        }

        [Fact]
        public void ReadWin32Gle233WholeCallRuntimeNotRunning()
        {
            _bridge.ConnectGle = RuntimeCtApiErrors.ErrorPipeNotConnected;

            ToolResult result = ReadTags(new[] { "Bool_MotorRun" });

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_not_running", details["reason"]);
            Assert.Equal(233u, details["gle"]);
        }

        [Fact]
        public void ReadEmptyTagNamesFailsValidationBeforeBridge()
        {
            ToolResult result = ReadTags(new string[0]);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.ReadTagsCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void ReadMissingTagNamesFailsValidationBeforeBridge()
        {
            ToolResult result = ReadTags(null);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.ReadTagsCallCount);
        }

        [Fact]
        public void ReadBlankTagEntryFailsValidationBeforeBridge()
        {
            ToolResult result = ReadTags(new[] { "Bool_MotorRun", "   " });

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.ReadTagsCallCount);
        }

        [Fact]
        public void ReadInvalidProjectNameFailsValidationBeforeBridge()
        {
            ToolResult result = ReadTags(new[] { "Bool_MotorRun" }, projectName: "..\\evil");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.ReadTagsCallCount);
        }

        [Fact]
        public void ReadLoadFailureIsInternalErrorWithGleInDetails()
        {
            _bridge.LoadFailure = new ToolException(
                ToolErrorCode.InternalError,
                "CtAPI library could not be loaded: LoadLibrary('D:\\Bin\\ctapi.dll') failed (gle=126).",
                new Dictionary<string, object>
                {
                    { "reason", "ctapi_load_failed" },
                    { "detail", "LoadLibrary('D:\\Bin\\ctapi.dll') failed (gle=126)" },
                    { "gle", 126u },
                    { "citect_status", null }
                });

            ToolResult result = ReadTags(new[] { "Bool_MotorRun" });

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.InternalError, result.Error.Code);
            Assert.Equal("internal_error", result.Error.WireCode);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal(126u, details["gle"]);
            Assert.Contains("ctapi.dll", (string)details["detail"]);
        }

        [Fact]
        public void ReadWithoutBridgeConfiguredIsInternalError()
        {
            _context.RuntimeBridge = null;

            ToolResult result = ReadTags(new[] { "Bool_MotorRun" });

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.InternalError, result.Error.Code);
        }

        [Fact]
        public void ReadSuccessEntriesCarryNoQualityField()
        {
            // ctTagReadEx quality was not spike-proven (ADR 0016): the
            // tool deliberately omits quality rather than guessing the
            // CT_TAGVALUE_ITEMS layout.
            _bridge.TagValues["Bool_MotorRun"] = "1";

            ToolResult result = ReadTags(new[] { "Bool_MotorRun" });

            Assert.True(result.Ok);
            List<Dictionary<string, object>> tags = TagsOf(result);
            Assert.False(tags[0].ContainsKey("quality"));
        }

        // ------------------------------------------------------------------
        // runtime_capture_screenshot (story 24)
        // ------------------------------------------------------------------

        [Fact]
        public void ScreenshotSuccessReturnsImagePayloadAndRuntimeWindowSource()
        {
            byte[] png = TestImages.MakePng(6, 4);
            _bridge.ScreenshotToReturn = new PreviewCapture
            {
                ImageBytes = png,
                MimeType = "image/png",
                Width = 6,
                Height = 4,
                CaptureSource = PreviewCaptureSources.RuntimeWindow
            };

            ToolResult result = Screenshot("PumpDemoLive");

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("image/png", data["mime_type"]);
            Assert.Equal(6, data["width"]);
            Assert.Equal(4, data["height"]);
            Assert.Equal("runtime_window", data["capture_source"]);
            Assert.Equal("PumpDemoLive", data["project_name"]);
            Assert.Equal(png, result.ImageBytes);
            Assert.Equal("image/png", result.ImageMimeType);
            Assert.Equal("PumpDemoLive", _bridge.LastScreenshotProjectName);
            Assert.Equal(1, _bridge.ScreenshotCallCount);
        }

        [Fact]
        public void ScreenshotNotRunningIsValidationFailedRuntimeNotRunning()
        {
            // Fake default (ScreenshotToReturn null) mimics the
            // production adapter's no-qualifying-window mapping.
            ToolResult result = Screenshot();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("runtime_not_running", DetailsOf(result)["reason"]);
        }

        [Fact]
        public void ScreenshotWrongWindowIsValidationFailedRuntimeNotRunning()
        {
            // Wrong-window shape: e.g. only Studio/Builder/other-project
            // windows exist — the bridge refuses and names
            // runtime_not_running; the project filter reached it.
            _bridge.ScreenshotFailure = new ToolException(
                ToolErrorCode.ValidationFailed,
                "No Citect Runtime Client window is available to capture for Project 'PumpDemoLive'.",
                new Dictionary<string, object>
                {
                    { "reason", "runtime_not_running" },
                    { "project_name", "PumpDemoLive" }
                });

            ToolResult result = Screenshot("PumpDemoLive");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("runtime_not_running", DetailsOf(result)["reason"]);
            Assert.Equal("PumpDemoLive", _bridge.LastScreenshotProjectName);
        }

        [Fact]
        public void ScreenshotInvalidProjectNameFailsValidationBeforeBridge()
        {
            ToolResult result = Screenshot("a/b");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.ScreenshotCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void ScreenshotCorruptBytesFailPreviewFailed()
        {
            _bridge.ScreenshotToReturn = new PreviewCapture
            {
                ImageBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 },
                Width = 4,
                Height = 4,
                CaptureSource = PreviewCaptureSources.RuntimeWindow
            };

            ToolResult result = Screenshot();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.PreviewFailed, result.Error.Code);
        }
    }
}
