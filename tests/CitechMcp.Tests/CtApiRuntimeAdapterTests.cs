using System;
using System.Collections.Generic;
using System.Threading;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.Runtime;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Recording fake over the internal native CtAPI seam
    /// (<see cref="INativeCtApi"/>): every native entry records the
    /// calling thread id + apartment and the open/close/read counts, so
    /// the production adapter's MTA serialisation and per-call
    /// connect/disconnect lifecycle are proven offline. No real
    /// <c>ctapi.dll</c> load, no live Runtime attach.
    /// </summary>
    internal sealed class FakeNativeCtApi : INativeCtApi
    {
        private readonly object _gate = new object();

        public FakeNativeCtApi()
        {
            Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ErrorGles = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            ThreadIds = new List<int>();
            Apartments = new List<ApartmentState>();
            Reads = new List<string>();
        }

        public bool Loaded { get; set; } = true;

        public string LoadDetail { get; set; }

        public uint LoadGle { get; set; }

        public uint? OpenGle { get; set; }

        public Dictionary<string, string> Values { get; }

        public Dictionary<string, uint> ErrorGles { get; }

        public List<int> ThreadIds { get; }

        public List<ApartmentState> Apartments { get; }

        public List<string> Reads { get; }

        public int OpenCount { get; private set; }

        public int CloseCount { get; private set; }

        public int ReadCount { get; private set; }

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

        public IntPtr CtOpen(out uint gle)
        {
            Record();
            lock (_gate)
            {
                OpenCount++;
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
    /// The injected process probe keeps this deterministic on a
    /// machine where a real Runtime may be up — it is never probed.
    /// </summary>
    public sealed class CtApiRuntimeAdapterTests
    {
        private static CtApiRuntimeAdapter CreateAdapter(
            FakeNativeCtApi native,
            IReadOnlyList<RuntimeServerProcess> processes = null,
            Func<string, PreviewCapture> capture = null)
        {
            return new CtApiRuntimeAdapter(
                null,
                null,
                native,
                capture,
                delegate { return processes ?? new List<RuntimeServerProcess>(); },
                null);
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
