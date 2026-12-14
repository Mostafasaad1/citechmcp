using System;
using System.Collections.Generic;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Tests.Fakes
{
    /// <summary>
    /// Deterministic in-memory <see cref="ICtApiRuntimeBridge"/> for
    /// offline tests (tickets #29/#30/#31): configured status snapshot, tag
    /// values/failures (unknown tags default to the spike-frozen
    /// Citect status 424, for writes too), whole-call connect/load
    /// failures mapped the way the production adapter maps them, a
    /// configurable screenshot capture/failure, and scriptable gated
    /// writes/<c>ctCicode</c> outcomes (success updates the in-memory
    /// tag store; per-tag/per-call gle injection rides the result
    /// DTOs). Every method records its call and the calling managed
    /// thread id first, so tests can prove e.g. that gate refusals and
    /// validation failures never reach the bridge. No real
    /// <c>ctapi.dll</c> is loaded and no live **Runtime** is touched.
    /// (MTA-worker threading itself is proven at the adapter/native
    /// seam in <c>CtApiRuntimeAdapterTests</c>; this fake sits above
    /// that seam, mirroring <c>FakeGraphicsBuilderBridge</c>. The
    /// Runtime Write Gate itself lives in the Core service, so this
    /// fake assumes its caller is already gated — gate-off proofs
    /// assert this fake was never called at all.)
    /// </summary>
    public sealed class FakeCtApiRuntimeBridge : ICtApiRuntimeBridge
    {
        public FakeCtApiRuntimeBridge()
        {
            TagValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            TagErrorGles = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            TagWriteErrorGles = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            CallLog = new List<string>();
            CallThreadIds = new List<int>();
            Alarms = new List<RuntimeAlarmRow>();
            AllCicodeExpressions = new List<string>();
            AllAlarmFilters = new List<string>();
            AllWriteAttempts = new List<string>();
            TrendSamplesToReturn = new List<RuntimeTrendSampleRaw>();
        }

        /// <summary>Snapshot returned by GetStatus; null yields a not-running snapshot (or load-error data when <see cref="LoadFailure"/> is set).</summary>
        public RuntimeStatusSnapshot StatusToReturn { get; set; }

        /// <summary>Successful verbatim tag values by name (case-insensitive).</summary>
        public Dictionary<string, string> TagValues { get; }

        /// <summary>Per-tag failure gle by name; wins over <see cref="TagValues"/>.</summary>
        public Dictionary<string, uint> TagErrorGles { get; }

        /// <summary>Per-tag <c>ctTagWrite</c> failure gle by name; wins over the known-tag store (unknown tags default to 424).</summary>
        public Dictionary<string, uint> TagWriteErrorGles { get; }

        /// <summary>Scripted <c>ctCicode</c> result returned verbatim when set (after load/connect checks); null uses the <see cref="CicodeReturnValue"/>/<see cref="CicodeResult"/>/<see cref="CicodeErrorGle"/> fields.</summary>
        public RuntimeCicodeCallResult CicodeToReturn { get; set; }

        /// <summary>Raw <c>DWORD</c> return for the default <c>CallCicode</c> outcome (default 1 = TRUE).</summary>
        public uint CicodeReturnValue { get; set; } = 1;

        /// <summary>Result-buffer string for the default <c>CallCicode</c> outcome (default null ⇒ "").</summary>
        public string CicodeResult { get; set; }

        /// <summary>When set, the default <c>CallCicode</c> outcome fails with this gle and a 0 return value (use <see cref="CicodeToReturn"/> to script any other return/result combination).</summary>
        public uint? CicodeErrorGle { get; set; }

        /// <summary>
        /// When set, every CtAPI operation fails whole-call as a connect
        /// failure with this gle: 2/233 map to
        /// validation_failed/runtime_not_running, anything else to
        /// internal_error (production-adapter mapping).
        /// </summary>
        public uint? ConnectGle { get; set; }

        /// <summary>When set, CtAPI operations throw this (load failure); GetStatus reports its message as load-error data.</summary>
        public ToolException LoadFailure { get; set; }

        /// <summary>Capture returned by CaptureRuntimeScreenshot; null mimics "no Client window" (the fake throws runtime_not_running).</summary>
        public PreviewCapture ScreenshotToReturn { get; set; }

        /// <summary>When set, CaptureRuntimeScreenshot throws this after logging the attempt.</summary>
        public Exception ScreenshotFailure { get; set; }

        /// <summary>Scripted StartRuntime outcome returned verbatim when set; null builds a Started echo of the request (no PIDs).</summary>
        public RuntimeStartResult StartResultToReturn { get; set; }

        /// <summary>Scripted StopRuntime outcome returned verbatim when set; null builds a Stopped echo (no PIDs).</summary>
        public RuntimeStopResult StopResultToReturn { get; set; }

        /// <summary>Request passed to the most recent StartRuntime call.</summary>
        public RuntimeStartRequest LastStartRequest { get; private set; }

        /// <summary>project_name argument of the most recent StopRuntime call.</summary>
        public string LastStopProjectName { get; private set; }

        /// <summary>Ordered bridge operation attempts ("GetStatus", "ReadTags", "CaptureRuntimeScreenshot"), including failed ones.</summary>
        public List<string> CallLog { get; }

        /// <summary>Managed thread id observed at each bridge entry, parallel to <see cref="CallLog"/>.</summary>
        public List<int> CallThreadIds { get; }

        /// <summary>Tag names passed to the most recent ReadTags call.</summary>
        public IReadOnlyList<string> LastReadTagNames { get; private set; }

        /// <summary>project_name argument of the most recent CaptureRuntimeScreenshot call.</summary>
        public string LastScreenshotProjectName { get; private set; }

        /// <summary>Issue #73: in-memory live alarm store returned by ListLiveAlarms (server-filter grammar applied).</summary>
        public List<RuntimeAlarmRow> Alarms { get; }

        /// <summary>Issue #73: when set, ListLiveAlarms throws this after recording (e.g. adapter 413 mapping).</summary>
        public Exception ListAlarmsFailure { get; set; }

        /// <summary>Issue #73: server filter passed to the most recent ListLiveAlarms call (null = all rows).</summary>
        public string LastAlarmFilter { get; private set; }

        /// <summary>Issue #73: every server filter passed to ListLiveAlarms, in order.</summary>
        public List<string> AllAlarmFilters { get; }

        /// <summary>Issue #74: every attempted tag write as "tag=value" in order (including restores).</summary>
        public List<string> AllWriteAttempts { get; }

        /// <summary>Issue #73: raw trend samples returned by QueryTrendSamples verbatim.</summary>
        public List<RuntimeTrendSampleRaw> TrendSamplesToReturn { get; set; }

        /// <summary>Issue #73: when set, QueryTrendSamples throws this after recording (347/274 adapter mappings).</summary>
        public Exception QueryTrendsFailure { get; set; }

        /// <summary>Issue #73: TRNQUERY table name passed to the most recent QueryTrendSamples call.</summary>
        public string LastTrendQueryTableName { get; private set; }

        /// <summary>Issue #73: when set, CallCicode delegates to this responder (after load/connect checks).</summary>
        public Func<string, RuntimeCicodeCallResult> CicodeResponder { get; set; }

        /// <summary>Issue #73: every expression passed to CallCicode, in order.</summary>
        public List<string> AllCicodeExpressions { get; }

        /// <summary>Tag name passed to the most recent WriteTag call.</summary>
        public string LastWriteTagName { get; private set; }

        /// <summary>Value passed to the most recent WriteTag call (verbatim).</summary>
        public string LastWriteValue { get; private set; }

        /// <summary>Expression passed to the most recent CallCicode call (verbatim).</summary>
        public string LastCicodeExpression { get; private set; }

        public int ReadTagsCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ReadTags").Count; }
        }

        public int ScreenshotCallCount
        {
            get { return CallLog.FindAll(entry => entry == "CaptureRuntimeScreenshot").Count; }
        }

        public int WriteTagCallCount
        {
            get { return CallLog.FindAll(entry => entry == "WriteTag").Count; }
        }

        public int CallCicodeCallCount
        {
            get { return CallLog.FindAll(entry => entry == "CallCicode").Count; }
        }

        public int StartRuntimeCallCount
        {
            get { return CallLog.FindAll(entry => entry == "StartRuntime").Count; }
        }

        public int StopRuntimeCallCount
        {
            get { return CallLog.FindAll(entry => entry == "StopRuntime").Count; }
        }

        public int ListAlarmsCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ListLiveAlarms").Count; }
        }

        public int QueryTrendSamplesCallCount
        {
            get { return CallLog.FindAll(entry => entry == "QueryTrendSamples").Count; }
        }

        public RuntimeStatusSnapshot GetStatus()
        {
            Record("GetStatus");
            if (StatusToReturn != null)
            {
                return StatusToReturn;
            }

            return new RuntimeStatusSnapshot
            {
                Running = false,
                Connected = false,
                ProjectName = null,
                Servers = new List<RuntimeServerProcess>(),
                LoadError = LoadFailure != null ? LoadFailure.Message : null
            };
        }

        public IReadOnlyList<RuntimeTagReadResult> ReadTags(IReadOnlyList<string> tagNames)
        {
            Record("ReadTags");
            LastReadTagNames = tagNames != null ? new List<string>(tagNames) : null;

            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            if (ConnectGle.HasValue)
            {
                throw ConnectFailure(ConnectGle.Value);
            }

            var results = new List<RuntimeTagReadResult>();
            if (tagNames != null)
            {
                foreach (string name in tagNames)
                {
                    uint errorGle;
                    string value;
                    if (TagErrorGles.TryGetValue(name, out errorGle))
                    {
                        results.Add(RuntimeTagReadResult.Failed(
                            name, errorGle, "ctTagRead failed for tag '" + name + "' (gle=" + errorGle + ")."));
                    }
                    else if (TagValues.TryGetValue(name, out value))
                    {
                        results.Add(RuntimeTagReadResult.Ok(name, value));
                    }
                    else
                    {
                        // Spike-frozen unknown-tag behaviour (ADR 0016 Lane D).
                        uint gle = RuntimeCtApiErrors.CitectErrorBase + RuntimeCtApiErrors.UnknownTagCitectStatus;
                        results.Add(RuntimeTagReadResult.Failed(
                            name, gle, "ctTagRead failed for tag '" + name + "' (gle=" + gle + ", citect_status=424)."));
                    }
                }
            }

            return results;
        }

        public RuntimeTagWriteResult WriteTag(string tagName, string value)
        {
            Record("WriteTag");
            LastWriteTagName = tagName;
            LastWriteValue = value;
            AllWriteAttempts.Add(tagName + "=" + value);

            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            if (ConnectGle.HasValue)
            {
                throw ConnectFailure(ConnectGle.Value);
            }

            uint errorGle;
            if (tagName != null && TagWriteErrorGles.TryGetValue(tagName, out errorGle))
            {
                return RuntimeTagWriteResult.Failed(
                    tagName, errorGle, "ctTagWrite failed for tag '" + tagName + "' (gle=" + errorGle + ").");
            }

            if (tagName != null && TagValues.ContainsKey(tagName))
            {
                // Successful write updates the in-memory store so a
                // subsequent read observes the new value.
                TagValues[tagName] = value;
                return RuntimeTagWriteResult.Ok(tagName);
            }

            // Spike-frozen unknown-tag behaviour (ADR 0016 Lane D reads;
            // designed-for writes, live confirmation in hardening #32).
            uint gle = RuntimeCtApiErrors.CitectErrorBase + RuntimeCtApiErrors.UnknownTagCitectStatus;
            return RuntimeTagWriteResult.Failed(
                tagName, gle, "ctTagWrite failed for tag '" + tagName + "' (gle=" + gle + ", citect_status=424).");
        }

        public RuntimeCicodeCallResult CallCicode(string expression)
        {
            Record("CallCicode");
            LastCicodeExpression = expression;
            AllCicodeExpressions.Add(expression);

            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            if (ConnectGle.HasValue)
            {
                throw ConnectFailure(ConnectGle.Value);
            }

            if (CicodeResponder != null)
            {
                return CicodeResponder(expression);
            }

            if (CicodeToReturn != null)
            {
                return CicodeToReturn;
            }

            if (CicodeErrorGle.HasValue)
            {
                uint gle = CicodeErrorGle.Value;
                return RuntimeCicodeCallResult.Failed(
                    expression, 0, CicodeResult ?? string.Empty, gle,
                    "ctCicode failed for expression '" + expression + "' (gle=" + gle + ").");
            }

            return RuntimeCicodeCallResult.Ok(expression, CicodeReturnValue, CicodeResult ?? string.Empty);
        }

        public RuntimeStartResult StartRuntime(RuntimeStartRequest request)
        {
            Record("StartRuntime");
            LastStartRequest = request;

            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            if (StartResultToReturn != null)
            {
                return StartResultToReturn;
            }

            return new RuntimeStartResult
            {
                Outcome = RuntimeStartOutcome.Started,
                ProjectName = request != null ? request.ProjectName : null,
                ProjectDirectory = request != null ? request.ProjectDirectory : null,
                IniSwitched = false,
                Backups = new List<string>(),
                Pids = new List<int>(),
                ObservedProcesses = new List<RuntimeServerProcess>(),
                Blockers = new List<string>()
            };
        }

        public RuntimeStopResult StopRuntime(string projectName)
        {
            Record("StopRuntime");
            LastStopProjectName = projectName;

            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            if (StopResultToReturn != null)
            {
                return StopResultToReturn;
            }

            return new RuntimeStopResult
            {
                Outcome = RuntimeStopOutcome.Stopped,
                ProjectName = projectName,
                OwnedProjectName = projectName,
                Pids = new List<int>(),
                ObservedProcesses = new List<RuntimeServerProcess>()
            };
        }

        /// <summary>Production-adapter connect mapping, shared by every fake operation (frozen #29 shapes).</summary>
        private static ToolException ConnectFailure(uint gle)
        {
            if (RuntimeCtApiErrors.IsNotRunningGle(gle))
            {
                return new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Citect Runtime is not running (no CtAPI connection could be opened, gle=" + gle + ").",
                    new Dictionary<string, object>
                    {
                        { "reason", RuntimeService.ReasonRuntimeNotRunning },
                        { "gle", gle },
                        { "citect_status", null }
                    });
            }

            return new ToolException(
                ToolErrorCode.InternalError,
                "CtAPI connect to the running Runtime failed (gle=" + gle + ").",
                new Dictionary<string, object>
                {
                    { "reason", "ctapi_connect_failed" },
                    { "gle", gle },
                    { "citect_status", null }
                });
        }

        public IReadOnlyList<RuntimeAlarmRow> ListLiveAlarms(string serverFilter)
        {
            Record("ListLiveAlarms");
            LastAlarmFilter = serverFilter;
            AllAlarmFilters.Add(serverFilter);

            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            if (ConnectGle.HasValue)
            {
                throw ConnectFailure(ConnectGle.Value);
            }

            if (ListAlarmsFailure != null)
            {
                throw ListAlarmsFailure;
            }

            var rows = new List<RuntimeAlarmRow>();
            foreach (RuntimeAlarmRow row in Alarms)
            {
                if (MatchesAlarmFilter(row, serverFilter))
                {
                    // Fresh DTOs per enumeration, like the real adapter:
                    // later store mutations must not rewrite an earlier
                    // readback snapshot the caller already captured.
                    rows.Add(CloneAlarmRow(row));
                }
            }

            return rows;
        }

        public IReadOnlyList<RuntimeTrendSampleRaw> QueryTrendSamples(string trnQueryTableName)
        {
            Record("QueryTrendSamples");
            LastTrendQueryTableName = trnQueryTableName;

            if (LoadFailure != null)
            {
                throw LoadFailure;
            }

            if (ConnectGle.HasValue)
            {
                throw ConnectFailure(ConnectGle.Value);
            }

            if (QueryTrendsFailure != null)
            {
                throw QueryTrendsFailure;
            }

            return TrendSamplesToReturn != null
                ? new List<RuntimeTrendSampleRaw>(TrendSamplesToReturn)
                : new List<RuntimeTrendSampleRaw>();
        }

        private static RuntimeAlarmRow CloneAlarmRow(RuntimeAlarmRow row)
        {
            return new RuntimeAlarmRow
            {
                Tag = row.Tag,
                Name = row.Name,
                Desc = row.Desc,
                State = row.State,
                Category = row.Category,
                Priority = row.Priority,
                Cluster = row.Cluster,
                Area = row.Area,
                Equipment = row.Equipment,
                AlarmType = row.AlarmType,
                Value = row.Value,
                High = row.High,
                Low = row.Low,
                HighHigh = row.HighHigh,
                LowLow = row.LowLow,
                Time = row.Time,
                Date = row.Date,
                AlmComment = row.AlmComment,
                StateDesc = row.StateDesc,
                StateNumericRaw = row.StateNumericRaw,
                RecNo = row.RecNo
            };
        }

        private static bool MatchesAlarmFilter(RuntimeAlarmRow row, string serverFilter)
        {
            if (string.IsNullOrEmpty(serverFilter) || serverFilter == "*")
            {
                return true;
            }

            foreach (string part in serverFilter.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(part))
                {
                    continue;
                }

                int eq = part.IndexOf('=');
                if (eq < 0)
                {
                    continue;
                }

                string field = part.Substring(0, eq).Trim();
                string criteria = part.Substring(eq + 1);
                string actual = null;
                if (string.Equals(field, "TAG", StringComparison.OrdinalIgnoreCase)) actual = row.Tag;
                else if (string.Equals(field, "NAME", StringComparison.OrdinalIgnoreCase)) actual = row.Name;
                else if (string.Equals(field, "CLUSTER", StringComparison.OrdinalIgnoreCase)) actual = row.Cluster;
                else if (string.Equals(field, "CATEGORY", StringComparison.OrdinalIgnoreCase)) actual = row.Category;
                else if (string.Equals(field, "STATE", StringComparison.OrdinalIgnoreCase)) actual = row.State;

                if (actual == null || !WildcardMatch(criteria, actual))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool WildcardMatch(string pattern, string value)
        {
            pattern = pattern ?? string.Empty;
            value = value ?? string.Empty;
            int p = 0, v = 0, star = -1, retry = 0;
            while (v < value.Length)
            {
                if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(value[v])))
                {
                    p++;
                    v++;
                }
                else if (p < pattern.Length && pattern[p] == '*')
                {
                    star = p++;
                    retry = v;
                }
                else if (star >= 0)
                {
                    p = star + 1;
                    v = ++retry;
                }
                else
                {
                    return false;
                }
            }

            while (p < pattern.Length && pattern[p] == '*')
            {
                p++;
            }

            return p == pattern.Length;
        }

        public PreviewCapture CaptureRuntimeScreenshot(string projectName)
        {
            Record("CaptureRuntimeScreenshot");
            LastScreenshotProjectName = projectName;
            if (ScreenshotFailure != null)
            {
                throw ScreenshotFailure;
            }

            if (ScreenshotToReturn == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "No Citect Runtime Client window is available to capture.",
                    new Dictionary<string, object>
                    {
                        { "reason", RuntimeService.ReasonRuntimeNotRunning },
                        { "project_name", projectName }
                    });
            }

            return ScreenshotToReturn;
        }

        private void Record(string operation)
        {
            CallLog.Add(operation);
            CallThreadIds.Add(System.Threading.Thread.CurrentThread.ManagedThreadId);
        }
    }
}
