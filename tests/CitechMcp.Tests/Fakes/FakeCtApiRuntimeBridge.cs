using System;
using System.Collections.Generic;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Tests.Fakes
{
    /// <summary>
    /// Deterministic in-memory <see cref="ICtApiRuntimeBridge"/> for
    /// offline tests (ticket #29): configured status snapshot, tag
    /// values/failures (unknown tags default to the spike-frozen
    /// Citect status 424), whole-call connect/load failures mapped the
    /// way the production adapter maps them, and a configurable
    /// screenshot capture/failure. Every method records its call and
    /// the calling managed thread id first, so tests can prove e.g.
    /// that validation failures never reach the bridge. No real
    /// <c>ctapi.dll</c> is loaded and no live **Runtime** is touched.
    /// (MTA-worker threading itself is proven at the adapter/native
    /// seam in <c>CtApiRuntimeAdapterTests</c>; this fake sits above
    /// that seam, mirroring <c>FakeGraphicsBuilderBridge</c>.)
    /// </summary>
    public sealed class FakeCtApiRuntimeBridge : ICtApiRuntimeBridge
    {
        public FakeCtApiRuntimeBridge()
        {
            TagValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            TagErrorGles = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            CallLog = new List<string>();
            CallThreadIds = new List<int>();
        }

        /// <summary>Snapshot returned by GetStatus; null yields a not-running snapshot (or load-error data when <see cref="LoadFailure"/> is set).</summary>
        public RuntimeStatusSnapshot StatusToReturn { get; set; }

        /// <summary>Successful verbatim tag values by name (case-insensitive).</summary>
        public Dictionary<string, string> TagValues { get; }

        /// <summary>Per-tag failure gle by name; wins over <see cref="TagValues"/>.</summary>
        public Dictionary<string, uint> TagErrorGles { get; }

        /// <summary>
        /// When set, ReadTags fails whole-call as a connect failure with
        /// this gle: 2/233 map to validation_failed/runtime_not_running,
        /// anything else to internal_error (production-adapter mapping).
        /// </summary>
        public uint? ConnectGle { get; set; }

        /// <summary>When set, ReadTags throws this (load failure); GetStatus reports its message as load-error data.</summary>
        public ToolException LoadFailure { get; set; }

        /// <summary>Capture returned by CaptureRuntimeScreenshot; null mimics "no Client window" (the fake throws runtime_not_running).</summary>
        public PreviewCapture ScreenshotToReturn { get; set; }

        /// <summary>When set, CaptureRuntimeScreenshot throws this after logging the attempt.</summary>
        public Exception ScreenshotFailure { get; set; }

        /// <summary>Ordered bridge operation attempts ("GetStatus", "ReadTags", "CaptureRuntimeScreenshot"), including failed ones.</summary>
        public List<string> CallLog { get; }

        /// <summary>Managed thread id observed at each bridge entry, parallel to <see cref="CallLog"/>.</summary>
        public List<int> CallThreadIds { get; }

        /// <summary>Tag names passed to the most recent ReadTags call.</summary>
        public IReadOnlyList<string> LastReadTagNames { get; private set; }

        /// <summary>project_name argument of the most recent CaptureRuntimeScreenshot call.</summary>
        public string LastScreenshotProjectName { get; private set; }

        public int ReadTagsCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ReadTags").Count; }
        }

        public int ScreenshotCallCount
        {
            get { return CallLog.FindAll(entry => entry == "CaptureRuntimeScreenshot").Count; }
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
                uint gle = ConnectGle.Value;
                if (RuntimeCtApiErrors.IsNotRunningGle(gle))
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Citect Runtime is not running (no CtAPI connection could be opened, gle=" + gle + ").",
                        new Dictionary<string, object>
                        {
                            { "reason", RuntimeService.ReasonRuntimeNotRunning },
                            { "gle", gle },
                            { "citect_status", null }
                        });
                }

                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "CtAPI connect to the running Runtime failed (gle=" + gle + ").",
                    new Dictionary<string, object>
                    {
                        { "reason", "ctapi_connect_failed" },
                        { "gle", gle },
                        { "citect_status", null }
                    });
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
