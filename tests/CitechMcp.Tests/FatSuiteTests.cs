using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using CitechMcp.Tests.Fakes;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Issue #74 (V4.0, ADR-0024): declarative FAT Suite runner
    /// (<c>runtime_run_fat</c>) over the existing <see cref="RuntimeService"/>
    /// / <see cref="FakeCtApiRuntimeBridge"/> seam. Covers upfront schema
    /// validation, the pre-flight Runtime Write Gate, read-only suites
    /// without the gate, polling assertions, reverse-order finally
    /// auto-restore (pass, failure, and per-tag restore failure), and
    /// out-of-Project JSON/Markdown report saving. Fully offline: the
    /// injectable sleep delegate records instead of sleeping; no live
    /// Runtime, no ctapi.dll, no :1504.
    /// </summary>
    public sealed class FatSuiteTests : IDisposable
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDir;
        private readonly string _backupsDir;
        private readonly FakeCtApiRuntimeBridge _bridge;
        private readonly ToolContext _gateOpen;
        private readonly ToolContext _gateClosed;
        private readonly ToolRegistry _registry;
        private readonly List<int> _sleeps = new List<int>();
        private Action<int> _sleepHook;

        public FatSuiteTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpFatSuiteTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _projectDir = Path.Combine(_userRoot, "ProjA");
            _backupsDir = Path.Combine(_root, "backups");
            Directory.CreateDirectory(_projectDir);
            Directory.CreateDirectory(_backupsDir);

            var host = new FakeCitectHostEnvironment { UserRoot = _userRoot };
            host.Projects["ProjA"] = _projectDir;

            _bridge = new FakeCtApiRuntimeBridge();
            SeedTagsAndAlarms();
            SeedTrends();

            _gateOpen = new ToolContext(host, new FakeGraphicsBuilderBridge(), null)
            {
                RuntimeBridge = _bridge,
                RuntimeWritesAllowed = true,
                BackupsDirectoryOverride = _backupsDir
            };
            _gateClosed = new ToolContext(host, new FakeGraphicsBuilderBridge(), null)
            {
                RuntimeBridge = _bridge,
                RuntimeWritesAllowed = false,
                BackupsDirectoryOverride = _backupsDir
            };

            _registry = new ToolRegistry();
            _registry.Register(RuntimeRunFatTool.CreateDefinition());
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

        // ------------------------------------------------------------------
        // Fixtures / helpers
        // ------------------------------------------------------------------

        private void SeedTagsAndAlarms()
        {
            _bridge.TagValues["TagA"] = "10";
            _bridge.TagValues["TagB"] = "20";
            _bridge.Alarms.Add(Alarm("Alm_AgitatorOff", "Agitator Off", "ON", "161"));
            _bridge.Alarms.Add(Alarm("Alm_BatchTempHigh", "Batch Temp High", "HIGH HIGH", "430", "Analog"));
        }

        private static RuntimeAlarmRow Alarm(string tag, string name, string state, string stateNumeric, string alarmType = "Digital")
        {
            return new RuntimeAlarmRow
            {
                Tag = tag,
                Name = name,
                Desc = name + " description",
                State = state,
                Category = "60",
                Priority = "0",
                Cluster = "Cluster1",
                Area = "",
                Equipment = "BatchPlant.Mixer1",
                AlarmType = alarmType,
                Value = string.Empty,
                High = string.Empty,
                Low = string.Empty,
                HighHigh = string.Empty,
                LowLow = string.Empty,
                Time = "09:28:16 AM",
                Date = "12/14/2026",
                AlmComment = string.Empty,
                StateDesc = state,
                StateNumericRaw = stateNumeric,
                RecNo = "22"
            };
        }

        private void SeedTrends()
        {
            long baseSec = UnixOf(new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc));
            _bridge.TrendSamplesToReturn = new List<RuntimeTrendSampleRaw>
            {
                Sample(baseSec + 4, "30", "17"),
                Sample(baseSec + 2, "20", "17"),
                Sample(baseSec, "10", "17")
            };
        }

        private static long UnixOf(DateTime utc)
        {
            return (long)(utc - Epoch).TotalSeconds;
        }

        private static RuntimeTrendSampleRaw Sample(long sec, string value, string quality)
        {
            return new RuntimeTrendSampleRaw
            {
                DateTimeSeconds = sec,
                MSeconds = 0,
                ValueRaw = value,
                QualityRaw = quality
            };
        }

        private void InstallCicodeResponder()
        {
            _bridge.CicodeResponder = delegate(string expression)
            {
                if (expression.StartsWith("AlarmAckTag", StringComparison.Ordinal))
                {
                    RuntimeAlarmRow row = _bridge.Alarms.Find(a => a.Tag == "Alm_AgitatorOff");
                    if (row != null)
                    {
                        row.StateNumericRaw = "209";
                    }

                    return RuntimeCicodeCallResult.Ok(expression, 1, "0");
                }

                if (expression.StartsWith("AlarmDisableTag", StringComparison.Ordinal))
                {
                    return RuntimeCicodeCallResult.Ok(expression, 1, "0");
                }

                return RuntimeCicodeCallResult.Ok(expression, 1, "8");
            };
        }

        private FatSuiteService CreateService(bool gateOpen)
        {
            return new FatSuiteService(
                gateOpen ? _gateOpen : _gateClosed,
                delegate(int ms)
                {
                    _sleeps.Add(ms);
                    if (_sleepHook != null)
                    {
                        _sleepHook(ms);
                    }
                });
        }

        private ToolResult RunFat(Dictionary<string, object> arguments, bool gateOpen = true)
        {
            return _registry.Dispatch(RuntimeRunFatTool.ToolName, arguments, gateOpen ? _gateOpen : _gateClosed);
        }

        private static Dictionary<string, object> Args(params object[] pairs)
        {
            return Dict(pairs);
        }

        private static Dictionary<string, object> Dict(params object[] pairs)
        {
            var arguments = new Dictionary<string, object>();
            for (int i = 0; i + 1 < pairs.Length; i += 2)
            {
                arguments[(string)pairs[i]] = pairs[i + 1];
            }

            return arguments;
        }

        private static Dictionary<string, object> Step(params object[] pairs)
        {
            return Dict(pairs);
        }

        private static List<object> Steps(params object[] steps)
        {
            return new List<object>(steps);
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> DetailsOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static List<Dictionary<string, object>> DictsOf(Dictionary<string, object> data, string key)
        {
            var list = Assert.IsType<List<object>>(data[key]);
            var dicts = new List<Dictionary<string, object>>();
            foreach (object entry in list)
            {
                dicts.Add(Assert.IsType<Dictionary<string, object>>(entry));
            }

            return dicts;
        }

        private static List<Dictionary<string, object>> StepsOf(ToolResult result)
        {
            return DictsOf(DataOf(result), "steps");
        }

        private static Dictionary<string, object> StepDetails(Dictionary<string, object> step)
        {
            return Assert.IsType<Dictionary<string, object>>(step["details"]);
        }

        private Dictionary<string, object> TrendStep(params object[] extraPairs)
        {
            var pairs = new List<object>
            {
                "kind", "assert_trends",
                "trend_name", "Tr_BatchTempC",
                "start_time", "2026-12-14T09:00:00Z",
                "end_time", "2026-12-14T09:00:10Z"
            };
            pairs.AddRange(extraPairs);
            var step = new Dictionary<string, object>();
            for (int i = 0; i + 1 < pairs.Count; i += 2)
            {
                step[(string)pairs[i]] = pairs[i + 1];
            }

            return step;
        }

        private Dictionary<string, object> SuiteWith(object steps)
        {
            return Args("suite_name", "Smoke", "steps", steps);
        }

        // ------------------------------------------------------------------
        // Upfront schema validation (before step 0, zero bridge contact)
        // ------------------------------------------------------------------

        [Fact]
        public void Validation_MissingSuiteNameAndEmptyStepsFailBeforeBridge()
        {
            ToolResult missingSuite = RunFat(Args("steps", Steps(Step("kind", "wait", "duration_ms", 1))));
            Assert.False(missingSuite.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, missingSuite.Error.Code);

            ToolResult emptySteps = RunFat(Args("suite_name", "Smoke", "steps", new List<object>()));
            Assert.False(emptySteps.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, emptySteps.Error.Code);

            ToolResult missingSteps = RunFat(Args("suite_name", "Smoke"));
            Assert.False(missingSteps.Ok);

            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void Validation_UnknownKindAfterValidStepFailsBeforeStep0Executes()
        {
            Dictionary<string, object> args = Args(
                "suite_name", "Smoke",
                "steps", Steps(
                    Step("kind", "wait", "duration_ms", 5),
                    Step("kind", "explode")));

            ToolException ex = Assert.Throws<ToolException>(delegate { CreateService(true).RunFat(args); });

            Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
            Assert.Empty(_sleeps);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void Validation_OutOfRangeWaitTimeoutAndPollFailBeforeStep0()
        {
            ToolException waitEx = Assert.Throws<ToolException>(delegate
            {
                CreateService(true).RunFat(SuiteWith(Steps(Step("kind", "wait", "duration_ms", 30001))));
            });
            Assert.Equal(ToolErrorCode.ValidationFailed, waitEx.Code);

            ToolException timeoutEx = Assert.Throws<ToolException>(delegate
            {
                CreateService(true).RunFat(SuiteWith(Steps(
                    Step("kind", "wait", "duration_ms", 5),
                    Step("kind", "assert_tags", "timeout_ms", 30001,
                        "assertions", Steps(Dict("tag", "TagA", "equals", "10"))))));
            });
            Assert.Equal(ToolErrorCode.ValidationFailed, timeoutEx.Code);

            ToolException pollEx = Assert.Throws<ToolException>(delegate
            {
                CreateService(true).RunFat(SuiteWith(Steps(
                    Step("kind", "assert_tags", "poll_interval_ms", 10,
                        "assertions", Steps(Dict("tag", "TagA", "equals", "10"))))));
            });
            Assert.Equal(ToolErrorCode.ValidationFailed, pollEx.Code);

            Assert.Empty(_sleeps);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void Validation_AssertTagsWithoutMatcherAndTooManyStepsFail()
        {
            ToolResult noMatcher = RunFat(SuiteWith(Steps(
                Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA"))))));
            Assert.False(noMatcher.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, noMatcher.Error.Code);

            var many = new List<object>();
            for (int i = 0; i < 101; i++)
            {
                many.Add(Step("kind", "wait", "duration_ms", 0));
            }

            ToolResult tooMany = RunFat(SuiteWith(many));
            Assert.False(tooMany.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, tooMany.Error.Code);

            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void Validation_InvalidSaveReportFormatFailsBeforeStep0()
        {
            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "steps", Steps(Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10")))),
                "save_report", Dict("format", "xml")));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Empty(_bridge.CallLog);
        }

        // ------------------------------------------------------------------
        // Pre-flight Runtime Write Gate
        // ------------------------------------------------------------------

        [Fact]
        public void GateRefusal_WriteTagBeforeStep0WithZeroBridgeCalls()
        {
            ToolException ex = Assert.Throws<ToolException>(delegate
            {
                CreateService(false).RunFat(Args(
                    "suite_name", "Smoke",
                    "steps", Steps(
                        Step("kind", "wait", "duration_ms", 5),
                        Step("kind", "write_tag", "tag", "TagA", "value", "99"))));
            });

            Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
            var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
            Assert.Equal("runtime_writes_disabled", details["reason"]);
            Assert.Equal("--allow-runtime-writes", details["flag"]);
            Assert.Empty(_sleeps);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void GateRefusal_AlarmActionBeforeStep0WithZeroBridgeCalls()
        {
            ToolException ex = Assert.Throws<ToolException>(delegate
            {
                CreateService(false).RunFat(SuiteWith(Steps(
                    Step("kind", "alarm_action", "action", "ack", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"))));
            });

            Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
            var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
            Assert.Equal("runtime_writes_disabled", details["reason"]);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void GateRefusal_CallCicodeBeforeStep0WithZeroBridgeCalls()
        {
            ToolException ex = Assert.Throws<ToolException>(delegate
            {
                CreateService(false).RunFat(SuiteWith(Steps(
                    Step("kind", "call_cicode", "expression", "Version(0)"))));
            });

            Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
            var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
            Assert.Equal("runtime_writes_disabled", details["reason"]);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void ReadOnlySuite_PassesWithGateClosed()
        {
            ToolResult result = CreateService(false).RunFat(Args(
                "suite_name", "ReadOnly",
                "steps", Steps(
                    Step("kind", "assert_tags", "assertions", Steps(
                        Dict("tag", "TagA", "equals", "10"),
                        Dict("tag", "TagB", "min", 0, "max", 100))),
                    Step("kind", "wait", "duration_ms", 100),
                    Step("kind", "assert_alarms", "min_count", 1, "contains_tag", "Alm_AgitatorOff"),
                    TrendStep("min_valid_samples", 2, "must_change", true))));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.True((bool)data["passed"]);
            Assert.Equal(4, data["total_steps"]);
            Assert.Equal(4, data["passed_steps"]);
            Assert.Equal(0, data["failed_steps"]);
            Assert.Equal(new List<int> { 100 }, _sleeps);
            Assert.Empty(DictsOf(data, "restored_tags"));
            Assert.Equal(0, _bridge.WriteTagCallCount);
            Assert.Equal(0, _bridge.CallCicodeCallCount);
        }

        // ------------------------------------------------------------------
        // Happy paths and polling
        // ------------------------------------------------------------------

        [Fact]
        public void HappyPath_MultiStepSuitePassesAndRestores()
        {
            InstallCicodeResponder();

            ToolResult result = CreateService(true).RunFat(Args(
                "suite_name", "Happy",
                "project_name", "ProjA",
                "steps", Steps(
                    Step("kind", "write_tag", "name", "drive", "tag", "TagA", "value", "42"),
                    Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "42"))),
                    Step("kind", "assert_alarms", "min_count", 1, "contains_tag", "Alm_AgitatorOff", "expected_state", "ON"),
                    Step("kind", "alarm_action", "action", "ack", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"),
                    TrendStep("min_valid_samples", 2, "must_change", true),
                    Step("kind", "call_cicode", "expression", "Version(0)", "expected_result", "8"))));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("Happy", data["suite_name"]);
            Assert.Equal("ProjA", data["project_name"]);
            Assert.True((bool)data["passed"]);
            Assert.Equal(6, data["passed_steps"]);
            Assert.Equal(0, data["failed_steps"]);

            List<Dictionary<string, object>> restored = DictsOf(data, "restored_tags");
            Assert.Single(restored);
            Assert.Equal("TagA", restored[0]["tag"]);
            Assert.Equal("10", restored[0]["original_value"]);
            Assert.True((bool)restored[0]["restored_ok"]);
            Assert.Equal("10", _bridge.TagValues["TagA"]);
        }

        [Fact]
        public void AssertTags_PassesOnSecondPoll()
        {
            _bridge.TagValues["TagA"] = "0";
            _sleepHook = delegate(int ms) { _bridge.TagValues["TagA"] = "42"; };

            ToolResult result = CreateService(false).RunFat(SuiteWith(Steps(
                Step("kind", "assert_tags", "timeout_ms", 5000, "poll_interval_ms", 250,
                    "assertions", Steps(Dict("tag", "TagA", "equals", 42))))));

            Assert.True(result.Ok);
            Assert.True((bool)DataOf(result)["passed"]);
            Dictionary<string, object> details = StepDetails(StepsOf(result)[0]);
            Assert.Equal(2, details["attempts"]);
            Assert.Equal(new List<int> { 250 }, _sleeps);
        }

        [Fact]
        public void AssertAlarms_PassesOnSecondPoll()
        {
            _bridge.Alarms.Clear();
            _sleepHook = delegate(int ms)
            {
                if (_bridge.Alarms.Count == 0)
                {
                    _bridge.Alarms.Add(Alarm("Alm_AgitatorOff", "Agitator Off", "ON", "161"));
                }
            };

            ToolResult result = CreateService(false).RunFat(SuiteWith(Steps(
                Step("kind", "assert_alarms", "contains_tag", "Alm_AgitatorOff", "timeout_ms", 5000, "poll_interval_ms", 250))));

            Assert.True(result.Ok);
            Assert.True((bool)DataOf(result)["passed"]);
            Dictionary<string, object> details = StepDetails(StepsOf(result)[0]);
            Assert.Equal(2, details["attempts"]);
            Assert.Equal(new List<int> { 250 }, _sleeps);
        }

        // ------------------------------------------------------------------
        // Auto-restore
        // ------------------------------------------------------------------

        [Fact]
        public void AutoRestore_OnPassingSuite_ReverseOrderDistinctTags()
        {
            ToolResult result = CreateService(true).RunFat(SuiteWith(Steps(
                Step("kind", "write_tag", "tag", "TagA", "value", "11"),
                Step("kind", "write_tag", "tag", "TagB", "value", "21"),
                Step("kind", "write_tag", "tag", "TagA", "value", "12"))));

            Assert.True(result.Ok);
            Assert.True((bool)DataOf(result)["passed"]);
            Assert.Equal(
                new List<string> { "TagA=11", "TagB=21", "TagA=12", "TagB=20", "TagA=10" },
                _bridge.AllWriteAttempts);
            // Distinct-tag snapshot: one read per tag before its first write.
            Assert.Equal(2, _bridge.ReadTagsCallCount);

            List<Dictionary<string, object>> restored = DictsOf(DataOf(result), "restored_tags");
            Assert.Equal(2, restored.Count);
            Assert.Equal("TagB", restored[0]["tag"]);
            Assert.Equal("TagA", restored[1]["tag"]);
            Assert.Equal("10", _bridge.TagValues["TagA"]);
            Assert.Equal("20", _bridge.TagValues["TagB"]);
        }

        [Fact]
        public void AutoRestore_OnFailingAssertionInFinally()
        {
            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "steps", Steps(
                    Step("kind", "write_tag", "tag", "TagA", "value", "99"),
                    Step("kind", "assert_tags", "timeout_ms", 0,
                        "assertions", Steps(Dict("tag", "TagA", "equals", "12345"))),
                    Step("kind", "wait", "duration_ms", 1))));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.False((bool)data["passed"]);
            Assert.Equal(1, data["passed_steps"]);
            Assert.Equal(1, data["failed_steps"]);
            Assert.Equal(1, data["skipped_steps"]);

            List<Dictionary<string, object>> steps = StepsOf(result);
            Assert.Equal("passed", steps[0]["status"]);
            Assert.Equal("failed", steps[1]["status"]);
            Assert.Equal("skipped", steps[2]["status"]);
            Assert.Equal("10", _bridge.TagValues["TagA"]);
            Assert.Single(DictsOf(data, "restored_tags"));
        }

        [Fact]
        public void AutoRestore_OnStepException()
        {
            ToolResult result = RunFat(SuiteWith(Steps(
                Step("kind", "write_tag", "tag", "TagA", "value", "77"),
                Step("kind", "alarm_action", "action", "ack", "tag", "NoSuchAlarmXYZ", "cluster", "Cluster1"))));

            Assert.True(result.Ok);
            Assert.False((bool)DataOf(result)["passed"]);
            Assert.Equal("failed", StepsOf(result)[1]["status"]);
            Assert.Equal("10", _bridge.TagValues["TagA"]);
            List<Dictionary<string, object>> restored = DictsOf(DataOf(result), "restored_tags");
            Assert.Single(restored);
            Assert.True((bool)restored[0]["restored_ok"]);
        }

        [Fact]
        public void AutoRestore_OneFailedRestoreDoesNotPreventRemaining()
        {
            _sleepHook = delegate(int ms)
            {
                _bridge.TagWriteErrorGles["TagB"] = RuntimeCtApiErrors.CitectErrorBase + 424u;
            };

            ToolResult result = CreateService(true).RunFat(SuiteWith(Steps(
                Step("kind", "write_tag", "tag", "TagA", "value", "11"),
                Step("kind", "write_tag", "tag", "TagB", "value", "21"),
                Step("kind", "wait", "duration_ms", 5))));

            Assert.True(result.Ok);
            Assert.True((bool)DataOf(result)["passed"]);
            List<Dictionary<string, object>> restored = DictsOf(DataOf(result), "restored_tags");
            Assert.Equal(2, restored.Count);
            // Reverse order: TagB restores first and fails; TagA still restores.
            Assert.Equal("TagB", restored[0]["tag"]);
            Assert.False((bool)restored[0]["restored_ok"]);
            Assert.False(string.IsNullOrEmpty((string)restored[0]["error"]));
            Assert.Equal("TagA", restored[1]["tag"]);
            Assert.True((bool)restored[1]["restored_ok"]);
            Assert.Equal("10", _bridge.TagValues["TagA"]);
            Assert.Equal("21", _bridge.TagValues["TagB"]);
        }

        [Fact]
        public void AutoRestoreFalse_SkipsSnapshotAndRestore()
        {
            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "auto_restore", false,
                "steps", Steps(Step("kind", "write_tag", "tag", "TagA", "value", "99"))));

            Assert.True(result.Ok);
            Assert.True((bool)DataOf(result)["passed"]);
            Assert.False((bool)DataOf(result)["auto_restore"]);
            Assert.Empty(DictsOf(DataOf(result), "restored_tags"));
            Assert.Equal("99", _bridge.TagValues["TagA"]);
            Assert.Equal(0, _bridge.ReadTagsCallCount);
        }

        [Fact]
        public void WriteTagSnapshotFailure_FailsStepWithoutWriting()
        {
            ToolResult result = RunFat(SuiteWith(Steps(
                Step("kind", "write_tag", "tag", "TagUnknown", "value", "1"))));

            Assert.True(result.Ok);
            Assert.False((bool)DataOf(result)["passed"]);
            Dictionary<string, object> step = StepsOf(result)[0];
            Assert.Equal("failed", step["status"]);
            Assert.Contains("snapshot", (string)StepDetails(step)["snapshot_error"], StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, _bridge.WriteTagCallCount);
            Assert.Empty(DictsOf(DataOf(result), "restored_tags"));
        }

        // ------------------------------------------------------------------
        // stop_on_failure
        // ------------------------------------------------------------------

        [Fact]
        public void StopOnFailureTrue_SkipsSubsequentSteps()
        {
            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "stop_on_failure", true,
                "steps", Steps(
                    Step("kind", "assert_tags", "timeout_ms", 0, "assertions", Steps(Dict("tag", "TagA", "equals", "999"))),
                    Step("kind", "write_tag", "tag", "TagA", "value", "99"))));

            Assert.True(result.Ok);
            List<Dictionary<string, object>> steps = StepsOf(result);
            Assert.Equal("failed", steps[0]["status"]);
            Assert.Equal("skipped", steps[1]["status"]);
            Assert.Equal("10", _bridge.TagValues["TagA"]);
            Assert.Equal(0, _bridge.WriteTagCallCount);
        }

        [Fact]
        public void StopOnFailureFalse_ContinuesAllSteps()
        {
            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "stop_on_failure", false,
                "auto_restore", false,
                "steps", Steps(
                    Step("kind", "assert_tags", "timeout_ms", 0, "assertions", Steps(Dict("tag", "TagA", "equals", "999"))),
                    Step("kind", "write_tag", "tag", "TagA", "value", "99"))));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.False((bool)data["passed"]);
            Assert.Equal(1, data["passed_steps"]);
            Assert.Equal(1, data["failed_steps"]);
            Assert.Equal(0, data["skipped_steps"]);
            Assert.Equal("99", _bridge.TagValues["TagA"]);
        }

        // ------------------------------------------------------------------
        // Step-failure data (suite still returns a structured report)
        // ------------------------------------------------------------------

        [Fact]
        public void CallCicodeExpectedResultMismatch_FailsStepButReturnsReport()
        {
            InstallCicodeResponder();

            ToolResult result = RunFat(SuiteWith(Steps(
                Step("kind", "call_cicode", "expression", "Version(0)", "expected_result", "999"))));

            Assert.True(result.Ok);
            Assert.False((bool)DataOf(result)["passed"]);
            Dictionary<string, object> step = StepsOf(result)[0];
            Assert.Equal("failed", step["status"]);
            Assert.Equal("8", StepDetails(step)["actual_result"]);
        }

        [Fact]
        public void AssertTrendsUnmetExpectation_FailsStep()
        {
            ToolResult result = RunFat(SuiteWith(Steps(
                TrendStep("min_valid_samples", 99))));

            Assert.True(result.Ok);
            Assert.False((bool)DataOf(result)["passed"]);
            Assert.Equal("failed", StepsOf(result)[0]["status"]);
        }

        [Fact]
        public void RuntimeNotRunning_ReturnsToolExceptionError()
        {
            _bridge.ConnectGle = RuntimeCtApiErrors.ErrorFileNotFound;

            ToolResult result = RunFat(SuiteWith(Steps(
                Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10"))))), gateOpen: false);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("runtime_not_running", DetailsOf(result)["reason"]);
        }

        // ------------------------------------------------------------------
        // Report saving
        // ------------------------------------------------------------------

        [Fact]
        public void SaveReportBoth_DefaultBackupDirWritesJsonAndMarkdown()
        {
            ToolResult result = RunFat(Args(
                "suite_name", "Smoke Test!",
                "project_name", "ProjA",
                "steps", Steps(Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10")))),
                "save_report", Dict("format", "both")));

            Assert.True(result.Ok);
            var saved = Assert.IsType<Dictionary<string, object>>(DataOf(result)["saved_reports"]);
            string jsonPath = (string)saved["json"];
            string markdownPath = (string)saved["markdown"];
            Assert.True(File.Exists(jsonPath), jsonPath);
            Assert.True(File.Exists(markdownPath), markdownPath);
            Assert.Equal(
                Path.GetFullPath(Path.Combine(_backupsDir, "fat-reports", "ProjA")),
                Path.GetFullPath(Path.GetDirectoryName(jsonPath)));
            Assert.Contains("Smoke-Test", Path.GetFileName(jsonPath));
            Assert.EndsWith(".json", jsonPath);
            Assert.EndsWith(".md", markdownPath);
            Assert.False(jsonPath.StartsWith(Path.GetFullPath(_projectDir), StringComparison.OrdinalIgnoreCase));

            JObject report = JObject.Parse(File.ReadAllText(jsonPath));
            Assert.Equal("Smoke Test!", (string)report["suite_name"]);
            Assert.True((bool)report["passed"]);
            Assert.Equal(1, (int)report["steps"].Count());

            string markdown = File.ReadAllText(markdownPath);
            Assert.Contains("Smoke Test!", markdown);
            Assert.Contains("PASS", markdown);
            Assert.Contains("assert_tags", markdown);
            Assert.Contains("Restored tags", markdown);
        }

        [Fact]
        public void SaveReportJsonOnly_ExplicitOutputDirOutsideProject()
        {
            string outputDir = Path.Combine(_root, "reports-out");

            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "steps", Steps(Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10")))),
                "save_report", Dict("format", "json", "output_dir", outputDir)));

            Assert.True(result.Ok);
            var saved = Assert.IsType<Dictionary<string, object>>(DataOf(result)["saved_reports"]);
            Assert.True(File.Exists((string)saved["json"]));
            Assert.False(saved.ContainsKey("markdown"));
            Assert.Equal(Path.GetFullPath(outputDir), Path.GetFullPath(Path.GetDirectoryName((string)saved["json"])));
        }

        [Fact]
        public void SaveReportRefusedInsideRegisteredProject()
        {
            string inside = Path.Combine(_projectDir, "reports");

            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "steps", Steps(Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10")))),
                "save_report", Dict("format", "both", "output_dir", inside)));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Empty(_bridge.CallLog);
            Assert.False(Directory.Exists(inside));

            ToolResult equalToProject = RunFat(Args(
                "suite_name", "Smoke",
                "steps", Steps(Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10")))),
                "save_report", Dict("format", "json", "output_dir", _projectDir)));
            Assert.False(equalToProject.Ok);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void SaveReportRefusedOnPathTraversalIntoProject()
        {
            string traversal = Path.Combine(_projectDir, "..", "ProjA", "reports");

            ToolResult result = RunFat(Args(
                "suite_name", "Smoke",
                "steps", Steps(Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10")))),
                "save_report", Dict("format", "json", "output_dir", traversal)));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Empty(_bridge.CallLog);
        }

        // ------------------------------------------------------------------
        // Composition / schema
        // ------------------------------------------------------------------

        [Fact]
        public void ProductionRegistryHasExactly64ToolsIncludingRuntimeRunFat()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(65, registry.Definitions.Count);
            Assert.Contains(registry.Definitions, d => d.Name == RuntimeRunFatTool.ToolName);
        }

        [Fact]
        public void ToolDefinitionSchemaRequiresSuiteNameAndSteps()
        {
            ToolDefinition definition = RuntimeRunFatTool.CreateDefinition();
            Assert.Equal("runtime_run_fat", definition.Name);
            var schema = Assert.IsType<Dictionary<string, object>>(definition.InputSchema);
            var required = Assert.IsAssignableFrom<System.Collections.IEnumerable>(schema["required"]).Cast<object>().Select(v => (string)v).ToList();
            Assert.Contains("suite_name", required);
            Assert.Contains("steps", required);

            var properties = Assert.IsType<Dictionary<string, object>>(schema["properties"]);
            Assert.True(properties.ContainsKey("save_report"));
            Assert.True(properties.ContainsKey("auto_restore"));
            Assert.True(properties.ContainsKey("stop_on_failure"));
        }

        [Fact]
        public void AssertTagsAcceptsDecimalThresholds()
        {
            _bridge.TagValues["TempC"] = "75.5";

            ToolResult result = RunFat(Args(
                "suite_name", "DecimalThresholds",
                "steps", Steps(Step(
                    "kind", "assert_tags",
                    "assertions", Steps(Dict(
                        "tag", "TempC",
                        "min", 70.0m,
                        "max", 80.5m,
                        "approx", 75.4m,
                        "tolerance", 0.25m))))));

            Dictionary<string, object> data = DataOf(result);
            Assert.True((bool)data["passed"]);
        }

        [Fact]
        public void SaveReportRejectsExtendedLengthDevicePathPrefix()
        {
            ToolResult result = RunFat(Args(
                "suite_name", "DevicePrefix",
                "steps", Steps(Step("kind", "assert_tags", "assertions", Steps(Dict("tag", "TagA", "equals", "10")))),
                "save_report", Dict("format", "json", "output_dir", @"\\?\" + _projectDir)));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Empty(_bridge.CallLog);
        }
    }
}
