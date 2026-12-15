using System;
using System.Collections.Generic;
using System.Threading;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using CitechMcp.Server.Runtime;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Issue #73 (V4.0, ADR-0024 Phase-0 Spike Addendum): live Runtime
    /// alarms (<c>runtime_list_alarms</c> / <c>runtime_alarm_action</c>)
    /// and historical trends (<c>runtime_query_trends</c>). Two layers:
    /// service/tool level over <see cref="FakeCtApiRuntimeBridge"/> (server
    /// filter grammar, client state filters, STATENUMERIC decode, Write
    /// Gate, Tag-form Cicode expressions with result-string parsing,
    /// readback, ack fan-out, 8-arg TRNQUERY, ascending sort, quality +
    /// summary statistics) and adapter level over
    /// <see cref="FakeNativeCtApi"/> (ctFindFirst/Next/GetProperty/Close
    /// lifecycle on the MTA worker, 347/413/274 mapping, stale gle=87
    /// ignored on ctGetProperty success, search handles always closed).
    /// Fully offline: no ctapi.dll load, no live Runtime, no :1504.
    /// </summary>
    public sealed class RuntimeAlarmsAndTrendsTests
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly FakeCtApiRuntimeBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _gateClosed;
        private readonly ToolContext _gateOpen;

        public RuntimeAlarmsAndTrendsTests()
        {
            _bridge = new FakeCtApiRuntimeBridge();
            SeedAlarms();
            _registry = new ToolRegistry();
            _registry.Register(RuntimeListAlarmsTool.CreateDefinition());
            _registry.Register(RuntimeAlarmActionTool.CreateDefinition());
            _registry.Register(RuntimeQueryTrendsTool.CreateDefinition());
            _gateClosed = new ToolContext(new FakeCitectHostEnvironment(), new FakeGraphicsBuilderBridge(), null)
            {
                RuntimeBridge = _bridge,
                RuntimeWritesAllowed = false
            };
            _gateOpen = new ToolContext(new FakeCitectHostEnvironment(), new FakeGraphicsBuilderBridge(), null)
            {
                RuntimeBridge = _bridge,
                RuntimeWritesAllowed = true
            };
        }

        // ------------------------------------------------------------------
        // Fixtures / helpers
        // ------------------------------------------------------------------

        private static RuntimeAlarmRow Alarm(string tag, string name, string state, string stateNumeric,
            string cluster = "Cluster1", string category = "60", string alarmType = "Digital")
        {
            return new RuntimeAlarmRow
            {
                Tag = tag,
                Name = name,
                Desc = name + " description",
                State = state,
                Category = category,
                Priority = "0",
                Cluster = cluster,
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

        private void SeedAlarms()
        {
            // Spike baselines (ADR-0024 Probe 1/2): digital ON unack 161,
            // acked 209; analog HIGH HIGH unack 430; disable mask 0x200.
            _bridge.Alarms.Clear();
            _bridge.Alarms.Add(Alarm("Alm_AgitatorOff", "Agitator Off", "ON", "161"));
            _bridge.Alarms.Add(Alarm("Alm_BatchTempHigh", "Batch Temp High", "HIGH HIGH", "430", alarmType: "Analog"));
            _bridge.Alarms.Add(Alarm("Alm_TorqueHigh", "Torque High", "OFF", "0", alarmType: "Advanced"));
            _bridge.Alarms.Add(Alarm("Alm_AckedOne", "Acked One", "ON", "209", category: "61"));
            _bridge.Alarms.Add(Alarm("Alm_DisabledOne", "Disabled One", "ON", "737")); // 512+225: 0x200 set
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

        private ToolResult ListAlarms(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(RuntimeListAlarmsTool.ToolName, arguments, _gateClosed);
        }

        private ToolResult AlarmAction(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(RuntimeAlarmActionTool.ToolName, arguments, _gateOpen);
        }

        private ToolResult QueryTrends(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(RuntimeQueryTrendsTool.ToolName, arguments, _gateClosed);
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> DetailsOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static List<Dictionary<string, object>> AlarmEntries(ToolResult result)
        {
            var alarms = Assert.IsType<List<object>>(DataOf(result)["alarms"]);
            var entries = new List<Dictionary<string, object>>();
            foreach (object alarm in alarms)
            {
                entries.Add(Assert.IsType<Dictionary<string, object>>(alarm));
            }

            return entries;
        }

        private static List<string> TagsOf(List<Dictionary<string, object>> entries)
        {
            var tags = new List<string>();
            foreach (Dictionary<string, object> entry in entries)
            {
                tags.Add((string)entry["tag"]);
            }

            return tags;
        }

        private static Dictionary<string, object> CountsOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(DataOf(result)["counts"]);
        }

        private static long UnixOf(DateTime utc)
        {
            return (long)(utc - Epoch).TotalSeconds;
        }

        private static RuntimeTrendSampleRaw Sample(long sec, string value, string quality, int ms = 0)
        {
            return new RuntimeTrendSampleRaw
            {
                DateTimeSeconds = sec,
                MSeconds = ms,
                ValueRaw = value,
                QualityRaw = quality
            };
        }

        /// <summary>Responder that mutates the fake alarm store like real AlarmAckTag/Disable/Enable would.</summary>
        private void InstallStatefulAlarmResponder()
        {
            _bridge.CicodeResponder = delegate(string expression)
            {
                string tag = ExtractFirstQuoted(expression);
                RuntimeAlarmRow row = _bridge.Alarms.Find(a => a.Tag == tag);
                int numeric = 0;
                if (row != null && int.TryParse(row.StateNumericRaw, out numeric))
                {
                    if (expression.StartsWith("AlarmAckTag", StringComparison.Ordinal))
                    {
                        // Spike-exact ack transition: 161 (0xA1) -> 209 (0xD1):
                        // clear 0x20, set 0x40|0x10.
                        numeric = (numeric & ~0x20) | 0x50;
                    }
                    else if (expression.StartsWith("AlarmDisableTag", StringComparison.Ordinal))
                    {
                        numeric |= 0x200;
                    }
                    else if (expression.StartsWith("AlarmEnableTag", StringComparison.Ordinal))
                    {
                        numeric &= ~0x200;
                    }

                    row.StateNumericRaw = numeric.ToString();
                }

                return RuntimeCicodeCallResult.Ok(expression, 1, "0");
            };
        }

        private static string ExtractFirstQuoted(string expression)
        {
            int start = expression.IndexOf('"');
            if (start < 0)
            {
                return null;
            }

            int end = expression.IndexOf('"', start + 1);
            return end < 0 ? null : expression.Substring(start + 1, end - start - 1);
        }

        // ------------------------------------------------------------------
        // runtime_list_alarms — service/tool level
        // ------------------------------------------------------------------

        [Fact]
        public void ListAllDefaultReturnsCountsAndDerivedFlags()
        {
            ToolResult result = ListAlarms(Args());

            Assert.True(result.Ok);
            List<Dictionary<string, object>> alarms = AlarmEntries(result);
            Assert.Equal(5, alarms.Count);
            Dictionary<string, object> counts = CountsOf(result);
            Assert.Equal(5, counts["total"]);
            Assert.Equal(5, counts["returned"]);
            Assert.Equal(4, counts["active"]); // all but Alm_TorqueHigh (OFF)
            Assert.Equal(2, counts["unacknowledged"]); // 161 + 430 baselines
            Assert.Equal(1, counts["disabled"]); // 737 has 0x200
            Assert.False((bool)DataOf(result)["truncated"]);

            Dictionary<string, object> agitator = alarms.Find(a => (string)a["tag"] == "Alm_AgitatorOff");
            Assert.Equal("ON", agitator["state"]);
            Assert.Equal(161, agitator["state_numeric"]);
            Assert.True((bool)agitator["active"]);
            Assert.False((bool)agitator["disabled"]);
            Assert.False((bool)agitator["acknowledged"]);

            Dictionary<string, object> acked = alarms.Find(a => (string)a["tag"] == "Alm_AckedOne");
            Assert.True((bool)acked["acknowledged"]); // 209 baseline
            Assert.Equal(209, acked["state_numeric"]);

            Dictionary<string, object> disabled = alarms.Find(a => (string)a["tag"] == "Alm_DisabledOne");
            Assert.True((bool)disabled["disabled"]); // (737 & 0x200) != 0
        }

        [Fact]
        public void ListStateFiltersActiveOffOnDisabledUnacknowledged()
        {
            Assert.Equal(
                new[] { "Alm_AgitatorOff", "Alm_BatchTempHigh", "Alm_AckedOne", "Alm_DisabledOne" },
                TagsOf(AlarmEntries(ListAlarms(Args("state", "active")))));
            Assert.Equal(
                new[] { "Alm_TorqueHigh" },
                TagsOf(AlarmEntries(ListAlarms(Args("state", "off")))));
            Assert.Equal(
                new[] { "Alm_AgitatorOff", "Alm_AckedOne", "Alm_DisabledOne" },
                TagsOf(AlarmEntries(ListAlarms(Args("state", "on")))));
            Assert.Equal(
                new[] { "Alm_DisabledOne" },
                TagsOf(AlarmEntries(ListAlarms(Args("state", "disabled")))));
            Assert.Equal(
                new[] { "Alm_AgitatorOff", "Alm_BatchTempHigh" },
                TagsOf(AlarmEntries(ListAlarms(Args("state", "unacknowledged")))));
            Assert.Equal(5, AlarmEntries(ListAlarms(Args("state", "all"))).Count);
            Assert.Equal(4, CountsOf(ListAlarms(Args("state", "active")))["total"]);
        }

        [Fact]
        public void ListInvalidStateFailsValidationBeforeBridge()
        {
            ToolResult result = ListAlarms(Args("state", "banana"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.ListAlarmsCallCount);
        }

        [Fact]
        public void ListClusterCategoryTagNamePatternBuildServerFilter()
        {
            ToolResult byCategory = ListAlarms(Args("cluster", "Cluster1", "category", 61));
            Assert.True(byCategory.Ok);
            Assert.Equal("CLUSTER=Cluster1;CATEGORY=61", _bridge.LastAlarmFilter);
            Assert.Equal(new[] { "Alm_AckedOne" }, TagsOf(AlarmEntries(byCategory)));

            ToolResult byTag = ListAlarms(Args("tag", "Alm_AgitatorOff"));
            Assert.Equal("TAG=Alm_AgitatorOff", _bridge.LastAlarmFilter);
            Assert.Equal(new[] { "Alm_AgitatorOff" }, TagsOf(AlarmEntries(byTag)));

            ToolResult byName = ListAlarms(Args("name_pattern", "*Off*"));
            Assert.Equal("NAME=*Off*", _bridge.LastAlarmFilter);
            Assert.Equal(new[] { "Alm_AgitatorOff" }, TagsOf(AlarmEntries(byName)));
        }

        [Fact]
        public void ListLimitTruncatesAndClampsTo1000()
        {
            ToolResult limited = ListAlarms(Args("limit", 2));
            Assert.True(limited.Ok);
            Assert.Equal(2, AlarmEntries(limited).Count);
            Assert.Equal(5, CountsOf(limited)["total"]);
            Assert.Equal(2, CountsOf(limited)["returned"]);
            Assert.Equal(4, CountsOf(limited)["active"]); // counts over matched set, pre-limit
            Assert.True((bool)DataOf(limited)["truncated"]);
            Assert.Equal(2, DataOf(limited)["limit"]);

            ToolResult clamped = ListAlarms(Args("limit", 99999));
            Assert.True(clamped.Ok);
            Assert.Equal(1000, DataOf(clamped)["limit"]);
            Assert.Equal(5, AlarmEntries(clamped).Count);
            Assert.False((bool)DataOf(clamped)["truncated"]);

            ToolResult negative = ListAlarms(Args("limit", -1));
            Assert.False(negative.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, negative.Error.Code);
        }

        [Fact]
        public void ListFilterInjectionRejectedBeforeBridge()
        {
            Assert.False(ListAlarms(Args("cluster", "Cluster1;TAG=Alm_X")).Ok);
            Assert.False(ListAlarms(Args("tag", "Alm_X;CLUSTER=Evil")).Ok);
            Assert.False(ListAlarms(Args("tag", "Alm_X=1")).Ok);
            Assert.False(ListAlarms(Args("name_pattern", "*Off*\nTAG=x")).Ok);
            Assert.False(ListAlarms(Args("cluster", "Clu\"ster")).Ok);
            Assert.Equal(0, _bridge.ListAlarmsCallCount);
        }

        [Fact]
        public void ListNonNumericCategoryFailsValidationBeforeBridge()
        {
            ToolResult result = ListAlarms(Args("category", "sixty"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.ListAlarmsCallCount);
        }

        [Fact]
        public void ListEmpty347IsEmptyDataNotError()
        {
            _bridge.Alarms.Clear();
            ToolResult result = ListAlarms(Args());

            Assert.True(result.Ok);
            Assert.Empty(AlarmEntries(result));
            Dictionary<string, object> counts = CountsOf(result);
            Assert.Equal(0, counts["total"]);
            Assert.Equal(0, counts["returned"]);
            Assert.Equal(0, counts["active"]);
            Assert.Equal(0, counts["unacknowledged"]);
            Assert.Equal(0, counts["disabled"]);
            Assert.False((bool)DataOf(result)["truncated"]);
        }

        [Fact]
        public void ListInvalidFilter413FromBridgePropagatesWithStatus()
        {
            _bridge.ListAlarmsFailure = new ToolException(
                ToolErrorCode.ValidationFailed,
                "ctFindFirst failed (gle=268435861, citect_status=413).",
                new Dictionary<string, object> { { "citect_status", 413 }, { "gle", 268435861u } });

            ToolResult result = ListAlarms(Args("tag", "Alm_AgitatorOff"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(413, DetailsOf(result)["citect_status"]);
        }

        [Fact]
        public void ListWorksWithoutRuntimeWritesGateAndDisconnectedMapsNotRunning()
        {
            Assert.False(_gateClosed.RuntimeWritesAllowed);
            Assert.True(ListAlarms(Args()).Ok);

            _bridge.ConnectGle = RuntimeCtApiErrors.ErrorFileNotFound;
            ToolResult result = ListAlarms(Args());
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("runtime_not_running", DetailsOf(result)["reason"]);
            Assert.Equal(2u, DetailsOf(result)["gle"]);
        }

        // ------------------------------------------------------------------
        // runtime_alarm_action — service/tool level
        // ------------------------------------------------------------------

        [Fact]
        public void AlarmActionGateClosedRefusedBeforeAnyBridgeContact()
        {
            ToolResult result = _registry.Dispatch(RuntimeAlarmActionTool.ToolName, Args(
                "action", "ack", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"), _gateClosed);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_writes_disabled", details["reason"]);
            Assert.Equal("--allow-runtime-writes", details["flag"]);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void AlarmAckSuccessExactTagExpressionAndReadback()
        {
            InstallStatefulAlarmResponder();

            ToolResult result = AlarmAction(Args("action", "ack", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("ack", data["action"]);
            Assert.Equal("Alm_AgitatorOff", data["tag"]);
            Assert.Equal("Cluster1", data["cluster"]);
            Assert.True((bool)data["success"]);
            Assert.Equal("AlarmAckTag(\"Alm_AgitatorOff\", \"Cluster1\")", data["expression"]);
            Assert.Equal("0", data["cicode_result"]);
            Assert.Equal(161, data["state_numeric_before"]);
            Assert.Equal(209, data["state_numeric_after"]);
            Assert.False((bool)data["disabled"]);
            Assert.True((bool)data["acknowledged"]);
            Assert.Equal(
                new List<string> { "AlarmAckTag(\"Alm_AgitatorOff\", \"Cluster1\")" },
                _bridge.AllCicodeExpressions);
        }

        [Fact]
        public void AlarmAckDefaultClusterIsEmptyString()
        {
            InstallStatefulAlarmResponder();

            ToolResult result = AlarmAction(Args("action", "ack", "tag", "Alm_AgitatorOff"));

            Assert.True(result.Ok);
            Assert.Equal("AlarmAckTag(\"Alm_AgitatorOff\", \"\")", DataOf(result)["expression"]);
        }

        [Fact]
        public void AlarmDisableTwoArgAndFourArgForms()
        {
            InstallStatefulAlarmResponder();

            ToolResult twoArg = AlarmAction(Args("action", "disable", "tag", "Alm_BatchTempHigh", "cluster", "Cluster1"));
            Assert.True(twoArg.Ok);
            Assert.Equal("AlarmDisableTag(\"Alm_BatchTempHigh\", \"Cluster1\")", DataOf(twoArg)["expression"]);
            Assert.True((bool)DataOf(twoArg)["disabled"]);
            Assert.True(((int)DataOf(twoArg)["state_numeric_after"] & 0x200) != 0);

            ToolResult withComment = AlarmAction(Args(
                "action", "disable", "tag", "Alm_BatchTempHigh", "cluster", "Cluster1", "comment", "v40-test"));
            Assert.True(withComment.Ok);
            Assert.Equal(
                "AlarmDisableTag(\"Alm_BatchTempHigh\", \"Cluster1\", 0, \"v40-test\")",
                DataOf(withComment)["expression"]);

            ToolResult withEnd = AlarmAction(Args(
                "action", "disable", "tag", "Alm_BatchTempHigh", "cluster", "Cluster1", "end_time_epoch", 1797234199));
            Assert.True(withEnd.Ok);
            Assert.Equal(
                "AlarmDisableTag(\"Alm_BatchTempHigh\", \"Cluster1\", 1797234199, \"\")",
                DataOf(withEnd)["expression"]);
        }

        [Fact]
        public void AlarmEnableSuccessClearsDisabledBit()
        {
            InstallStatefulAlarmResponder();
            _bridge.Alarms.Find(a => a.Tag == "Alm_AgitatorOff").StateNumericRaw = "673"; // 161 + 0x200

            ToolResult result = AlarmAction(Args("action", "enable", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"));

            Assert.True(result.Ok);
            Assert.Equal("AlarmEnableTag(\"Alm_AgitatorOff\", \"Cluster1\")", DataOf(result)["expression"]);
            Assert.Equal(673, DataOf(result)["state_numeric_before"]);
            Assert.Equal(161, DataOf(result)["state_numeric_after"]);
            Assert.False((bool)DataOf(result)["disabled"]);
        }

        [Fact]
        public void AlarmActionNonZeroResultStringIsCitectErrorEvenWhenRetNonZero()
        {
            _bridge.CicodeResponder = delegate(string expression)
            {
                return RuntimeCicodeCallResult.Ok(expression, 1, "403");
            };

            ToolResult result = AlarmAction(Args("action", "ack", "tag", "Alm_AgitatorOff", "cluster", "NoSuchCluster"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("403", details["cicode_result"]);
            Assert.Equal(403, details["citect_status"]);
            Assert.Equal("Alm_AgitatorOff", details["tag"]);
        }

        [Fact]
        public void AlarmActionResult274IsCitectError()
        {
            _bridge.CicodeResponder = delegate(string expression)
            {
                return RuntimeCicodeCallResult.Ok(expression, 1, "274");
            };

            ToolResult result = AlarmAction(Args("action", "ack", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"));

            Assert.False(result.Ok);
            Assert.Equal(274, DetailsOf(result)["citect_status"]);
        }

        [Fact]
        public void AlarmActionUnknownTagCaughtByLookupBeforeCicode()
        {
            InstallStatefulAlarmResponder();

            // Citect AlarmAckTag silently returns "0" for unknown tags (spike):
            // the TAG= readback lookup must catch it as not_found first.
            ToolResult result = AlarmAction(Args("action", "ack", "tag", "NoSuchAlarmXYZ", "cluster", "Cluster1"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("NoSuchAlarmXYZ", DetailsOf(result)["tag"]);
            Assert.Empty(_bridge.AllCicodeExpressions);
            Assert.Equal(1, _bridge.ListAlarmsCallCount);
        }

        [Fact]
        public void AlarmActionByAlarmNameResolvesViaAlarmTable()
        {
            InstallStatefulAlarmResponder();

            ToolResult result = AlarmAction(Args("action", "ack", "alarm_name", "Agitator Off", "cluster", "Cluster1"));

            Assert.True(result.Ok);
            Assert.Equal("Alm_AgitatorOff", DataOf(result)["tag"]);
            Assert.Equal("AlarmAckTag(\"Alm_AgitatorOff\", \"Cluster1\")", DataOf(result)["expression"]);
            Assert.Equal("NAME=Agitator Off", _bridge.AllAlarmFilters[0]);
        }

        [Fact]
        public void AlarmActionUnknownAlarmNameIsNotFoundWithoutCicode()
        {
            InstallStatefulAlarmResponder();

            ToolResult result = AlarmAction(Args("action", "ack", "alarm_name", "No Such Alarm", "cluster", "Cluster1"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Empty(_bridge.AllCicodeExpressions);
        }

        [Fact]
        public void AlarmAckCategoryFanOutPerTag()
        {
            InstallStatefulAlarmResponder();

            ToolResult result = AlarmAction(Args("action", "ack_category", "category", 60));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("ack_category", data["action"]);
            Assert.Equal(60, data["category"]);
            // Active + not disabled in category 60: AgitatorOff, BatchTempHigh.
            // TorqueHigh is OFF, DisabledOne carries 0x200.
            Assert.Equal(2, data["total"]);
            Assert.Equal(2, data["succeeded_count"]);
            Assert.Equal(0, data["failed_count"]);
            Assert.True((bool)data["success"]);
            Assert.Equal(
                new List<string>
                {
                    "AlarmAckTag(\"Alm_AgitatorOff\", \"Cluster1\")",
                    "AlarmAckTag(\"Alm_BatchTempHigh\", \"Cluster1\")"
                },
                _bridge.AllCicodeExpressions);
            Assert.Equal("CATEGORY=60", _bridge.LastAlarmFilter);
        }

        [Fact]
        public void AlarmAckAllRequiresExplicitConfirmation()
        {
            InstallStatefulAlarmResponder();

            ToolResult refused = AlarmAction(Args("action", "ack_all"));
            Assert.False(refused.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, refused.Error.Code);
            Assert.Empty(_bridge.AllCicodeExpressions);

            ToolResult ok = AlarmAction(Args("action", "ack_all", "all", true));
            Assert.True(ok.Ok);
            Dictionary<string, object> data = DataOf(ok);
            Assert.Equal(3, data["total"]); // AgitatorOff, BatchTempHigh, AckedOne
            Assert.Equal(3, data["succeeded_count"]);
            Assert.Equal(0, data["failed_count"]);
        }

        [Fact]
        public void AlarmActionValidationFailuresMakeZeroBridgeCalls()
        {
            Assert.False(AlarmAction(Args("action", "explode", "tag", "Alm_AgitatorOff")).Ok);
            Assert.False(AlarmAction(Args("action", "ack")).Ok); // no tag/alarm_name
            Assert.False(AlarmAction(Args("action", "ack_category")).Ok); // no category
            Assert.False(AlarmAction(Args("action", "ack", "tag", "Alm_\"X")).Ok); // quote injection
            Assert.False(AlarmAction(Args("action", "disable", "tag", "Alm_AgitatorOff", "comment", "bad\"comment")).Ok);
            Assert.False(AlarmAction(Args("action", "disable", "tag", "Alm_AgitatorOff", "end_time_epoch", -5)).Ok);
            Assert.False(AlarmAction(Args()).Ok); // no action

            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void AlarmActionAckCategoryFanOutCollectsPerTagFailuresAsData()
        {
            _bridge.CicodeResponder = delegate(string expression)
            {
                if (expression.Contains("Alm_BatchTempHigh"))
                {
                    return RuntimeCicodeCallResult.Ok(expression, 1, "403");
                }

                return RuntimeCicodeCallResult.Ok(expression, 1, "0");
            };

            ToolResult result = AlarmAction(Args("action", "ack_category", "category", 60));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(2, data["total"]);
            Assert.Equal(1, data["succeeded_count"]);
            Assert.Equal(1, data["failed_count"]);
            Assert.False((bool)data["success"]);
            var results = Assert.IsType<List<object>>(data["results"]);
            Assert.Equal(2, results.Count);
        }

        // ------------------------------------------------------------------
        // runtime_query_trends — service/tool level
        // ------------------------------------------------------------------

        private static DateTime TrendStart()
        {
            return new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
        }

        private void SeedTrendSamplesNewestFirst()
        {
            long baseSec = UnixOf(TrendStart());
            _bridge.TrendSamplesToReturn = new List<RuntimeTrendSampleRaw>
            {
                Sample(baseSec + 56, "30", "17"),   // type1 vq1 good
                Sample(baseSec + 54, "20", "17"),
                Sample(baseSec + 52, "10", "17"),
                Sample(baseSec + 50, "999", "0"),   // type0 None -> invalid, excluded from stats
                Sample(baseSec + 48, "5", "1"),     // type1 vq0 bad-quality but numeric/valid per task def
                Sample(baseSec - 10, "777", "17")   // before window -> clipped out client-side
            };
        }

        private static List<Dictionary<string, object>> SamplesOf(ToolResult result)
        {
            var samples = Assert.IsType<List<object>>(DataOf(result)["samples"]);
            var entries = new List<Dictionary<string, object>>();
            foreach (object sample in samples)
            {
                entries.Add(Assert.IsType<Dictionary<string, object>>(sample));
            }

            return entries;
        }

        private static Dictionary<string, object> StatisticsOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(DataOf(result)["statistics"]);
        }

        [Fact]
        public void TrendExact8ArgTrnQuerySortedAscendingStatsAndQuality()
        {
            SeedTrendSamplesNewestFirst();
            DateTime start = TrendStart();
            DateTime end = start.AddSeconds(60);

            ToolResult result = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC",
                "start_time", "2026-12-14T09:00:00Z",
                "end_time", "2026-12-14T09:01:00Z",
                "sample_period_seconds", 2));

            Assert.True(result.Ok);
            // numSamples = Min(200+2, Ceil(60/2)+2 = 32) = 32; 8-arg verbatim spike form.
            string expectedTable = "TRNQUERY," + UnixOf(end) + ",0,2,32,Tr_BatchTempC,0,1";
            Assert.Equal(expectedTable, _bridge.LastTrendQueryTableName);

            List<Dictionary<string, object>> samples = SamplesOf(result);
            Assert.Equal(5, samples.Count); // pre-window row clipped
            Assert.Equal("2026-12-14T09:00:48.000Z", samples[0]["timestamp"]);
            Assert.Equal(5.0, samples[0]["value"]);
            Assert.True((bool)samples[0]["valid"]);
            Assert.Equal(0, samples[0]["value_quality"]);
            Assert.Equal("2026-12-14T09:00:50.000Z", samples[1]["timestamp"]);
            Assert.False((bool)samples[1]["valid"]); // QUALITY type 0 (None)
            Assert.Equal(0, samples[1]["value_type"]);
            Assert.Equal("2026-12-14T09:00:56.000Z", samples[4]["timestamp"]);
            Assert.Equal(30.0, samples[4]["value"]);

            Dictionary<string, object> stats = StatisticsOf(result);
            Assert.Equal(5, stats["count"]);
            Assert.Equal(4, stats["valid_count"]);
            Assert.Equal(5.0, stats["min"]);
            Assert.Equal(30.0, stats["max"]);
            Assert.Equal(16.25, stats["avg"]);
            Assert.Equal(5.0, stats["first_value"]);
            Assert.Equal(30.0, stats["last_value"]);
            Assert.True((bool)stats["changed"]);
        }

        [Fact]
        public void TrendClusterPrefixesTagRefInTrnQuery()
        {
            SeedTrendSamplesNewestFirst();

            ToolResult result = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC",
                "cluster", "Cluster1",
                "start_time", "2026-12-14T09:00:00Z",
                "end_time", "2026-12-14T09:01:00Z"));

            Assert.True(result.Ok);
            Assert.EndsWith(",Cluster1.Tr_BatchTempC,0,1", _bridge.LastTrendQueryTableName);
            Assert.Equal("Cluster1.Tr_BatchTempC", DataOf(result)["tag_ref"]);
        }

        [Fact]
        public void TrendRelativeDurationDefaults()
        {
            _bridge.TrendSamplesToReturn = new List<RuntimeTrendSampleRaw>();

            ToolResult result = QueryTrends(Args("trend_name", "Tr_TorqueNm", "duration_seconds", 60));

            Assert.True(result.Ok);
            string[] parts = _bridge.LastTrendQueryTableName.Split(',');
            Assert.Equal(8, parts.Length);
            Assert.Equal("TRNQUERY", parts[0]);
            Assert.Equal("2", parts[3]); // default sample_period_seconds
            Assert.Equal("32", parts[4]); // Ceil(60/2)+2
            Assert.Equal("Tr_TorqueNm", parts[5]);
            Assert.Equal("0", parts[6]);
            Assert.Equal("1", parts[7]);
            Assert.Equal(0, StatisticsOf(result)["valid_count"]);
            Assert.Null(StatisticsOf(result)["min"]);
            Assert.False((bool)StatisticsOf(result)["changed"]);
        }

        [Fact]
        public void TrendNumSamplesCappedByMaxSamplesAndMaxClamped2000()
        {
            _bridge.TrendSamplesToReturn = new List<RuntimeTrendSampleRaw>();

            ToolResult capped = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC", "duration_seconds", 3600,
                "sample_period_seconds", 1, "max_samples", 10));
            Assert.True(capped.Ok);
            Assert.Equal("12", _bridge.LastTrendQueryTableName.Split(',')[4]); // Min(10+2, 3602)

            ToolResult clamped = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC", "duration_seconds", 5000,
                "sample_period_seconds", 1, "max_samples", 99999));
            Assert.True(clamped.Ok);
            Assert.Equal(2000, DataOf(clamped)["max_samples"]);
            Assert.Equal("2002", _bridge.LastTrendQueryTableName.Split(',')[4]); // Min(2000+2, 5002)
        }

        [Fact]
        public void TrendKeepsLatestMaxSamplesAfterSortAndClip()
        {
            long baseSec = UnixOf(TrendStart());
            var rows = new List<RuntimeTrendSampleRaw>();
            for (int i = 59; i >= 0; i--)
            {
                rows.Add(Sample(baseSec + i, i.ToString(), "17"));
            }

            _bridge.TrendSamplesToReturn = rows;

            ToolResult result = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC",
                "start_time", "2026-12-14T09:00:00Z",
                "end_time", "2026-12-14T09:01:00Z",
                "sample_period_seconds", 1, "max_samples", 10));

            Assert.True(result.Ok);
            List<Dictionary<string, object>> samples = SamplesOf(result);
            Assert.Equal(10, samples.Count);
            Assert.Equal(50.0, samples[0]["value"]); // latest 10 kept (50..59)
            Assert.Equal(59.0, samples[9]["value"]);
        }

        [Fact]
        public void TrendUnchangedWhenAllValidValuesEqual()
        {
            long baseSec = UnixOf(TrendStart());
            _bridge.TrendSamplesToReturn = new List<RuntimeTrendSampleRaw>
            {
                Sample(baseSec + 4, "42", "17"),
                Sample(baseSec + 2, "42", "17"),
                Sample(baseSec + 0, "42", "17")
            };

            ToolResult result = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC",
                "start_time", "2026-12-14T09:00:00Z",
                "end_time", "2026-12-14T09:01:00Z"));

            Assert.True(result.Ok);
            Dictionary<string, object> stats = StatisticsOf(result);
            Assert.Equal(3, stats["valid_count"]);
            Assert.Equal(42.0, stats["min"]);
            Assert.Equal(42.0, stats["max"]);
            Assert.False((bool)stats["changed"]);
        }

        [Fact]
        public void TrendValidationFailuresMakeZeroBridgeCalls()
        {
            Assert.False(QueryTrends(Args()).Ok); // missing trend_name
            Assert.False(QueryTrends(Args("trend_name", "Tr_BatchTempC", "duration_seconds", 0)).Ok);
            Assert.False(QueryTrends(Args("trend_name", "Tr_BatchTempC", "duration_seconds", 86401)).Ok);
            Assert.False(QueryTrends(Args("trend_name", "Tr_BatchTempC", "sample_period_seconds", 0)).Ok);
            Assert.False(QueryTrends(Args("trend_name", "Tr_BatchTempC", "sample_period_seconds", 3601)).Ok);
            Assert.False(QueryTrends(Args(
                "trend_name", "Tr_BatchTempC",
                "start_time", "2026-12-14T09:01:00Z", "end_time", "2026-12-14T09:00:00Z")).Ok);
            Assert.False(QueryTrends(Args("trend_name", "Tr,Bad")).Ok); // comma would corrupt TRNQUERY
            Assert.False(QueryTrends(Args("trend_name", "Tr_BatchTempC", "start_time", "not-a-time")).Ok);

            Assert.Equal(0, _bridge.QueryTrendSamplesCallCount);
        }

        [Fact]
        public void Trend347MapsNotFoundAnd274MapsValidationFromBridge()
        {
            _bridge.QueryTrendsFailure = new ToolException(
                ToolErrorCode.NotFound,
                "Trend search returned no rows (citect_status=347).",
                new Dictionary<string, object> { { "citect_status", 347 } });
            ToolResult notFound = QueryTrends(Args("trend_name", "Tr_Nope"));
            Assert.False(notFound.Ok);
            Assert.Equal(ToolErrorCode.NotFound, notFound.Error.Code);
            Assert.Equal(347, DetailsOf(notFound)["citect_status"]);

            _bridge.QueryTrendsFailure = new ToolException(
                ToolErrorCode.ValidationFailed,
                "Invalid trend search (citect_status=274).",
                new Dictionary<string, object> { { "citect_status", 274 } });
            ToolResult invalid = QueryTrends(Args("trend_name", "Tr_BatchTempC"));
            Assert.False(invalid.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, invalid.Error.Code);
            Assert.Equal(274, DetailsOf(invalid)["citect_status"]);
        }

        [Fact]
        public void TrendDisconnectedRuntimeNotRunning()
        {
            _bridge.ConnectGle = RuntimeCtApiErrors.ErrorPipeNotConnected;

            ToolResult result = QueryTrends(Args("trend_name", "Tr_BatchTempC"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("runtime_not_running", DetailsOf(result)["reason"]);
            Assert.Equal(233u, DetailsOf(result)["gle"]);
        }

        [Fact]
        public void TrendIsoOffsetNormalizedToUtcZ()
        {
            _bridge.TrendSamplesToReturn = new List<RuntimeTrendSampleRaw>();

            ToolResult result = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC",
                "start_time", "2026-12-14T10:00:00+01:00",
                "end_time", "2026-12-14T10:01:00+01:00"));

            Assert.True(result.Ok);
            Assert.Equal("2026-12-14T09:00:00.000Z", DataOf(result)["start_time"]);
            Assert.Equal("2026-12-14T09:01:00.000Z", DataOf(result)["end_time"]);
        }

        // ------------------------------------------------------------------
        // Adapter level — real CtApiRuntimeAdapter over FakeNativeCtApi
        // ------------------------------------------------------------------

        private static CtApiRuntimeAdapter CreateAdapter(FakeNativeCtApi native, bool allowRuntimeWrites = false)
        {
            return new CtApiRuntimeAdapter(
                null,
                null,
                native,
                null,
                delegate { return new List<RuntimeServerProcess>(); },
                null,
                allowRuntimeWrites);
        }

        private static Dictionary<string, string> NativeAlarmRow(string tag, string stateNumeric)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "TAG", tag },
                { "NAME", "Agitator Off" },
                { "DESC", "desc" },
                { "STATE", "ON" },
                { "CATEGORY", "60" },
                { "PRIORITY", "0" },
                { "CLUSTER", "Cluster1" },
                { "AREA", "" },
                { "EQUIPMENT", "BatchPlant.Mixer1" },
                { "ALARMTYPE", "Digital" },
                { "VALUE", "" },
                { "HIGH", "" },
                { "LOW", "" },
                { "HIGHHIGH", "" },
                { "LOWLOW", "" },
                { "TIME", "09:28:16 AM" },
                { "DATE", "12/14/2026" },
                { "ALMCOMMENT", "" },
                { "STATE_DESC", "ON" },
                { "STATENUMERIC", stateNumeric },
                { "RECNO", "22" }
            };
        }

        [Fact]
        public void AdapterListAlarmsEnumeratesSpikeFieldsIgnoresStaleGle87AndClosesSearch()
        {
            var native = new FakeNativeCtApi();
            native.GetPropertySuccessGle = 87; // stale thread error on success (spike)
            native.FindRows = new List<Dictionary<string, string>>
            {
                NativeAlarmRow("Alm_AgitatorOff", "161"),
                NativeAlarmRow("Alm_BatchTempHigh", "430")
            };
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                IReadOnlyList<RuntimeAlarmRow> rows = adapter.ListLiveAlarms(null);

                Assert.Equal(2, rows.Count);
                Assert.Equal("Alm_AgitatorOff", rows[0].Tag);
                Assert.Equal("161", rows[0].StateNumericRaw);
                Assert.Equal("Cluster1", rows[0].Cluster);
                Assert.Equal("60", rows[0].Category);
                Assert.Equal("Digital", rows[0].AlarmType);
                Assert.Equal("22", rows[0].RecNo);
            }

            Assert.Equal(1, native.FindFirstCount);
            Assert.Equal("Alarm", native.FindTables[0]);
            Assert.Null(native.FindFilters[0]);
            Assert.Equal(0u, native.FindFlags[0]);
            Assert.Equal(1, native.FindCloseCount);
            Assert.Contains("TAG", native.GetPropertyNames);
            Assert.Contains("STATENUMERIC", native.GetPropertyNames);
            Assert.Equal(1, native.OpenCount);
            Assert.Equal(1, native.CloseCount);
            int worker = native.ThreadIds[0];
            Assert.NotEqual(callerThreadId, worker);
            foreach (int id in native.ThreadIds)
            {
                Assert.Equal(worker, id);
            }

            foreach (ApartmentState apartment in native.Apartments)
            {
                Assert.Equal(ApartmentState.MTA, apartment);
            }
        }

        [Fact]
        public void AdapterListAlarmsPassesServerFilterVerbatim()
        {
            var native = new FakeNativeCtApi();
            native.FindRows = new List<Dictionary<string, string>> { NativeAlarmRow("Alm_AgitatorOff", "161") };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                adapter.ListLiveAlarms("CLUSTER=Cluster1;CATEGORY=60");
            }

            Assert.Equal("CLUSTER=Cluster1;CATEGORY=60", native.FindFilters[0]);
        }

        [Fact]
        public void AdapterListAlarmsEmpty347ReturnsEmptyNotError()
        {
            var native = new FakeNativeCtApi
            {
                FindFirstGle = RuntimeCtApiErrors.CitectErrorBase + 347u
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                IReadOnlyList<RuntimeAlarmRow> rows = adapter.ListLiveAlarms("TAG=NoSuchAlarm*");
                Assert.Empty(rows);
            }

            Assert.Equal(0, native.FindCloseCount); // no search handle was opened
            Assert.Equal(1, native.CloseCount);
        }

        [Fact]
        public void AdapterListAlarmsInvalidFilter413MapsValidationFailed()
        {
            var native = new FakeNativeCtApi
            {
                FindFirstGle = RuntimeCtApiErrors.CitectErrorBase + 413u
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.ListLiveAlarms("BOGUSFIELD=x"); });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal(413, details["citect_status"]);
                Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 413u, details["gle"]);
            }

            Assert.Equal(1, native.CloseCount); // per-call connection still closed
        }

        [Fact]
        public void AdapterListAlarmsSkipsMissingProperties348AndStillClosesSearch()
        {
            var native = new FakeNativeCtApi();
            Dictionary<string, string> row = NativeAlarmRow("Alm_AgitatorOff", "161");
            row.Remove("DESC"); // ctGetProperty -> FALSE/348 for this property only
            native.FindRows = new List<Dictionary<string, string>> { row };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                IReadOnlyList<RuntimeAlarmRow> rows = adapter.ListLiveAlarms(null);
                Assert.Single(rows);
                Assert.Null(rows[0].Desc);
                Assert.Equal("Alm_AgitatorOff", rows[0].Tag);
            }

            Assert.Equal(1, native.FindCloseCount); // always closed in finally
        }

        [Fact]
        public void AdapterListAlarmsDisconnectedMapsRuntimeNotRunning()
        {
            var native = new FakeNativeCtApi { OpenGle = RuntimeCtApiErrors.ErrorFileNotFound };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.ListLiveAlarms(null); });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("runtime_not_running", details["reason"]);
                Assert.Equal(2u, details["gle"]);
            }

            Assert.Equal(0, native.FindFirstCount);
        }

        [Fact]
        public void AdapterTrendQueryPasses8ArgTableVerbatimAndReadsSpikeFields()
        {
            var native = new FakeNativeCtApi();
            native.FindRows = new List<Dictionary<string, string>>
            {
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "DATETIME", "1797235584" }, { "MSECONDS", "35" }, { "VALUE", "95.00" }, { "QUALITY", "17" }
                },
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "DATETIME", "1797235582" }, { "MSECONDS", "10" }, { "VALUE", "94.50" }, { "QUALITY", "513" }
                }
            };
            const string table = "TRNQUERY,1797234199,782,2,10,Tr_BatchTempC,0,1";

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                IReadOnlyList<RuntimeTrendSampleRaw> rows = adapter.QueryTrendSamples(table);

                Assert.Equal(2, rows.Count);
                Assert.Equal(1797235584L, rows[0].DateTimeSeconds);
                Assert.Equal(35, rows[0].MSeconds);
                Assert.Equal("95.00", rows[0].ValueRaw);
                Assert.Equal("17", rows[0].QualityRaw);
                Assert.Equal("513", rows[1].QualityRaw);
            }

            Assert.Equal(table, native.FindTables[0]);
            Assert.Null(native.FindFilters[0]); // spike: filter NULL for TRNQUERY
            Assert.Equal(0u, native.FindFlags[0]);
            Assert.Equal(1, native.FindCloseCount);
        }

        [Fact]
        public void AdapterTrend347MapsNotFoundAnd274MapsValidation()
        {
            var native347 = new FakeNativeCtApi { FindFirstGle = RuntimeCtApiErrors.CitectErrorBase + 347u };
            using (CtApiRuntimeAdapter adapter = CreateAdapter(native347))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.QueryTrendSamples("TRNQUERY,1,0,2,10,Tr_Nope,0,1"); });
                Assert.Equal(ToolErrorCode.NotFound, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal(347, details["citect_status"]);
            }

            Assert.Equal(1, native347.CloseCount);

            var native274 = new FakeNativeCtApi { FindFirstGle = RuntimeCtApiErrors.CitectErrorBase + 274u };
            using (CtApiRuntimeAdapter adapter = CreateAdapter(native274))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.QueryTrendSamples("TRNQUERY,1,0,2,10,Tr_BatchTempC,0,1,0,0"); });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal(274, details["citect_status"]);
            }

            Assert.Equal(1, native274.CloseCount);
        }

        [Fact]
        public void AdapterAlarmActionGateClosedZeroNativeCallsThroughService()
        {
            var native = new FakeNativeCtApi();
            native.CicodeResult = "0";

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: false))
            {
                var registry = new ToolRegistry();
                registry.Register(RuntimeAlarmActionTool.CreateDefinition());
                var context = new ToolContext(null, null, null)
                {
                    RuntimeBridge = adapter,
                    RuntimeWritesAllowed = false
                };

                ToolResult result = registry.Dispatch(RuntimeAlarmActionTool.ToolName, Args(
                    "action", "ack", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"), context);

                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Assert.Equal("runtime_writes_disabled", DetailsOf(result)["reason"]);
            }

            Assert.Empty(native.CallSequence);
            Assert.Equal(0, native.OpenCount);
            Assert.Equal(0, native.CicodeCount);
        }

        [Fact]
        public void AdapterAlarmAckThroughServiceExactExpressionMtaAndReadbackLookups()
        {
            var native = new FakeNativeCtApi();
            native.CicodeResult = "0"; // spike success result string
            native.FindRows = new List<Dictionary<string, string>> { NativeAlarmRow("Alm_AgitatorOff", "161") };
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                var registry = new ToolRegistry();
                registry.Register(RuntimeAlarmActionTool.CreateDefinition());
                var context = new ToolContext(null, null, null)
                {
                    RuntimeBridge = adapter,
                    RuntimeWritesAllowed = true
                };

                ToolResult result = registry.Dispatch(RuntimeAlarmActionTool.ToolName, Args(
                    "action", "ack", "tag", "Alm_AgitatorOff", "cluster", "Cluster1"), context);

                Assert.True(result.Ok);
                Assert.Equal(
                    new List<string> { "AlarmAckTag(\"Alm_AgitatorOff\", \"Cluster1\")" },
                    native.CicodeExpressions);
                // Before + after TAG= readbacks both enumerated the Alarm table.
                Assert.Equal(2, native.FindFirstCount);
                Assert.Equal("TAG=Alm_AgitatorOff", native.FindFilters[0]);
                Assert.Equal("TAG=Alm_AgitatorOff", native.FindFilters[1]);
                Assert.Equal(161, DataOf(result)["state_numeric_before"]);
            }

            int worker = native.ThreadIds[0];
            Assert.NotEqual(callerThreadId, worker);
            foreach (int id in native.ThreadIds)
            {
                Assert.Equal(worker, id);
            }
        }

        // ------------------------------------------------------------------
        // Schema / composition — exactly 64 tools (Issue #74 adds runtime_run_fat)
        // ------------------------------------------------------------------

        [Fact]
        public void ProductionRegistryHasExactly64ToolsIncludingNewRuntimeTools()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();

            Assert.Equal(65, registry.Definitions.Count);
            ToolDefinition list;
            ToolDefinition action;
            ToolDefinition trends;
            Assert.True(registry.TryGet(RuntimeListAlarmsTool.ToolName, out list));
            Assert.True(registry.TryGet(RuntimeAlarmActionTool.ToolName, out action));
            Assert.True(registry.TryGet(RuntimeQueryTrendsTool.ToolName, out trends));
            var listProps = Assert.IsType<Dictionary<string, object>>(
                Assert.IsType<Dictionary<string, object>>(list.InputSchema)["properties"]);
            Assert.Contains("state", listProps);
            Assert.Contains("limit", listProps);
            Assert.Contains("cluster", listProps);
            Assert.Contains("category", listProps);

            var actionRequired = Assert.IsType<List<object>>(
                Assert.IsType<Dictionary<string, object>>(action.InputSchema)["required"]);
            Assert.Contains("action", actionRequired);

            var trendsRequired = Assert.IsType<List<object>>(
                Assert.IsType<Dictionary<string, object>>(trends.InputSchema)["required"]);
            Assert.Contains("trend_name", trendsRequired);
        }

        [Fact]
        public void ListAlarmsDecodesLive417To177AckTransitionCorrectly()
        {
            // Live #75 evidence: Alm_PumpFault ON unack=417 (0x1A1) -> acked=177 (0xB1).
            _bridge.Alarms.Clear();
            _bridge.Alarms.Add(Alarm("Alm_Unack417", "Unack 417", "ON", "417"));
            _bridge.Alarms.Add(Alarm("Alm_Ack177", "Ack 177", "ON", "177"));

            ToolResult result = ListAlarms(Args());
            List<Dictionary<string, object>> rows = AlarmEntries(result);
            Dictionary<string, object> unack = rows.Find(r => (string)r["tag"] == "Alm_Unack417");
            Dictionary<string, object> acked = rows.Find(r => (string)r["tag"] == "Alm_Ack177");
            Assert.NotNull(unack);
            Assert.NotNull(acked);

            Assert.False((bool)unack["acknowledged"]);
            Assert.True((bool)acked["acknowledged"]);
            Dictionary<string, object> counts = CountsOf(result);
            Assert.Equal(1, counts["unacknowledged"]);
        }

        [Fact]
        public void AlarmActionRejectsCaretEscapeInjectionInClusterAndComment()
        {
            ToolResult clusterResult = AlarmAction(
                Args("action", "disable", "tag", "Alm_AgitatorOff", "cluster", "Cluster1^", "comment", "ok"));
            Assert.False(clusterResult.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, clusterResult.Error.Code);

            ToolResult commentResult = AlarmAction(
                Args("action", "disable", "tag", "Alm_AgitatorOff", "cluster", "Cluster1", "comment", "bad^comment"));
            Assert.False(commentResult.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, commentResult.Error.Code);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void QueryTrendsRejectsPre1970EndTime()
        {
            ToolResult result = QueryTrends(Args(
                "trend_name", "Tr_BatchTempC",
                "start_time", "1969-12-31T23:50:00Z",
                "end_time", "1969-12-31T23:59:00Z"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Empty(_bridge.CallLog);
        }
    }
}
