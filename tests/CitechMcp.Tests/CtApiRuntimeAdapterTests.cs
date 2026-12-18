using System;
using System.Collections.Generic;
using System.Threading;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.Runtime;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Recording fake over the internal native CtAPI seam
    /// (<see cref="INativeCtApi"/>): every native entry records the
    /// calling thread id + apartment, the ordered call sequence, and
    /// the open/close/read/write/Cicode counts (plus verbatim written
    /// values / Cicode expressions), so the production adapter's MTA
    /// serialisation and per-call connect/disconnect lifecycle are
    /// proven offline. No real <c>ctapi.dll</c> load, no live Runtime
    /// attach.
    /// </summary>
    internal sealed class FakeNativeCtApi : INativeCtApi
    {
        private readonly object _gate = new object();

        public FakeNativeCtApi()
        {
            Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ErrorGles = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            WriteErrorGles = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            ThreadIds = new List<int>();
            Apartments = new List<ApartmentState>();
            Reads = new List<string>();
            Writes = new List<string>();
            WriteValues = new List<string>();
            CicodeExpressions = new List<string>();
            CallSequence = new List<string>();
            FindTables = new List<string>();
            FindFilters = new List<string>();
            FindFlags = new List<uint>();
            GetPropertyNames = new List<string>();
        }

        public bool Loaded { get; set; } = true;

        public string LoadDetail { get; set; }

        public uint LoadGle { get; set; }

        public uint? OpenGle { get; set; }

        public Dictionary<string, string> Values { get; }

        public Dictionary<string, uint> ErrorGles { get; }

        /// <summary>Per-tag <c>ctTagWrite</c> failure gle by name; wins over the known-tag store (unknown tags default to 424).</summary>
        public Dictionary<string, uint> WriteErrorGles { get; }

        /// <summary>Raw <c>DWORD</c> return for <c>CtCicode</c> (default 1 = TRUE, the spike's shape).</summary>
        public uint CicodeReturnValue { get; set; } = 1;

        /// <summary>Result-buffer string returned by <c>CtCicode</c> (default "8", the spike's <c>Version(0)</c> result).</summary>
        public string CicodeResult { get; set; } = "8";

        /// <summary>When set, <c>CtCicode</c> reports this gle (tests set <see cref="CicodeReturnValue"/> to 0 alongside it).</summary>
        public uint? CicodeGle { get; set; }

        public List<int> ThreadIds { get; }

        public List<ApartmentState> Apartments { get; }

        public List<string> Reads { get; }

        public List<string> Writes { get; }

        /// <summary>Verbatim values passed to <c>CtTagWrite</c>, parallel to <see cref="Writes"/>.</summary>
        public List<string> WriteValues { get; }

        public List<string> CicodeExpressions { get; }

        /// <summary>Ordered native entry names across every method ("EnsureLoaded", "CtOpen", ...).</summary>
        public List<string> CallSequence { get; }

        public int OpenCount { get; private set; }

        public int CloseCount { get; private set; }

        public int ReadCount { get; private set; }

        public int WriteCount { get; private set; }

        public int CicodeCount { get; private set; }

        // --- Issue #73 find/get-property scripting (Alarm + TRNQUERY at the native seam) ---

        /// <summary>Rows returned by CtFindFirst/CtFindNext in order; each row is a property-name→value map.</summary>
        public List<Dictionary<string, string>> FindRows { get; set; }

        /// <summary>When set, CtFindFirst returns Zero with this gle (347 empty / 413 invalid filter / 274 invalid search).</summary>
        public uint? FindFirstGle { get; set; }

        /// <summary>gle reported by successful CtGetProperty calls (spike: stale 87 — must be ignored by callers).</summary>
        public uint GetPropertySuccessGle { get; set; } = 87;

        public List<string> FindTables { get; }

        public List<string> FindFilters { get; }

        public List<uint> FindFlags { get; }

        public List<string> GetPropertyNames { get; }

        public int FindFirstCount { get; private set; }

        public int FindCloseCount { get; private set; }

        private List<Dictionary<string, string>> _searchRows;
        private int _searchIndex;

        private void Record()
        {
            lock (_gate)
            {
                ThreadIds.Add(Thread.CurrentThread.ManagedThreadId);
                Apartments.Add(Thread.CurrentThread.GetApartmentState());
            }
        }

        public bool EnsureLoaded(out string detail, out uint gle)
        {
            Record();
            lock (_gate)
            {
                CallSequence.Add("EnsureLoaded");
            }

            if (Loaded)
            {
                detail = null;
                gle = 0;
                return true;
            }

            detail = LoadDetail ?? "fake load failure";
            gle = LoadGle;
            return false;
        }

        public Action OnCtOpen { get; set; }

        public IntPtr CtOpen(out uint gle)
        {
            Record();
            lock (_gate)
            {
                OpenCount++;
                CallSequence.Add("CtOpen");
            }

            Action onCtOpen = OnCtOpen;
            if (onCtOpen != null)
            {
                onCtOpen();
            }

            if (OpenGle.HasValue)
            {
                gle = OpenGle.Value;
                return IntPtr.Zero;
            }

            gle = 0;
            return new IntPtr(4660);
        }

        public bool CtClose(IntPtr handle, out uint gle)
        {
            Record();
            lock (_gate)
            {
                CloseCount++;
                CallSequence.Add("CtClose");
            }

            gle = 0;
            return true;
        }

        public bool CtTagRead(IntPtr handle, string tagName, out string value, out uint gle)
        {
            Record();
            lock (_gate)
            {
                ReadCount++;
                Reads.Add(tagName);
                CallSequence.Add("CtTagRead");
            }

            uint errorGle;
            if (ErrorGles.TryGetValue(tagName, out errorGle))
            {
                value = null;
                gle = errorGle;
                return false;
            }

            string configured;
            if (Values.TryGetValue(tagName, out configured))
            {
                value = configured;
                gle = 0;
                return true;
            }

            value = null;
            gle = RuntimeCtApiErrors.CitectErrorBase + RuntimeCtApiErrors.UnknownTagCitectStatus;
            return false;
        }

        public bool CtTagWrite(IntPtr handle, string tagName, string value, out uint gle)
        {
            Record();
            lock (_gate)
            {
                WriteCount++;
                Writes.Add(tagName);
                WriteValues.Add(value);
                CallSequence.Add("CtTagWrite");
            }

            uint errorGle;
            if (WriteErrorGles.TryGetValue(tagName, out errorGle))
            {
                gle = errorGle;
                return false;
            }

            if (Values.ContainsKey(tagName))
            {
                Values[tagName] = value;
                gle = 0;
                return true;
            }

            gle = RuntimeCtApiErrors.CitectErrorBase + RuntimeCtApiErrors.UnknownTagCitectStatus;
            return false;
        }

        public uint CtCicode(IntPtr handle, string expression, out string result, out uint gle)
        {
            Record();
            lock (_gate)
            {
                CicodeCount++;
                CicodeExpressions.Add(expression);
                CallSequence.Add("CtCicode");
            }

            result = CicodeResult ?? string.Empty;
            gle = CicodeGle.HasValue ? CicodeGle.Value : 0;
            return CicodeReturnValue;
        }

        public IntPtr CtFindFirst(IntPtr handle, string tableName, string filter, out IntPtr hObject, uint flags, out uint gle)
        {
            Record();
            lock (_gate)
            {
                FindFirstCount++;
                FindTables.Add(tableName);
                FindFilters.Add(filter);
                FindFlags.Add(flags);
                CallSequence.Add("CtFindFirst");
            }

            if (FindFirstGle.HasValue)
            {
                gle = FindFirstGle.Value;
                hObject = IntPtr.Zero;
                return IntPtr.Zero;
            }

            _searchRows = FindRows ?? new List<Dictionary<string, string>>();
            if (_searchRows.Count == 0)
            {
                gle = RuntimeCtApiErrors.CitectErrorBase + 347u;
                hObject = IntPtr.Zero;
                return IntPtr.Zero;
            }

            _searchIndex = 0;
            hObject = new IntPtr(5000);
            gle = 0;
            return new IntPtr(6000);
        }

        public bool CtFindNext(IntPtr hSearch, out IntPtr hObject, out uint gle)
        {
            Record();
            lock (_gate)
            {
                CallSequence.Add("CtFindNext");
            }

            _searchIndex++;
            if (_searchRows == null || _searchIndex >= _searchRows.Count)
            {
                gle = RuntimeCtApiErrors.CitectErrorBase + 347u;
                hObject = IntPtr.Zero;
                return false;
            }

            hObject = new IntPtr(5000 + _searchIndex);
            gle = 0;
            return true;
        }

        public bool CtGetProperty(IntPtr hObject, string propertyName, out string value, out uint gle)
        {
            Record();
            lock (_gate)
            {
                GetPropertyNames.Add(propertyName);
                CallSequence.Add("CtGetProperty");
            }

            int index = hObject.ToInt32() - 5000;
            string found;
            if (_searchRows != null && index >= 0 && index < _searchRows.Count
                && _searchRows[index].TryGetValue(propertyName, out found))
            {
                value = found;
                gle = GetPropertySuccessGle; // 87 on success in the spike: stale, ignore me
                return true;
            }

            value = null;
            gle = RuntimeCtApiErrors.CitectErrorBase + 348u;
            return false;
        }

        public bool CtFindClose(IntPtr hSearch, out uint gle)
        {
            Record();
            lock (_gate)
            {
                FindCloseCount++;
                CallSequence.Add("CtFindClose");
            }

            gle = 0;
            return true;
        }
    }

    /// <summary>
    /// Ticket #29 production-adapter proofs over the fake native seam
    /// (ADR 0016 seam design): all CtAPI calls run on one dedicated
    /// non-caller MTA worker thread; connections are per-call
    /// open→close (no cached handle); connect gle 2/233 map to
    /// whole-call runtime_not_running; load failure maps to
    /// internal_error with gle/detail; unknown-tag 424 rides the
    /// per-tag DTO; a Win32 tag failure short-circuits the batch;
    /// status never throws and does not connect when nothing runs.
    /// Ticket #30 adds the gated-write lane proofs: gate-closed
    /// adapters refuse before any native call, gate-open writes/Cicode
    /// calls run the same MTA per-call lifecycle in exact
    /// connect→write/call→close order, and unknown-tag 424 /
    /// Citect-status / Win32 gles ride the result DTOs. The injected
    /// process probe keeps this deterministic on a machine where a
    /// real Runtime may be up — it is never probed (and no real
    /// Runtime is ever connected to by these offline tests).
    /// </summary>
    public sealed class CtApiRuntimeAdapterTests
    {
        private static CtApiRuntimeAdapter CreateAdapter(
            FakeNativeCtApi native,
            IReadOnlyList<RuntimeServerProcess> processes = null,
            Func<string, PreviewCapture> capture = null,
            bool allowRuntimeWrites = false)
        {
            return new CtApiRuntimeAdapter(
                null,
                null,
                native,
                capture,
                delegate { return processes ?? new List<RuntimeServerProcess>(); },
                null,
                allowRuntimeWrites);
        }

        private static List<RuntimeServerProcess> OneClientProcess()
        {
            return new List<RuntimeServerProcess>
            {
                new RuntimeServerProcess { ProcessName = "Citect32", ProcessId = 20524, WindowTitle = "PumpDemo" }
            };
        }

        [Fact]
        public void ReadTagsRunsAllNativeCallsOnSingleMtaWorkerThreadWithPerCallLifecycle()
        {
            var native = new FakeNativeCtApi();
            native.Values["Bool_MotorRun"] = "1";
            native.Values["Real_LevelPct"] = "0";
            native.Values["Real_SpeedRpm"] = "1.42031000505912E+31";
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                IReadOnlyList<RuntimeTagReadResult> results =
                    adapter.ReadTags(new List<string> { "Bool_MotorRun", "Real_LevelPct", "Real_SpeedRpm" });

                Assert.Equal(3, results.Count);
                Assert.True(results[0].Success);
                Assert.Equal("1", results[0].Value);
                // Verbatim garbage passthrough at the adapter seam too.
                Assert.Equal("1.42031000505912E+31", results[2].Value);
            }

            // Per-call lifecycle: exactly one open + one close.
            Assert.Equal(1, native.OpenCount);
            Assert.Equal(1, native.CloseCount);
            Assert.Equal(3, native.ReadCount);

            // Every native call (load/open/read×3/close) on ONE
            // non-caller thread, apartment MTA.
            Assert.NotEmpty(native.ThreadIds);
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
        public void SecondReadOpensAFreshPerCallConnection()
        {
            var native = new FakeNativeCtApi();
            native.Values["Bool_MotorRun"] = "1";

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                adapter.ReadTags(new List<string> { "Bool_MotorRun" });
                adapter.ReadTags(new List<string> { "Bool_MotorRun" });
            }

            Assert.Equal(2, native.OpenCount);
            Assert.Equal(2, native.CloseCount);
        }

        [Fact]
        public void ConnectGle2ThrowsValidationRuntimeNotRunning()
        {
            var native = new FakeNativeCtApi { OpenGle = RuntimeCtApiErrors.ErrorFileNotFound };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.ReadTags(new List<string> { "Bool_MotorRun" }); });

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("runtime_not_running", details["reason"]);
                Assert.Equal(2u, details["gle"]);
            }

            Assert.Equal(1, native.OpenCount);
            Assert.Equal(0, native.CloseCount);
            Assert.Equal(0, native.ReadCount);
        }

        [Fact]
        public void ConnectGle233ThrowsValidationRuntimeNotRunning()
        {
            var native = new FakeNativeCtApi { OpenGle = RuntimeCtApiErrors.ErrorPipeNotConnected };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.ReadTags(new List<string> { "Bool_MotorRun" }); });

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("runtime_not_running", details["reason"]);
                Assert.Equal(233u, details["gle"]);
            }
        }

        [Fact]
        public void LoadFailureThrowsInternalErrorWithGleAndDetail()
        {
            var native = new FakeNativeCtApi
            {
                Loaded = false,
                LoadGle = 126,
                LoadDetail = "LoadLibrary('D:\\Bin\\ctapi.dll') failed (gle=126)"
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.ReadTags(new List<string> { "Bool_MotorRun" }); });

                Assert.Equal(ToolErrorCode.InternalError, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("ctapi_load_failed", details["reason"]);
                Assert.Equal(126u, details["gle"]);
                Assert.Contains("ctapi.dll", (string)details["detail"]);
            }

            Assert.Equal(0, native.OpenCount);
        }

        [Fact]
        public void UnknownTag424RidesPerTagDtoWithDerivedStatus()
        {
            var native = new FakeNativeCtApi();
            native.Values["Bool_MotorRun"] = "0";
            // __NoSuchTag__ unconfigured => fake 424.

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                IReadOnlyList<RuntimeTagReadResult> results =
                    adapter.ReadTags(new List<string> { "Bool_MotorRun", "__NoSuchTag__" });

                Assert.Equal(2, results.Count);
                Assert.True(results[0].Success);
                Assert.False(results[1].Success);
                Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 424u, results[1].Gle.Value);
                Assert.Equal(424, results[1].CitectStatus.Value);
            }
        }

        [Fact]
        public void Win32TagFailureShortCircuitsRemainingTagsWithoutNativeCalls()
        {
            var native = new FakeNativeCtApi();
            native.ErrorGles["Flaky"] = RuntimeCtApiErrors.ErrorPipeNotConnected;
            native.Values["Later"] = "1";

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                IReadOnlyList<RuntimeTagReadResult> results =
                    adapter.ReadTags(new List<string> { "Flaky", "Later" });

                Assert.Equal(2, results.Count);
                Assert.False(results[0].Success);
                Assert.False(results[1].Success);
                Assert.Equal(233u, results[1].Gle.Value);
            }

            // "Later" never reached the native lane after transport death.
            Assert.Equal(1, native.ReadCount);
            Assert.Equal(new List<string> { "Flaky" }, native.Reads);
            Assert.Equal(1, native.CloseCount);
        }

        [Fact]
        public void StatusNotRunningMakesNoConnectAttempt()
        {
            var native = new FakeNativeCtApi();

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, new List<RuntimeServerProcess>()))
            {
                RuntimeStatusSnapshot snapshot = adapter.GetStatus();

                Assert.False(snapshot.Running);
                Assert.False(snapshot.Connected);
                Assert.Null(snapshot.ProjectName);
                Assert.Empty(snapshot.Servers);
            }

            Assert.Equal(0, native.OpenCount);
        }

        [Fact]
        public void StatusRunningWithLoadFailureReturnsDataNeverThrows()
        {
            var native = new FakeNativeCtApi
            {
                Loaded = false,
                LoadGle = 126,
                LoadDetail = "LoadLibrary failed (gle=126)"
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, OneClientProcess()))
            {
                RuntimeStatusSnapshot snapshot = adapter.GetStatus();

                Assert.True(snapshot.Running);
                Assert.False(snapshot.Connected);
                Assert.Contains("gle=126", snapshot.LoadError);
                Assert.Equal(126u, snapshot.LastError.Value);
            }
        }

        [Fact]
        public void StatusRunningConnectedProbesAndClosesPerCall()
        {
            var native = new FakeNativeCtApi();

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, OneClientProcess()))
            {
                RuntimeStatusSnapshot snapshot = adapter.GetStatus();

                Assert.True(snapshot.Running);
                Assert.True(snapshot.Connected);
                Assert.Null(snapshot.LoadError);
                Assert.Null(snapshot.LastError);
                Assert.Single(snapshot.Servers);
            }

            Assert.Equal(1, native.OpenCount);
            Assert.Equal(1, native.CloseCount);
            Assert.Equal(0, native.ReadCount);
        }

        [Fact]
        public void StatusProcessProbeFailureStillReturnsNotRunningData()
        {
            var native = new FakeNativeCtApi();
            var adapter = new CtApiRuntimeAdapter(
                null,
                null,
                native,
                null,
                delegate { throw new InvalidOperationException("process probe exploded"); },
                null);

            using (adapter)
            {
                RuntimeStatusSnapshot snapshot = adapter.GetStatus();

                Assert.False(snapshot.Running);
                Assert.False(snapshot.Connected);
            }

            Assert.Equal(0, native.OpenCount);
        }

        [Fact]
        public void ScreenshotNullCaptureMapsToRuntimeNotRunning()
        {
            var native = new FakeNativeCtApi();

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, capture: delegate { return null; }))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.CaptureRuntimeScreenshot("PumpDemoLive"); });

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("runtime_not_running", details["reason"]);
                Assert.Equal("PumpDemoLive", details["project_name"]);
            }
        }

        [Fact]
        public void ScreenshotCaptureFlowsThroughWithProjectName()
        {
            var native = new FakeNativeCtApi();
            string seenProject = null;
            var expected = new PreviewCapture
            {
                ImageBytes = TestImages.MakePng(3, 2),
                MimeType = "image/png",
                Width = 3,
                Height = 2,
                CaptureSource = PreviewCaptureSources.RuntimeWindow
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, capture: delegate(string projectName)
            {
                seenProject = projectName;
                return expected;
            }))
            {
                PreviewCapture capture = adapter.CaptureRuntimeScreenshot("PumpDemoLive");

                Assert.Same(expected, capture);
                Assert.Equal("PumpDemoLive", seenProject);
            }
        }

        // ------------------------------------------------------------------
        // Ticket #30 gated writes over the same MTA per-call lifecycle
        // ------------------------------------------------------------------

        private static void AssertAllNativeCallsOnSingleMtaWorker(FakeNativeCtApi native, int callerThreadId)
        {
            Assert.NotEmpty(native.ThreadIds);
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
        public void WriteTagGateOpenRunsOnSingleMtaWorkerWithPerCallLifecycleAndVerbatimValue()
        {
            var native = new FakeNativeCtApi();
            native.Values["Bool_MotorRun"] = "1";
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                RuntimeTagWriteResult result = adapter.WriteTag("Bool_MotorRun", "0");

                Assert.True(result.Success);
                Assert.Equal("Bool_MotorRun", result.TagName);
                Assert.Null(result.Gle);
                Assert.Null(result.CitectStatus);
            }

            // Exact call order: load → connect → write → close, once each.
            Assert.Equal(new List<string> { "EnsureLoaded", "CtOpen", "CtTagWrite", "CtClose" }, native.CallSequence);
            Assert.Equal(1, native.OpenCount);
            Assert.Equal(1, native.WriteCount);
            Assert.Equal(1, native.CloseCount);
            Assert.Equal(new List<string> { "Bool_MotorRun" }, native.Writes);
            Assert.Equal(new List<string> { "0" }, native.WriteValues);
            Assert.Equal("0", native.Values["Bool_MotorRun"]);
            AssertAllNativeCallsOnSingleMtaWorker(native, callerThreadId);
        }

        [Fact]
        public void WriteTagGateClosedRefusesBeforeAnyNativeCall()
        {
            var native = new FakeNativeCtApi();
            native.Values["Bool_MotorRun"] = "1";

            // Default adapter construction is gate-closed (fail closed).
            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.WriteTag("Bool_MotorRun", "0"); });

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                Assert.Contains("--allow-runtime-writes", ex.Message);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("runtime_writes_disabled", details["reason"]);
                Assert.Equal("--allow-runtime-writes", details["flag"]);
            }

            Assert.Empty(native.ThreadIds);
            Assert.Empty(native.CallSequence);
            Assert.Equal(0, native.OpenCount);
            Assert.Equal(0, native.WriteCount);
            Assert.Equal(0, native.CloseCount);
            Assert.Equal("1", native.Values["Bool_MotorRun"]);
        }

        [Fact]
        public void CallCicodeGateClosedRefusesBeforeAnyNativeCall()
        {
            var native = new FakeNativeCtApi();

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.CallCicode("Version(0)"); });

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("runtime_writes_disabled", details["reason"]);
            }

            Assert.Empty(native.ThreadIds);
            Assert.Empty(native.CallSequence);
            Assert.Equal(0, native.OpenCount);
            Assert.Equal(0, native.CicodeCount);
            Assert.Equal(0, native.CloseCount);
        }

        [Fact]
        public void ServiceGateOffWithRealAdapterMakesZeroNativeCallsForBothGatedTools()
        {
            // End-to-end offline gate proof through the dispatch
            // boundary with the REAL adapter over the fake native seam:
            // neither gated tool reaches any native entry when the
            // Runtime Write Gate is closed.
            var native = new FakeNativeCtApi();
            native.Values["Bool_MotorRun"] = "1";

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native))
            {
                var registry = new ToolRegistry();
                registry.Register(RuntimeWriteTagTool.CreateDefinition());
                registry.Register(RuntimeCallCicodeTool.CreateDefinition());
                var context = new ToolContext(null, null, null)
                {
                    RuntimeBridge = adapter,
                    RuntimeWritesAllowed = false
                };

                ToolResult write = registry.Dispatch(RuntimeWriteTagTool.ToolName, new Dictionary<string, object>
                {
                    { "tag_name", "Bool_MotorRun" },
                    { "value", "0" }
                }, context);
                ToolResult cicode = registry.Dispatch(RuntimeCallCicodeTool.ToolName, new Dictionary<string, object>
                {
                    { "expression", "Version(0)" }
                }, context);

                Assert.False(write.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, write.Error.Code);
                Assert.False(cicode.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, cicode.Error.Code);
            }

            Assert.Empty(native.ThreadIds);
            Assert.Empty(native.CallSequence);
            Assert.Equal(0, native.OpenCount);
            Assert.Equal(0, native.WriteCount);
            Assert.Equal(0, native.CicodeCount);
        }

        [Fact]
        public void WriteUnknownTag424RidesDtoAndStillClosesPerCallConnection()
        {
            var native = new FakeNativeCtApi();
            // __NoSuchTag__ unconfigured => fake 424 (spike-frozen shape).

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                RuntimeTagWriteResult result = adapter.WriteTag("__NoSuchTag__", "1");

                Assert.False(result.Success);
                Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 424u, result.Gle.Value);
                Assert.Equal(424, result.CitectStatus.Value);
                Assert.Contains("__NoSuchTag__", result.ErrorMessage);
            }

            Assert.Equal(1, native.WriteCount);
            Assert.Equal(1, native.CloseCount);
        }

        [Fact]
        public void WriteConnectGle2ThrowsValidationRuntimeNotRunningMirrorReads()
        {
            var native = new FakeNativeCtApi { OpenGle = RuntimeCtApiErrors.ErrorFileNotFound };
            native.Values["Bool_MotorRun"] = "1";

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.WriteTag("Bool_MotorRun", "0"); });

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("runtime_not_running", details["reason"]);
                Assert.Equal(2u, details["gle"]);
            }

            Assert.Equal(0, native.WriteCount);
            Assert.Equal(0, native.CloseCount);
        }

        [Fact]
        public void WriteLoadFailureThrowsInternalErrorCtapiLoadFailedMirrorReads()
        {
            var native = new FakeNativeCtApi
            {
                Loaded = false,
                LoadGle = 126,
                LoadDetail = "LoadLibrary('D:\\Bin\\ctapi.dll') failed (gle=126)"
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.WriteTag("Bool_MotorRun", "0"); });

                Assert.Equal(ToolErrorCode.InternalError, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("ctapi_load_failed", details["reason"]);
                Assert.Equal(126u, details["gle"]);
                Assert.Contains("ctapi.dll", (string)details["detail"]);
            }

            Assert.Equal(0, native.OpenCount);
            Assert.Equal(0, native.WriteCount);
        }

        [Fact]
        public void CallCicodeSuccessReturnsRetAndResultOnSingleMtaWorkerPerCallLifecycle()
        {
            var native = new FakeNativeCtApi(); // defaults: ret 1, result "8" (spike shape)
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                RuntimeCicodeCallResult result = adapter.CallCicode("Version(0)");

                Assert.True(result.Success);
                Assert.Equal(1u, result.ReturnValue);
                Assert.Equal("8", result.Result);
                Assert.Null(result.Gle);
                Assert.Null(result.CitectStatus);
            }

            Assert.Equal(new List<string> { "EnsureLoaded", "CtOpen", "CtCicode", "CtClose" }, native.CallSequence);
            Assert.Equal(1, native.OpenCount);
            Assert.Equal(1, native.CicodeCount);
            Assert.Equal(1, native.CloseCount);
            Assert.Equal(new List<string> { "Version(0)" }, native.CicodeExpressions);
            AssertAllNativeCallsOnSingleMtaWorker(native, callerThreadId);
        }

        [Fact]
        public void CallCicodeCitectStatusFailureRidesDtoAsDataWithDerivedStatus()
        {
            var native = new FakeNativeCtApi
            {
                CicodeReturnValue = 0,
                CicodeResult = string.Empty,
                CicodeGle = RuntimeCtApiErrors.CitectErrorBase + 999u
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                RuntimeCicodeCallResult result = adapter.CallCicode("NoSuchFunction(0)");

                Assert.False(result.Success);
                Assert.Equal(0u, result.ReturnValue);
                Assert.Equal(string.Empty, result.Result);
                Assert.Equal(RuntimeCtApiErrors.CitectErrorBase + 999u, result.Gle.Value);
                Assert.Equal(999, result.CitectStatus.Value);
            }

            Assert.Equal(1, native.CloseCount);
        }

        [Fact]
        public void CallCicodeWin32GleRidesDtoForServiceWholeCallMapping()
        {
            var native = new FakeNativeCtApi
            {
                CicodeReturnValue = 0,
                CicodeResult = string.Empty,
                CicodeGle = RuntimeCtApiErrors.ErrorPipeNotConnected
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                RuntimeCicodeCallResult result = adapter.CallCicode("Version(0)");

                Assert.False(result.Success);
                Assert.Equal(233u, result.Gle.Value);
                Assert.Null(result.CitectStatus);
            }
        }

        [Fact]
        public void CallCicodeLoadFailureThrowsInternalErrorCtapiLoadFailedMirrorReads()
        {
            var native = new FakeNativeCtApi
            {
                Loaded = false,
                LoadGle = 126,
                LoadDetail = "LoadLibrary('D:\\Bin\\ctapi.dll') failed (gle=126)"
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, allowRuntimeWrites: true))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { adapter.CallCicode("Version(0)"); });

                Assert.Equal(ToolErrorCode.InternalError, ex.Code);
                var details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("ctapi_load_failed", details["reason"]);
                Assert.Equal(126u, details["gle"]);
            }

            Assert.Equal(0, native.OpenCount);
            Assert.Equal(0, native.CicodeCount);
        }

        [Fact]
        public void QueueTimeoutMarksFaultedAndNextCallUsesFreshMtaWorker()
        {
            using (var queue = new MtaWorkerQueue())
            {
                int slowThreadId = 0;
                Assert.Throws<TimeoutException>(delegate
                {
                    queue.Invoke<int>(delegate
                    {
                        Interlocked.Exchange(ref slowThreadId, Thread.CurrentThread.ManagedThreadId);
                        Thread.Sleep(1200);
                        return 1;
                    }, TimeSpan.FromMilliseconds(100), "slow fake call");
                });

                // The wedged worker is abandoned; the next call runs on
                // a fresh MTA worker thread.
                ApartmentState apartment = ApartmentState.Unknown;
                int fastThreadId = queue.Invoke<int>(delegate
                {
                    apartment = Thread.CurrentThread.GetApartmentState();
                    return Thread.CurrentThread.ManagedThreadId;
                }, TimeSpan.FromSeconds(5), "fast fake call");

                Assert.NotEqual(0, slowThreadId);
                Assert.NotEqual(slowThreadId, fastThreadId);
                Assert.Equal(ApartmentState.MTA, apartment);
                Assert.Equal(fastThreadId, queue.WorkerThreadId);
            }
        }
    }
}
