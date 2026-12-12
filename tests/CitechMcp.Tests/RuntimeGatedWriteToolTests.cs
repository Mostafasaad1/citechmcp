using System;
using System.Collections.Generic;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #30 gated Runtime writes (<c>runtime_write_tag</c>,
    /// <c>runtime_call_cicode</c>) through the dispatch boundary and
    /// direct service calls against <see cref="FakeCtApiRuntimeBridge"/>:
    /// gate-first refusals with zero bridge contact (and the flag named),
    /// gate-open success shapes with verbatim string/expression
    /// forwarding, unknown-tag 424 → not_found, Citect-status Cicode
    /// failures as data, Win32 transport/not-running and load whole-call
    /// shapes mirroring ticket #29 reads, attempt logging (refused +
    /// executed, expression heads truncated), and read-only tools
    /// unaffected by the flag either way. Fully offline — the fake
    /// native counters at the adapter seam live in
    /// <c>CtApiRuntimeAdapterTests</c>; no real <c>ctapi.dll</c> load, no
    /// live Runtime touched.
    /// </summary>
    public sealed class RuntimeGatedWriteToolTests
    {
        private readonly FakeCtApiRuntimeBridge _bridge;
        private readonly CapturingLogger _logger;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public RuntimeGatedWriteToolTests()
        {
            _bridge = new FakeCtApiRuntimeBridge();
            _logger = new CapturingLogger();
            _registry = new ToolRegistry();
            _registry.Register(RuntimeStatusTool.CreateDefinition());
            _registry.Register(RuntimeReadTagsTool.CreateDefinition());
            _registry.Register(RuntimeCaptureScreenshotTool.CreateDefinition());
            _registry.Register(RuntimeWriteTagTool.CreateDefinition());
            _registry.Register(RuntimeCallCicodeTool.CreateDefinition());
            _context = new ToolContext(new FakeCitectHostEnvironment(), new FakeGraphicsBuilderBridge(), _logger)
            {
                RuntimeBridge = _bridge,
                RuntimeWritesAllowed = false
            };
        }

        private sealed class CapturingLogger : ICitechMcpLogger
        {
            public List<string> Infos { get; } = new List<string>();

            public List<string> Warnings { get; } = new List<string>();

            public List<string> Errors { get; } = new List<string>();

            public void Info(string message)
            {
                Infos.Add(message);
            }

            public void Warning(string message)
            {
                Warnings.Add(message);
            }

            public void Error(string message, Exception exception = null)
            {
                Errors.Add(message);
            }
        }

        private static Dictionary<string, object> Args(params object[] pairs)
        {
            var arguments = new Dictionary<string, object>();
            for (int i = 0; i + 1 < pairs.Length; i += 2)
            {
                arguments[(string)pairs[i]] = pairs[i + 1];
            }

            return arguments;
        }

        private ToolResult Write(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(RuntimeWriteTagTool.ToolName, arguments, _context);
        }

        private ToolResult CallCicode(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(RuntimeCallCicodeTool.ToolName, arguments, _context);
        }

        private ToolResult ReadTags()
        {
            return _registry.Dispatch(RuntimeReadTagsTool.ToolName, new Dictionary<string, object>
            {
                { "tag_names", new List<object> { "Bool_MotorRun" } }
            }, _context);
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> DetailsOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private string AllWarnings()
        {
            return string.Join("\n", _logger.Warnings);
        }

        private string AllInfos()
        {
            return string.Join("\n", _logger.Infos);
        }

        // ------------------------------------------------------------------
        // Gate off — refused first, zero bridge contact (story 23)
        // ------------------------------------------------------------------

        [Fact]
        public void GateOffWriteRefusedBeforeBridgeNamingFlagAndLogged()
        {
            _bridge.TagValues["Bool_MotorRun"] = "1";

            ToolResult result = Write(Args(
                "project_name", "PumpDemoLive",
                "tag_name", "Bool_MotorRun",
                "value", "0"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Assert.Contains("--allow-runtime-writes", result.Error.Message);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_writes_disabled", details["reason"]);
            Assert.Equal("--allow-runtime-writes", details["flag"]);

            Assert.Equal(0, _bridge.WriteTagCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Equal("1", _bridge.TagValues["Bool_MotorRun"]);

            Assert.Contains("runtime_write_tag refused", AllWarnings());
            Assert.Contains("Bool_MotorRun", AllWarnings());
            Assert.Contains("runtime_writes_disabled", AllWarnings());
            Assert.Empty(_logger.Infos);
        }

        [Fact]
        public void GateOffCicodeRefusedBeforeBridgeNamingFlagAndLogged()
        {
            ToolResult result = CallCicode(Args(
                "project_name", "PumpDemoLive",
                "expression", "Version(0)"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Contains("--allow-runtime-writes", result.Error.Message);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_writes_disabled", details["reason"]);
            Assert.Equal("--allow-runtime-writes", details["flag"]);

            Assert.Equal(0, _bridge.CallCicodeCallCount);
            Assert.Empty(_bridge.CallLog);

            Assert.Contains("runtime_call_cicode refused", AllWarnings());
            Assert.Contains("Version(0)", AllWarnings());
        }

        [Fact]
        public void GateOffRefusesEvenBeforeArgumentValidation()
        {
            // GATE FIRST: even malformed calls get the gate refusal
            // (both are validation_failed; the reason proves the order).
            ToolResult write = Write(new Dictionary<string, object>());
            ToolResult cicode = CallCicode(new Dictionary<string, object>());

            Assert.False(write.Ok);
            Assert.Equal("runtime_writes_disabled", DetailsOf(write)["reason"]);
            Assert.False(cicode.Ok);
            Assert.Equal("runtime_writes_disabled", DetailsOf(cicode)["reason"]);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void GateOffServiceDirectCallsRefusedBeforeBridge()
        {
            // Every entry path: bypassing dispatch and calling the
            // service directly still fails closed with zero bridge calls.
            var service = new RuntimeService(_context);

            ToolException writeEx = Assert.Throws<ToolException>(delegate
            {
                service.RuntimeWriteTag(Args("tag_name", "Bool_MotorRun", "value", "0"));
            });
            Assert.Equal(ToolErrorCode.ValidationFailed, writeEx.Code);
            var writeDetails = Assert.IsType<Dictionary<string, object>>(writeEx.Details);
            Assert.Equal("runtime_writes_disabled", writeDetails["reason"]);

            ToolException cicodeEx = Assert.Throws<ToolException>(delegate
            {
                service.RuntimeCallCicode(Args("expression", "Version(0)"));
            });
            Assert.Equal(ToolErrorCode.ValidationFailed, cicodeEx.Code);
            var cicodeDetails = Assert.IsType<Dictionary<string, object>>(cicodeEx.Details);
            Assert.Equal("runtime_writes_disabled", cicodeDetails["reason"]);

            Assert.Empty(_bridge.CallLog);
            Assert.Contains("runtime_write_tag refused", AllWarnings());
            Assert.Contains("runtime_call_cicode refused", AllWarnings());
        }

        // ------------------------------------------------------------------
        // Gate on — runtime_write_tag (story 23)
        // ------------------------------------------------------------------

        [Fact]
        public void GateOnWriteSuccessShapeEchoesTagValueAndProject()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Bool_MotorRun"] = "1";

            ToolResult result = Write(Args(
                "project_name", "PumpDemoLive",
                "tag_name", "Bool_MotorRun",
                "value", "0"));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("Bool_MotorRun", data["tag_name"]);
            Assert.Equal("0", data["value_written"]);
            Assert.Equal("PumpDemoLive", data["project_name"]);

            Assert.Equal(1, _bridge.WriteTagCallCount);
            Assert.Equal("Bool_MotorRun", _bridge.LastWriteTagName);
            Assert.Equal("0", _bridge.LastWriteValue);
            Assert.Equal("0", _bridge.TagValues["Bool_MotorRun"]);

            Assert.Contains("runtime_write_tag executed", AllInfos());
            Assert.Contains("Bool_MotorRun", AllInfos());
            Assert.Contains("outcome=success", AllInfos());
        }

        [Fact]
        public void GateOnWriteValueForwardedVerbatimWithoutCoercion()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Real_LevelPct"] = "0";

            ToolResult result = Write(Args(
                "tag_name", "Real_LevelPct",
                "value", "3.14"));

            Assert.True(result.Ok);
            Assert.Equal("3.14", DataOf(result)["value_written"]);
            Assert.Equal("3.14", _bridge.LastWriteValue);
            Assert.Equal("3.14", _bridge.TagValues["Real_LevelPct"]);
            Assert.Null(DataOf(result)["project_name"]);
        }

        [Fact]
        public void GateOnWriteNonStringValueRejectedBeforeBridge()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Bool_MotorRun"] = "1";

            ToolResult numeric = Write(Args("tag_name", "Bool_MotorRun", "value", (object)1));
            Assert.False(numeric.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, numeric.Error.Code);
            Assert.Contains("must be a string", numeric.Error.Message);

            ToolResult boolean = Write(Args("tag_name", "Bool_MotorRun", "value", (object)true));
            Assert.False(boolean.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, boolean.Error.Code);

            Assert.Equal(0, _bridge.WriteTagCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Equal("1", _bridge.TagValues["Bool_MotorRun"]);
        }

        [Fact]
        public void GateOnWriteMissingOrBlankArgumentsRejectedBeforeBridge()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Bool_MotorRun"] = "1";

            ToolResult missingValue = Write(Args("tag_name", "Bool_MotorRun"));
            Assert.False(missingValue.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, missingValue.Error.Code);

            ToolResult missingTag = Write(Args("value", "0"));
            Assert.False(missingTag.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, missingTag.Error.Code);

            ToolResult blankTag = Write(Args("tag_name", "   ", "value", "0"));
            Assert.False(blankTag.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, blankTag.Error.Code);

            Assert.Equal(0, _bridge.WriteTagCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void GateOnWriteInvalidProjectNameRejectedBeforeBridge()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Bool_MotorRun"] = "1";

            ToolResult result = Write(Args(
                "project_name", "../evil",
                "tag_name", "Bool_MotorRun",
                "value", "0"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.WriteTagCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void GateOnWriteUnknownTag424MapsToNotFoundWithDetails()
        {
            _context.RuntimeWritesAllowed = true;
            // __NoSuchTag__ not in the fake store => designed-for 424.

            ToolResult result = Write(Args("tag_name", "__NoSuchTag__", "value", "1"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("not_found", result.Error.WireCode);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("__NoSuchTag__", details["tag_name"]);
            Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 424u, details["gle"]);
            Assert.Equal(424, details["citect_status"]);

            Assert.Equal(1, _bridge.WriteTagCallCount);
            Assert.Contains("runtime_write_tag executed", AllWarnings());
            Assert.Contains("outcome=failed", AllWarnings());
        }

        [Fact]
        public void GateOnWriteOtherCitectStatusMapsToValidationFailed()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Bad"] = "0";
            _bridge.TagWriteErrorGles["Bad"] = RuntimeCtApiErrors.CitectErrorBase + 999u;

            ToolResult result = Write(Args("tag_name", "Bad", "value", "1"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal(999, details["citect_status"]);
            Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 999u, details["gle"]);
        }

        [Fact]
        public void GateOnWriteOtherWin32TransportMapsToInternalError()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Bool_MotorRun"] = "1";
            _bridge.TagWriteErrorGles["Bool_MotorRun"] = 5u;

            ToolResult result = Write(Args("tag_name", "Bool_MotorRun", "value", "0"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.InternalError, result.Error.Code);
            Assert.Equal(5u, DetailsOf(result)["gle"]);
        }

        // ------------------------------------------------------------------
        // Gate on — runtime_call_cicode (story 23)
        // ------------------------------------------------------------------

        [Fact]
        public void GateOnCicodeSuccessReturnsRetAndResultString()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.CicodeReturnValue = 1u;
            _bridge.CicodeResult = "8";

            ToolResult result = CallCicode(Args(
                "project_name", "PumpDemoLive",
                "expression", "Version(0)"));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("Version(0)", data["expression"]);
            Assert.Equal("PumpDemoLive", data["project_name"]);
            Assert.Equal(true, data["success"]);
            Assert.Equal(1u, data["return_value"]);
            Assert.Equal("8", data["result"]);
            Assert.False(data.ContainsKey("gle"));
            Assert.False(data.ContainsKey("citect_status"));

            Assert.Equal(1, _bridge.CallCicodeCallCount);
            Assert.Equal("Version(0)", _bridge.LastCicodeExpression);
            Assert.Contains("runtime_call_cicode executed", AllInfos());
            Assert.Contains("outcome=success", AllInfos());
        }

        [Fact]
        public void GateOnCicodeCitectStatusFailureIsDataSuccessFalse()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.CicodeErrorGle = RuntimeCtApiErrors.CitectErrorBase + 999u;
            _bridge.CicodeResult = string.Empty;

            ToolResult result = CallCicode(Args("expression", "NoSuchFunction(0)"));

            // Function errors are data (like compile failures): tool ok.
            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("NoSuchFunction(0)", data["expression"]);
            Assert.Equal(false, data["success"]);
            Assert.Equal(0u, data["return_value"]);
            Assert.Equal(string.Empty, data["result"]);
            Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 999u, data["gle"]);
            Assert.Equal(999, data["citect_status"]);
            Assert.Contains("failed-as-data", AllWarnings());
        }

        [Fact]
        public void GateOnCicodeFalseWithGleZeroIsDataSuccessFalse()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.CicodeToReturn = RuntimeCicodeCallResult.Failed("Version(0)", 0, string.Empty, 0u, "ctCicode returned FALSE.");

            ToolResult result = CallCicode(Args("expression", "Version(0)"));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["success"]);
            Assert.Equal(0u, data["gle"]);
            Assert.Null(data["citect_status"]);
        }

        [Fact]
        public void GateOnCicodeWin32NotRunningGleIsWholeCallErrorNotData()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.CicodeErrorGle = RuntimeCtApiErrors.ErrorPipeNotConnected; // 233

            ToolResult result = CallCicode(Args("expression", "Version(0)"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_not_running", details["reason"]);
            Assert.Equal(233u, details["gle"]);
            Assert.Null(details["citect_status"]);
        }

        [Fact]
        public void GateOnCicodeOtherWin32TransportIsInternalWholeCallError()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.CicodeErrorGle = 5u;

            ToolResult result = CallCicode(Args("expression", "Version(0)"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.InternalError, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("ctapi_transport_failed", details["reason"]);
            Assert.Equal(5u, details["gle"]);
            Assert.Null(details["citect_status"]);
        }

        [Fact]
        public void GateOnCicodeExpressionForwardedVerbatimWithoutTrimming()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.CicodeReturnValue = 1u;
            _bridge.CicodeResult = "8";
            const string expression = " Version(0) ";

            ToolResult result = CallCicode(Args("expression", expression));

            Assert.True(result.Ok);
            Assert.Equal(expression, _bridge.LastCicodeExpression);
            Assert.Equal(expression, DataOf(result)["expression"]);
        }

        [Fact]
        public void GateOnCicodeMissingBlankOrNonStringExpressionRejectedBeforeBridge()
        {
            _context.RuntimeWritesAllowed = true;

            ToolResult missing = CallCicode(new Dictionary<string, object>());
            Assert.False(missing.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, missing.Error.Code);

            ToolResult blank = CallCicode(Args("expression", "   "));
            Assert.False(blank.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, blank.Error.Code);

            ToolResult numeric = CallCicode(Args("expression", (object)42));
            Assert.False(numeric.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, numeric.Error.Code);

            Assert.Equal(0, _bridge.CallCicodeCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void GateOnCicodeInvalidProjectNameRejectedBeforeBridge()
        {
            _context.RuntimeWritesAllowed = true;

            ToolResult result = CallCicode(Args(
                "project_name", "a/b",
                "expression", "Version(0)"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.CallCicodeCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        // ------------------------------------------------------------------
        // Whole-call shapes mirroring the read lane (#29)
        // ------------------------------------------------------------------

        [Fact]
        public void NotRunningConnectGlesMirrorReadShapesForBothGatedTools()
        {
            _context.RuntimeWritesAllowed = true;
            _bridge.TagValues["Bool_MotorRun"] = "1";

            _bridge.ConnectGle = RuntimeCtApiErrors.ErrorFileNotFound; // 2
            ToolResult write = Write(Args("tag_name", "Bool_MotorRun", "value", "0"));
            Assert.False(write.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, write.Error.Code);
            Assert.Equal("runtime_not_running", DetailsOf(write)["reason"]);
            Assert.Equal(2u, DetailsOf(write)["gle"]);

            _bridge.ConnectGle = RuntimeCtApiErrors.ErrorPipeNotConnected; // 233
            ToolResult cicode = CallCicode(Args("expression", "Version(0)"));
            Assert.False(cicode.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, cicode.Error.Code);
            Assert.Equal("runtime_not_running", DetailsOf(cicode)["reason"]);
            Assert.Equal(233u, DetailsOf(cicode)["gle"]);

            // Bridge-thrown whole-call failures are still logged attempts.
            Assert.Contains("outcome=error", AllWarnings());
        }

        [Fact]
        public void LoadFailureMirrorsReadShapeForBothGatedTools()
        {
            _context.RuntimeWritesAllowed = true;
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

            ToolResult write = Write(Args("tag_name", "Bool_MotorRun", "value", "0"));
            Assert.False(write.Ok);
            Assert.Equal(ToolErrorCode.InternalError, write.Error.Code);
            Assert.Equal("internal_error", write.Error.WireCode);
            Assert.Equal("ctapi_load_failed", DetailsOf(write)["reason"]);
            Assert.Equal(126u, DetailsOf(write)["gle"]);
            Assert.Contains("ctapi.dll", (string)DetailsOf(write)["detail"]);

            ToolResult cicode = CallCicode(Args("expression", "Version(0)"));
            Assert.False(cicode.Ok);
            Assert.Equal(ToolErrorCode.InternalError, cicode.Error.Code);
            Assert.Equal(126u, DetailsOf(cicode)["gle"]);
        }

        [Fact]
        public void GateOnWithoutBridgeConfiguredIsInternalError()
        {
            _context.RuntimeWritesAllowed = true;
            _context.RuntimeBridge = null;

            ToolResult result = Write(Args("tag_name", "Bool_MotorRun", "value", "0"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.InternalError, result.Error.Code);
        }

        // ------------------------------------------------------------------
        // Logging truncation + flag-independence of the read-only tools
        // ------------------------------------------------------------------

        [Fact]
        public void LongExpressionIsTruncatedToHeadInLogsRefusedAndExecuted()
        {
            string longExpression = "Version(" + new string('x', 500) + ")";

            // Refused path (gate off).
            ToolResult refused = CallCicode(Args("expression", longExpression));
            Assert.False(refused.Ok);
            string warnings = AllWarnings();
            Assert.Contains(new string('x', 190), warnings);
            Assert.DoesNotContain(new string('x', 250), warnings);
            Assert.Contains("...", warnings);

            // Executed path (gate on, fake success).
            _logger.Warnings.Clear();
            _logger.Infos.Clear();
            _context.RuntimeWritesAllowed = true;
            ToolResult executed = CallCicode(Args("expression", longExpression));
            Assert.True(executed.Ok);
            string infos = AllInfos();
            Assert.Contains(new string('x', 190), infos);
            Assert.DoesNotContain(new string('x', 250), infos);
        }

        [Fact]
        public void ReadOnlyToolsBehaveIdenticallyWithAndWithoutFlag()
        {
            _bridge.TagValues["Bool_MotorRun"] = "1";

            _context.RuntimeWritesAllowed = false;
            ToolResult off = ReadTags();
            Assert.True(off.Ok);
            var offTags = Assert.IsType<List<object>>(DataOf(off)["tags"]);
            Assert.Equal("1", Assert.IsType<Dictionary<string, object>>(offTags[0])["value"]);

            _context.RuntimeWritesAllowed = true;
            ToolResult on = ReadTags();
            Assert.True(on.Ok);
            var onTags = Assert.IsType<List<object>>(DataOf(on)["tags"]);
            Assert.Equal("1", Assert.IsType<Dictionary<string, object>>(onTags[0])["value"]);

            Assert.Equal(2, _bridge.ReadTagsCallCount);
        }
    }
}
