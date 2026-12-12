using System;
using System.Collections.Generic;
using System.Diagnostics;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Production <see cref="ICtApiRuntimeBridge"/> (ticket #29, ADR
    /// 0012/0016): in-process 32-bit CtAPI from the x86 server process,
    /// behind the <see cref="INativeCtApi"/> seam so tests substitute a
    /// recording fake and no live **Runtime** is touched offline.
    ///
    /// Threading/lifecycle (decided from spike evidence):
    /// <list type="bullet">
    /// <item>All CtAPI calls run sequentially on one dedicated
    /// <b>MTA</b> worker thread (<see cref="MtaWorkerQueue"/>) — Lane D
    /// proved the connected lane entirely on MTA; synchronous calls
    /// block (a disconnected connect takes ~3.2s), so they must never
    /// run on MCP dispatch threads or the Graphics STA thread.</item>
    /// <item><b>Per-call connect/disconnect</b>: every operation opens
    /// its own Lane-A <c>ctOpen</c> handle and closes it
    /// (<c>ctClose</c>) in a finally on the worker. Connected cost is
    /// 86–124ms (Lane D) — acceptable per call — while a cached handle
    /// would need exactly the suspect/reopen machinery ADR 0016 warns
    /// about after Win32 transport errors, plus cross-call state
    /// leaking between tools. Lane A (<c>ctOpen</c>) is used because it
    /// is the lane that <b>proved connected live</b>; the
    /// <c>ctClientCreate</c>+<c>ctOpenEx</c> lane is proven only
    /// disconnected, so it is deliberately not used until a live run
    /// proves it (its client-handle lifecycle —
    /// <c>ctCloseEx(..,FALSE)</c>+<c>ctClientDestroy</c> — is then a
    /// drop-in behind <see cref="INativeCtApi"/>). Per-call lifecycle
    /// also bounds wedge risk: a queue timeout abandons the worker
    /// thread (never reused) and the next call starts clean.</item>
    /// <item>Timeouts (ADR 0016 budgets): connect/status probe 15s;
    /// tag batch 15s + 15s per tag. On timeout the caller fails
    /// <c>internal_error</c> (<c>reason=ctapi_timeout</c>) and the
    /// queue rebuilds its worker on the next call.</item>
    /// </list>
    /// Error mapping (whole-call; per-tag mapping lives in Core via
    /// <see cref="RuntimeCtApiErrors"/>): load failure ⇒
    /// <c>internal_error</c> with gle/detail; connect gle 2/233 ⇒
    /// <c>validation_failed</c>/<c>reason=runtime_not_running</c>
    /// (spec story 25); other connect Win32 errors ⇒
    /// <c>internal_error</c> with raw gle. A Citect-status tag failure
    /// keeps the (per-call) connection for sibling tags; a Win32 tag
    /// failure marks the connection dead and remaining tags receive
    /// the same transport failure without further native calls.
    /// <see cref="GetStatus"/> never throws.
    /// </summary>
    internal sealed class CtApiRuntimeAdapter : ICtApiRuntimeBridge, IDisposable
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
        private const double TagSecondsPerTag = 15.0;

        private readonly ICitechMcpLogger _logger;
        private readonly INativeCtApi _native;
        private readonly Func<string, PreviewCapture> _captureScreenshot;
        private readonly Func<IReadOnlyList<RuntimeServerProcess>> _processProbe;
        private readonly MtaWorkerQueue _queue;
        private bool _disposed;

        public CtApiRuntimeAdapter(ICitectHostEnvironment hostEnvironment, ICitechMcpLogger logger)
            : this(hostEnvironment, logger, new NativeCtApi(hostEnvironment), null, null, null)
        {
        }

        internal CtApiRuntimeAdapter(
            ICitectHostEnvironment hostEnvironment,
            ICitechMcpLogger logger,
            INativeCtApi nativeApi,
            Func<string, PreviewCapture> captureScreenshot,
            Func<IReadOnlyList<RuntimeServerProcess>> processProbe,
            MtaWorkerQueue queue)
        {
            _logger = logger;
            _native = nativeApi ?? throw new ArgumentNullException(nameof(nativeApi));
            _captureScreenshot = captureScreenshot ?? RuntimeWindowCapture.CaptureRuntimeScreenshot;
            _processProbe = processProbe ?? DefaultProcessProbe;
            _queue = queue ?? new MtaWorkerQueue();
        }

        /// <summary>
        /// Status as data, never an error: evidenced process inventory
        /// first; only when a Runtime process is present is a CtAPI
        /// probe connect attempted (avoiding the ~3.2s disconnected
        /// connect cost when nothing is up, and never touching a live
        /// Runtime when nothing is up). <c>ProjectName</c> stays null —
        /// no accessor exists (ADR 0016) and none is inferred.
        /// </summary>
        public RuntimeStatusSnapshot GetStatus()
        {
            IReadOnlyList<RuntimeServerProcess> servers;
            try
            {
                servers = _processProbe() ?? new List<RuntimeServerProcess>();
            }
            catch (Exception)
            {
                servers = new List<RuntimeServerProcess>();
            }

            var snapshot = new RuntimeStatusSnapshot
            {
                Running = servers.Count > 0,
                Connected = false,
                ProjectName = null,
                Servers = servers
            };

            if (!snapshot.Running)
            {
                return snapshot;
            }

            try
            {
                ProbeOutcome outcome = _queue.Invoke<ProbeOutcome>(delegate
                {
                    string loadDetail;
                    uint loadGle;
                    if (!_native.EnsureLoaded(out loadDetail, out loadGle))
                    {
                        return new ProbeOutcome { LoadError = loadDetail, Gle = loadGle };
                    }

                    uint gle;
                    IntPtr handle = _native.CtOpen(out gle);
                    if (handle == IntPtr.Zero)
                    {
                        return new ProbeOutcome { Gle = gle };
                    }

                    try
                    {
                        uint ignored;
                        _native.CtClose(handle, out ignored);
                    }
                    catch (Exception)
                    {
                        // Probe already proved connectivity; a close-side
                        // failure does not flip connected to false.
                    }

                    return new ProbeOutcome { Connected = true };
                }, ConnectTimeout, "ctOpen probe");

                snapshot.Connected = outcome.Connected;
                snapshot.LoadError = outcome.LoadError;
                snapshot.LastError = outcome.Connected ? (uint?)null : outcome.Gle;
                if (outcome.LoadError != null && _logger != null)
                {
                    _logger.Warning("CtAPI runtime status probe: library load failed: " + outcome.LoadError);
                }
            }
            catch (Exception ex)
            {
                // runtime_status never errors: probe failure is data.
                snapshot.Connected = false;
                snapshot.LoadError = ex.Message;
                if (_logger != null)
                {
                    _logger.Warning("CtAPI runtime status probe failed: " + ex.Message);
                }
            }

            return snapshot;
        }

        /// <summary>
        /// Per-call connect → sequential <c>ctTagRead</c> per tag →
        /// close, all on the MTA worker. Whole-call failures throw the
        /// frozen codes documented on the class; per-tag failures ride
        /// on the returned results in request order.
        /// </summary>
        public IReadOnlyList<RuntimeTagReadResult> ReadTags(IReadOnlyList<string> tagNames)
        {
            if (tagNames == null) throw new ArgumentNullException(nameof(tagNames));
            if (tagNames.Count == 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Argument 'tag_names' must be a non-empty array of tag names.",
                    new Dictionary<string, object> { { "reason", "tag_names_empty" } });
            }

            TimeSpan timeout = TimeSpan.FromSeconds(15 + TagSecondsPerTag * tagNames.Count);
            try
            {
                return _queue.Invoke<IReadOnlyList<RuntimeTagReadResult>>(
                    delegate { return ReadTagsCore(tagNames); },
                    timeout,
                    "ctTagRead batch");
            }
            catch (TimeoutException ex)
            {
                if (_logger != null)
                {
                    _logger.Warning("CtAPI runtime read timed out: " + ex.Message);
                }

                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Reading Variable Tags from the Runtime timed out (" + ex.Message + ")",
                    new Dictionary<string, object>
                    {
                        { "reason", "ctapi_timeout" },
                        { "timeout_seconds", timeout.TotalSeconds }
                    });
            }
        }

        private IReadOnlyList<RuntimeTagReadResult> ReadTagsCore(IReadOnlyList<string> tagNames)
        {
            string loadDetail;
            uint loadGle;
            if (!_native.EnsureLoaded(out loadDetail, out loadGle))
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "CtAPI library could not be loaded: " + loadDetail,
                    new Dictionary<string, object>
                    {
                        { "reason", "ctapi_load_failed" },
                        { "detail", loadDetail },
                        { "gle", loadGle },
                        { "citect_status", StatusOrNull(loadGle) }
                    });
            }

            uint gle;
            IntPtr handle = _native.CtOpen(out gle);
            if (handle == IntPtr.Zero)
            {
                if (RuntimeCtApiErrors.IsNotRunningGle(gle))
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Citect Runtime is not running (no CtAPI connection could be opened, gle=" + gle + ").",
                        new Dictionary<string, object>
                        {
                            { "reason", RuntimeService.ReasonRuntimeNotRunning },
                            { "gle", gle },
                            { "citect_status", StatusOrNull(gle) }
                        });
                }

                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "CtAPI connect to the running Runtime failed (gle=" + gle + ").",
                    new Dictionary<string, object>
                    {
                        { "reason", "ctapi_connect_failed" },
                        { "gle", gle },
                        { "citect_status", StatusOrNull(gle) }
                    });
            }

            var results = new List<RuntimeTagReadResult>();
            bool transportDead = false;
            uint deadGle = 0;
            string deadMessage = null;
            try
            {
                foreach (string tagName in tagNames)
                {
                    if (transportDead)
                    {
                        // Win32 transport error kills the connection
                        // (ADR 0016): remaining tags get the same
                        // failure without further native calls.
                        results.Add(RuntimeTagReadResult.Failed(tagName, deadGle, deadMessage));
                        continue;
                    }

                    string value;
                    uint tagGle;
                    bool ok = _native.CtTagRead(handle, tagName, out value, out tagGle);
                    if (ok)
                    {
                        results.Add(RuntimeTagReadResult.Ok(tagName, value));
                    }
                    else
                    {
                        string message = TagFailureMessage(tagName, tagGle);
                        results.Add(RuntimeTagReadResult.Failed(tagName, tagGle, message));
                        if (!RuntimeCtApiErrors.IsCitectError(tagGle))
                        {
                            transportDead = true;
                            deadGle = tagGle;
                            deadMessage = message;
                        }
                    }
                }
            }
            finally
            {
                try
                {
                    uint ignored;
                    _native.CtClose(handle, out ignored);
                }
                catch (Exception)
                {
                    // Close failure on a per-call handle: nothing sane
                    // to retry; results already collected stand.
                }
            }

            return results;
        }

        /// <summary>
        /// PrintWindow capture via the injected/production capture
        /// lane. No CtAPI involvement and no process is disturbed.
        /// A null capture (no qualifying Client window) maps to the
        /// frozen not-running validation error.
        /// </summary>
        public PreviewCapture CaptureRuntimeScreenshot(string projectName)
        {
            PreviewCapture capture = _captureScreenshot(projectName);
            if (capture == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "No Citect Runtime Client window is available to capture"
                        + (string.IsNullOrWhiteSpace(projectName) ? "." : " for Project '" + projectName + "'."),
                    new Dictionary<string, object>
                    {
                        { "reason", RuntimeService.ReasonRuntimeNotRunning },
                        { "project_name", projectName }
                    });
            }

            return capture;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.Dispose();
        }

        private static object StatusOrNull(uint gle)
        {
            int? status = RuntimeCtApiErrors.CitectStatusOf(gle);
            return status.HasValue ? (object)status.Value : null;
        }

        private static string TagFailureMessage(string tagName, uint gle)
        {
            int? status = RuntimeCtApiErrors.CitectStatusOf(gle);
            return "ctTagRead failed for tag '" + tagName + "' (gle=" + gle
                + (status.HasValue ? ", citect_status=" + status.Value : string.Empty) + ").";
        }

        /// <summary>
        /// Evidenced process inventory: every <c>Citect32</c> and
        /// <c>RuntimeManager</c> process with pid + main window title
        /// (null when the process has none). Sorted by pid; unreadable
        /// processes are skipped, never fabricated.
        /// </summary>
        private static IReadOnlyList<RuntimeServerProcess> DefaultProcessProbe()
        {
            var servers = new List<RuntimeServerProcess>();
            foreach (string name in new[] { "Citect32", "RuntimeManager" })
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(name);
                }
                catch (Exception)
                {
                    continue;
                }

                try
                {
                    foreach (Process process in processes)
                    {
                        try
                        {
                            string title = null;
                            try
                            {
                                string mainTitle = process.MainWindowTitle;
                                if (!string.IsNullOrEmpty(mainTitle))
                                {
                                    title = mainTitle;
                                }
                            }
                            catch (Exception)
                            {
                                title = null;
                            }

                            servers.Add(new RuntimeServerProcess
                            {
                                ProcessName = process.ProcessName,
                                ProcessId = process.Id,
                                WindowTitle = title
                            });
                        }
                        catch (Exception)
                        {
                            // Exited between enumeration and read: skip.
                        }
                    }
                }
                finally
                {
                    foreach (Process process in processes)
                    {
                        process.Dispose();
                    }
                }
            }

            servers.Sort(delegate(RuntimeServerProcess left, RuntimeServerProcess right)
            {
                return left.ProcessId.CompareTo(right.ProcessId);
            });
            return servers;
        }

        private sealed class ProbeOutcome
        {
            public bool Connected { get; set; }

            public string LoadError { get; set; }

            public uint Gle { get; set; }
        }
    }
}
