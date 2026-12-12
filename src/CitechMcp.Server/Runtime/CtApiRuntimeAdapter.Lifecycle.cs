using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Runtime lifecycle lane of <see cref="CtApiRuntimeAdapter"/>
    /// (ticket #31; partial class — the CtAPI lanes live in
    /// <c>CtApiRuntimeAdapter.cs</c>): read-only <c>citect.ini</c>
    /// preflight, backup-first <c>[CtEdit]RUN</c> switch on explicit
    /// opt-in, the documented <c>Citect32.exe -i"&lt;ini&gt;"</c> launch
    /// form (ADR 0016 Lane C: no documented Project-name switch exists;
    /// Studio → Run remains the documented path), a bounded
    /// adapter-side poll (own budget, outside the 15s connect budget,
    /// on a dedicated lifecycle thread — never sleeping in Core), and
    /// session ownership: PIDs this adapter launched/observed for its
    /// start are recorded here and are the only PIDs
    /// <see cref="StopRuntime"/> may ever close/kill.
    /// </summary>
    internal sealed partial class CtApiRuntimeAdapter
    {
        // Preflight blocker codes (machine-readable; frozen by the tests).
        internal const string BlockerIniNotFound = "ini_not_found";
        internal const string BlockerIniUnreadable = "ini_unreadable";
        internal const string BlockerCtEditMissing = "ctedit_section_missing";
        internal const string BlockerProjectNotCompiled = "project_not_compiled";
        internal const string BlockerIniRunMismatch = "ini_run_mismatch";
        internal const string BlockerIniBackupFailed = "ini_backup_failed";

        private readonly ICitectHostEnvironment _hostEnvironment;
        private readonly IRuntimeProcessRunner _processRunner;
        private readonly IRuntimeIniStore _iniStore;
        private readonly Func<string> _backupsRootProvider;
        private readonly Func<string> _citect32ExePathProvider;
        private readonly TimeSpan _startPollTimeout;
        private readonly TimeSpan _startPollInterval;
        private readonly TimeSpan _stopGracefulTimeout;
        private readonly TimeSpan _stopForceTimeout;
        private readonly TimeSpan _stopPollInterval;

        private readonly object _sessionGate = new object();
        private string _ownedProjectName;

        // Owned identities (PID + captured process name/start time),
        // never bare PIDs alone: Windows may recycle a dead owned
        // PID for a foreign process, and runtime_stop must prove
        // identity before closing/killing anything.
        private List<OwnedProcessIdentity> _ownedIdentities = new List<OwnedProcessIdentity>();

        /// <summary>Owned session Project, or null when this adapter session owns no Runtime (test/diagnostic peek).</summary>
        internal string SessionProjectName
        {
            get
            {
                lock (_sessionGate)
                {
                    return _ownedProjectName;
                }
            }
        }

        /// <summary>Owned session PIDs recorded by the last successful/lingering start (test/diagnostic peek).</summary>
        internal IReadOnlyList<int> SessionPids
        {
            get
            {
                lock (_sessionGate)
                {
                    var pids = new List<int>();
                    foreach (OwnedProcessIdentity identity in _ownedIdentities)
                    {
                        if (identity != null) pids.Add(identity.Pid);
                    }

                    return pids;
                }
            }
        }

        /// <summary>True while this adapter session owns a Runtime (from its own <c>runtime_start</c>).</summary>
        internal bool HasSessionOwnership
        {
            get
            {
                lock (_sessionGate)
                {
                    return _ownedProjectName != null && _ownedIdentities.Count > 0;
                }
            }
        }

        // ------------------------------------------------------------------
        // runtime_start
        // ------------------------------------------------------------------

        /// <summary>
        /// Order is contractual (ticket #31): already-running refusal
        /// first (zero launches, zero ini writes/backups), read-only
        /// preflight next, backup-first ini switch only on explicit
        /// opt-in, then the documented launch form with a bounded poll
        /// on the lifecycle thread. Expected outcomes return as DTO
        /// data; only unexpected faults throw.
        /// </summary>
        public RuntimeStartResult StartRuntime(RuntimeStartRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            var result = new RuntimeStartResult
            {
                Outcome = RuntimeStartOutcome.LaunchFailed,
                ProjectName = request.ProjectName,
                ProjectDirectory = request.ProjectDirectory,
                IniSwitched = false,
                Backups = new List<string>(),
                Pids = new List<int>(),
                ObservedProcesses = new List<RuntimeServerProcess>(),
                Blockers = new List<string>()
            };

            // 1) Already running — before any ini work or launch.
            IReadOnlyList<RuntimeServerProcess> initialServers = ProbeProcessesSafe();
            result.ObservedProcesses = initialServers;
            if (initialServers.Count > 0)
            {
                result.Outcome = RuntimeStartOutcome.AlreadyRunning;
                result.Pids = PidsOf(initialServers);
                return result;
            }

            // The already-running probe found nothing live, so any prior
            // ownership can only refer to processes that have since
            // exited: drop that stale session before a fresh attempt.
            ClearOwnedSession();

            // 2) Project directory must still exist (Core resolved it; re-check for races).
            if (string.IsNullOrWhiteSpace(request.ProjectDirectory) || !Directory.Exists(request.ProjectDirectory))
            {
                result.Outcome = RuntimeStartOutcome.ProjectNotFound;
                return result;
            }

            // 3) Read-only ini preflight.
            string iniPath = null;
            try
            {
                iniPath = _iniStore.ResolveIniPath();
            }
            catch (Exception)
            {
                iniPath = null;
            }

            result.IniPath = iniPath;
            if (string.IsNullOrWhiteSpace(iniPath) || !_iniStore.Exists(iniPath))
            {
                result.Outcome = RuntimeStartOutcome.PreflightFailed;
                result.Blockers = new List<string> { BlockerIniNotFound };
                return result;
            }

            byte[] originalBytes;
            try
            {
                originalBytes = _iniStore.ReadAllBytes(iniPath);
            }
            catch (Exception ex)
            {
                result.Outcome = RuntimeStartOutcome.PreflightFailed;
                result.Blockers = new List<string> { BlockerIniUnreadable };
                result.LastError = ex.Message;
                return result;
            }

            string originalText = DecodeIniBytes(originalBytes);
            CtedItSnapshot ini = ParseCtEdit(originalText);
            result.IniRunValue = ini.RunValue;
            result.IniLastDatabaseValue = ini.LastDatabaseValue;
            result.DatabaseFileCount = CountFiles(request.ProjectDirectory, "*.dbf");
            result.IndexFileCount = CountFiles(request.ProjectDirectory, "*.ndx");

            var blockers = new List<string>();
            if (!ini.SectionPresent)
            {
                blockers.Add(BlockerCtEditMissing);
            }

            // Compiled-artifact signal (honest minimum): a compiled/packed
            // Project carries rebuilt *.ndx indexes for its tables (the
            // vendor ReIndex lane recreates them at pack time, ADR 0011).
            // Errlog cleanliness is deliberately NOT required.
            if (result.IndexFileCount == 0)
            {
                blockers.Add(BlockerProjectNotCompiled);
            }

            bool runMatches = ini.SectionPresent && IniPathEquals(ini.RunValue, request.ProjectDirectory);
            if (blockers.Count > 0)
            {
                result.Outcome = RuntimeStartOutcome.PreflightFailed;
                result.Blockers = blockers;
                return result;
            }

            if (!runMatches && !request.SwitchActiveProject)
            {
                result.Outcome = RuntimeStartOutcome.PreflightFailed;
                result.Blockers = new List<string> { BlockerIniRunMismatch };
                return result;
            }

            // 4) Explicit switch only: Snapshot Backup first, then write
            //    ONLY [CtEdit]RUN (ADR 0012 names [CtEdit]Run; LASTDATABASE
            //    evidence ties it to Builder cold-open (ADR 0009) and WS2
            //    proved it does not start a Runtime — minimal set wins).
            var backups = new List<string>();
            if (request.SwitchActiveProject && !runMatches)
            {
                string sourceName = Path.GetFileName(iniPath);
                try
                {
                    string backupDirectory = Path.Combine(
                        _backupsRootProvider() ?? DefaultBackupsRoot(), request.ProjectName.Trim());
                    string operationId = Guid.NewGuid().ToString("N");
                    string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                    string backupPath = SnapshotBackupStore.CopySnapshot(
                        iniPath, backupDirectory, sourceName, operationId, operationTimestamp);
                    SnapshotBackupStore.PruneSource(backupDirectory, sourceName);
                    backups.Add(backupPath);
                }
                catch (Exception ex)
                {
                    result.Outcome = RuntimeStartOutcome.PreflightFailed;
                    result.Blockers = new List<string> { BlockerIniBackupFailed };
                    result.LastError = ex.Message;
                    result.Backups = backups;
                    return result;
                }

                result.Backups = backups;
                try
                {
                    string newText = ReplaceCtEditRunValue(originalText, request.ProjectDirectory);
                    _iniStore.WriteAllBytesAtomic(iniPath, EncodeIniBytes(newText, originalBytes));
                    CtedItSnapshot verify = ParseCtEdit(DecodeIniBytes(_iniStore.ReadAllBytes(iniPath)));
                    if (!IniPathEquals(verify.RunValue, request.ProjectDirectory))
                    {
                        throw new IOException("citect.ini [CtEdit]RUN verification failed after switch write.");
                    }
                }
                catch (Exception ex)
                {
                    bool restored = false;
                    try
                    {
                        _iniStore.WriteAllBytesAtomic(iniPath, originalBytes);
                        restored = BytesEqual(_iniStore.ReadAllBytes(iniPath), originalBytes);
                    }
                    catch (Exception)
                    {
                        restored = false;
                    }

                    result.Outcome = RuntimeStartOutcome.IniSwitchFailed;
                    result.IniRestored = restored;
                    result.IniSwitched = false;
                    result.LastError = ex.Message;
                    result.Backups = backups;
                    if (_logger != null)
                    {
                        _logger.Warning("runtime_start ini switch failed for Project '" + request.ProjectName
                            + "' (ini_restored=" + restored + "): " + ex.Message);
                    }

                    return result;
                }

                result.IniSwitched = true;
            }

            // 5) Launch attempt — the documented form only.
            string exePath = null;
            try
            {
                exePath = _citect32ExePathProvider();
            }
            catch (Exception)
            {
                exePath = null;
            }

            string quotedIni = QuoteArgument(iniPath);
            result.AttemptedForm = (string.IsNullOrWhiteSpace(exePath) ? "Citect32.exe" : exePath)
                + " -i" + quotedIni;
            result.Backups = backups;

            var baselinePids = new HashSet<int>(PidsOf(ProbeProcessesSafe()));
            int launchedPid = 0;
            try
            {
                launchedPid = _processRunner.Launch(
                    exePath, "-i" + quotedIni, Path.GetDirectoryName(exePath));
            }
            catch (Exception ex)
            {
                result.Outcome = RuntimeStartOutcome.LaunchFailed;
                result.LastError = ex.Message;
                result.ObservedProcesses = ProbeProcessesSafe();
                return result;
            }

            result.LaunchedPid = launchedPid > 0 ? (int?)launchedPid : null;

            // 6) Bounded poll on the lifecycle thread (off dispatch; its
            //    own budget outside the 15s-per-probe connect budget).
            StartPollOutcome poll;
            try
            {
                poll = RunOffDispatch(
                    delegate { return PollForStart(launchedPid, baselinePids); },
                    _startPollTimeout + ConnectTimeout + TimeSpan.FromSeconds(15),
                    "runtime_start poll");
            }
            catch (TimeoutException ex)
            {
                IReadOnlyList<RuntimeServerProcess> serversNow = ProbeProcessesSafe();
                List<int> sessionPids = SessionPidsFrom(serversNow, baselinePids, launchedPid);
                result.Outcome = RuntimeStartOutcome.LaunchFailed;
                result.LastError = ex.Message;
                result.ObservedProcesses = serversNow;
                result.Pids = sessionPids;
                if (sessionPids.Count > 0)
                {
                    RecordOwnedSession(request.ProjectName, sessionPids);
                }

                return result;
            }

            result.ObservedProcesses = poll.Servers ?? new List<RuntimeServerProcess>();
            result.LastError = poll.LastError;
            List<int> session = SessionPidsFrom(result.ObservedProcesses, baselinePids, launchedPid);

            if (poll.Connected)
            {
                result.Outcome = RuntimeStartOutcome.Started;
                result.Pids = session;
                result.LastError = null;
                if (session.Count > 0)
                {
                    RecordOwnedSession(request.ProjectName, session);
                }

                return result;
            }

            result.Outcome = RuntimeStartOutcome.LaunchFailed;
            result.Pids = session;
            if (session.Count > 0)
            {
                // Lingering launched/session processes stay owned so
                // runtime_stop can terminate exactly them.
                RecordOwnedSession(request.ProjectName, session);
            }

            return result;
        }

        private StartPollOutcome PollForStart(int launchedPid, HashSet<int> baselinePids)
        {
            DateTime deadline = DateTime.UtcNow + _startPollTimeout;
            IReadOnlyList<RuntimeServerProcess> lastServers = new List<RuntimeServerProcess>();
            string lastError = null;
            int exitedPolls = 0;

            while (DateTime.UtcNow <= deadline)
            {
                IReadOnlyList<RuntimeServerProcess> servers = ProbeProcessesSafe();
                lastServers = servers;
                bool hasSession = false;
                foreach (RuntimeServerProcess server in servers)
                {
                    if (!baselinePids.Contains(server.ProcessId))
                    {
                        hasSession = true;
                        break;
                    }
                }

                if (hasSession)
                {
                    exitedPolls = 0;
                    RuntimeStatusSnapshot status = GetStatus();
                    if (status != null && status.Servers != null && status.Servers.Count > 0)
                    {
                        lastServers = status.Servers;
                    }

                    if (status != null && status.Connected)
                    {
                        return new StartPollOutcome { Connected = true, Servers = lastServers, LastError = null };
                    }

                    lastError = status != null && !string.IsNullOrEmpty(status.LoadError)
                        ? status.LoadError
                        : (status != null && status.LastError.HasValue
                            ? "Runtime processes present but CtAPI connect not ready (gle=" + status.LastError.Value + ")."
                            : "Runtime processes present but CtAPI connect not ready.");
                }
                else if (launchedPid > 0 && !IsRunningSafe(launchedPid))
                {
                    exitedPolls++;
                    if (exitedPolls >= 3)
                    {
                        lastError = "Launched Citect32 pid " + launchedPid
                            + " exited without RuntimeManager/Citect32 processes appearing "
                            + "(possible Failed_NoProjectSelected refusal: select the Project and use Studio Run).";
                        break;
                    }
                }

                SleepUntilDeadline(deadline, _startPollInterval);
            }

            return new StartPollOutcome { Connected = false, Servers = lastServers, LastError = lastError };
        }

        // ------------------------------------------------------------------
        // runtime_stop
        // ------------------------------------------------------------------

        /// <summary>
        /// Ownership-first stop: with no owned session this is a refusal
        /// (not-owned when anything runs, not-running when nothing does)
        /// and touches no process. With an owned session it gracefully
        /// closes only the owned PIDs, waits bounded, force-kills only
        /// owned remainders, verifies, and clears ownership.
        /// </summary>
        public RuntimeStopResult StopRuntime(string projectName)
        {
            string ownedProject;
            List<OwnedProcessIdentity> ownedIdentities;
            List<int> ownedPids;
            lock (_sessionGate)
            {
                ownedProject = _ownedProjectName;
                ownedIdentities = new List<OwnedProcessIdentity>(_ownedIdentities);
                ownedPids = new List<int>();
                foreach (OwnedProcessIdentity identity in ownedIdentities)
                {
                    if (identity != null) ownedPids.Add(identity.Pid);
                }
            }

            IReadOnlyList<RuntimeServerProcess> servers = ProbeProcessesSafe();
            var result = new RuntimeStopResult
            {
                ProjectName = projectName,
                ObservedProcesses = servers,
                Pids = ownedPids
            };

            if (ownedProject == null || ownedPids.Count == 0)
            {
                result.Outcome = servers.Count > 0
                    ? RuntimeStopOutcome.NotOwned
                    : RuntimeStopOutcome.NotRunning;
                result.Pids = new List<int>();
                return result;
            }

            result.OwnedProjectName = ownedProject;

            if (!string.IsNullOrWhiteSpace(projectName)
                && !string.Equals(projectName.Trim(), ownedProject.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                result.Outcome = RuntimeStopOutcome.ProjectMismatch;
                return result;
            }

            string lastError = null;

            // Graceful phase: CloseMainWindow on owned identities only.
            // Identity check first: a recycled PID (different process
            // name/start time) is treated as already exited and is
            // never closed or killed.
            foreach (OwnedProcessIdentity identity in ownedIdentities)
            {
                if (IsRunningSafe(identity))
                {
                    try
                    {
                        _processRunner.RequestCloseMainWindow(identity);
                    }
                    catch (Exception ex)
                    {
                        lastError = ex.Message;
                    }
                }
            }

            List<OwnedProcessIdentity> remainingIdentities =
                WaitForProcessesToExit(ownedIdentities, _stopGracefulTimeout);
            List<int> remaining = PidsOfIdentities(remainingIdentities);

            // Force phase: owned remainders only, single-pid kills.
            if (remainingIdentities.Count > 0)
            {
                foreach (OwnedProcessIdentity identity in remainingIdentities)
                {
                    try
                    {
                        _processRunner.Kill(identity);
                    }
                    catch (Exception ex)
                    {
                        lastError = ex.Message;
                    }
                }

                remainingIdentities = WaitForProcessesToExit(ownedIdentities, _stopForceTimeout);
                remaining = PidsOfIdentities(remainingIdentities);
            }

            if (remaining.Count == 0)
            {
                ClearOwnedSession();
                result.Outcome = RuntimeStopOutcome.Stopped;
                result.Pids = ownedPids;
                result.ObservedProcesses = ProbeProcessesSafe();
                result.LastError = null;
                return result;
            }

            // Retain ownership of the remainder so a retry can finish it
            // (original captured identities, not re-captured bare PIDs).
            RecordOwnedSession(ownedProject, remainingIdentities);
            result.Outcome = RuntimeStopOutcome.StopFailed;
            result.Pids = remaining;
            result.LastError = lastError ?? "Owned PIDs still running after graceful close and force kill: "
                + string.Join(", ", remaining) + ".";
            return result;
        }

        // ------------------------------------------------------------------
        // Session ownership
        // ------------------------------------------------------------------

        private void RecordOwnedSession(string projectName, List<int> pids)
        {
            var identities = new List<OwnedProcessIdentity>();
            if (pids != null)
            {
                foreach (int pid in pids)
                {
                    identities.Add(CaptureIdentitySafe(pid));
                }
            }

            RecordOwnedSession(projectName, identities);
        }

        private void RecordOwnedSession(string projectName, List<OwnedProcessIdentity> identities)
        {
            lock (_sessionGate)
            {
                _ownedProjectName = projectName;
                _ownedIdentities = identities != null
                    ? new List<OwnedProcessIdentity>(identities)
                    : new List<OwnedProcessIdentity>();
            }
        }

        private OwnedProcessIdentity CaptureIdentitySafe(int pid)
        {
            try
            {
                OwnedProcessIdentity captured = _processRunner.TryCaptureIdentity(pid);
                if (captured != null) return captured;
            }
            catch (Exception)
            {
                // Graceful fallback below (bare PID identity: the
                // runner's identity checks then require a Citect
                // runtime process name on the live process).
            }

            return new OwnedProcessIdentity(pid, null, null);
        }

        private void ClearOwnedSession()
        {
            lock (_sessionGate)
            {
                _ownedProjectName = null;
                _ownedIdentities = new List<OwnedProcessIdentity>();
            }
        }

        // ------------------------------------------------------------------
        // Poll/wait machinery (adapter layer only)
        // ------------------------------------------------------------------

        private List<int> SessionPidsFrom(
            IReadOnlyList<RuntimeServerProcess> servers, HashSet<int> baselinePids, int launchedPid)
        {
            var pids = new List<int>();
            foreach (int pid in PidsOf(servers))
            {
                if (!baselinePids.Contains(pid) && !pids.Contains(pid))
                {
                    pids.Add(pid);
                }
            }

            if (launchedPid > 0 && IsRunningSafe(launchedPid) && !pids.Contains(launchedPid))
            {
                pids.Add(launchedPid);
            }

            pids.Sort();
            return pids;
        }

        private List<OwnedProcessIdentity> WaitForProcessesToExit(
            List<OwnedProcessIdentity> identities, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                List<OwnedProcessIdentity> remaining = RemainingRunning(identities);
                if (remaining.Count == 0 || DateTime.UtcNow >= deadline)
                {
                    return remaining;
                }

                SleepUntilDeadline(deadline, _stopPollInterval);
            }
        }

        private List<OwnedProcessIdentity> RemainingRunning(List<OwnedProcessIdentity> identities)
        {
            var remaining = new List<OwnedProcessIdentity>();
            foreach (OwnedProcessIdentity identity in identities)
            {
                if (IsRunningSafe(identity))
                {
                    remaining.Add(identity);
                }
            }

            return remaining;
        }

        private static List<int> PidsOfIdentities(List<OwnedProcessIdentity> identities)
        {
            var pids = new List<int>();
            if (identities != null)
            {
                foreach (OwnedProcessIdentity identity in identities)
                {
                    if (identity != null) pids.Add(identity.Pid);
                }
            }

            return pids;
        }

        private bool IsRunningSafe(int pid)
        {
            try
            {
                return _processRunner.IsRunning(pid);
            }
            catch (Exception)
            {
                // Conservative: a liveness-probe fault counts as still
                // running so the bounded waits escalate honestly.
                return true;
            }
        }

        private bool IsRunningSafe(OwnedProcessIdentity identity)
        {
            if (identity == null)
            {
                return false;
            }

            try
            {
                return _processRunner.IsRunning(identity);
            }
            catch (Exception)
            {
                // Conservative on runner faults (identity mismatch is
                // a false RESULT, not an exception, so recycled PIDs
                // still read as exited): count as still running so
                // the bounded waits escalate honestly.
                return true;
            }
        }

        private static void SleepUntilDeadline(DateTime deadline, TimeSpan interval)
        {
            if (interval <= TimeSpan.Zero)
            {
                return;
            }

            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            Thread.Sleep(remaining < interval ? remaining : interval);
        }

        /// <summary>
        /// Runs the start poll on a dedicated background lifecycle thread
        /// and joins it here: the wait/sleep loops never run on MCP
        /// dispatch threads (the calling thread only waits for the poll
        /// result, exactly like the CtAPI MTA queue waits), while the
        /// poll's own CtAPI probes still serialize on the MTA worker.
        /// </summary>
        private static T RunOffDispatch<T>(Func<T> work, TimeSpan joinTimeout, string operation)
        {
            T result = default(T);
            Exception failure = null;
            var thread = new Thread((ThreadStart)delegate
            {
                try
                {
                    result = work();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.Name = "CitechMcp Runtime lifecycle (poll)";
            thread.IsBackground = true;
            thread.Start();

            if (!thread.Join(joinTimeout))
            {
                throw new TimeoutException(
                    "Runtime lifecycle operation '" + operation + "' did not finish within "
                    + joinTimeout.TotalSeconds.ToString("0") + "s; the poll thread was left backgrounded "
                    + "and bounded by its own deadline.");
            }

            if (failure != null)
            {
                throw new InvalidOperationException(
                    "Runtime lifecycle operation '" + operation + "' failed: " + failure.Message, failure);
            }

            return result;
        }

        private IReadOnlyList<RuntimeServerProcess> ProbeProcessesSafe()
        {
            try
            {
                return _processProbe() ?? new List<RuntimeServerProcess>();
            }
            catch (Exception)
            {
                return new List<RuntimeServerProcess>();
            }
        }

        private static List<int> PidsOf(IReadOnlyList<RuntimeServerProcess> servers)
        {
            var pids = new List<int>();
            if (servers != null)
            {
                foreach (RuntimeServerProcess server in servers)
                {
                    if (server != null)
                    {
                        pids.Add(server.ProcessId);
                    }
                }
            }

            return pids;
        }

        private static int CountFiles(string directory, string pattern)
        {
            try
            {
                return Directory.GetFiles(directory, pattern).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
            {
                return false;
            }

            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static string QuoteArgument(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "\"\"";
            }

            string escaped = value.Replace("\"", "\\\"");
            if (escaped.EndsWith("\\", StringComparison.Ordinal))
            {
                escaped += "\\";
            }

            return "\"" + escaped + "\"";
        }

        // ------------------------------------------------------------------
        // Production resolvers (registry DefaultINIPath + sibling Config,
        // mirroring VendorReIndexRunner; Bin\Citect32.exe from host home)
        // ------------------------------------------------------------------

        internal static string ResolveDefaultIniPath(ICitectHostEnvironment hostEnvironment)
        {
            return ResolveDefaultIniPath(hostEnvironment, delegate
            {
                var info = new WindowsCitectRegistryReader().GetCitectScadaInfo();
                return info != null ? info.DefaultIniPath : null;
            });
        }

        /// <summary>
        /// Ini discovery with CLI/env user-root isolation: when the
        /// user root came from <c>--user-root</c> / <c>CITECHMCP_USER_ROOT</c>
        /// (<see cref="PathResolutionSource.CliOverride"/> /
        /// <see cref="PathResolutionSource.EnvironmentVariable"/>), only
        /// the sibling <c>&lt;dataRoot&gt;\Config\citect.ini</c> is
        /// eligible — never the Windows Registry <c>DefaultIniPath</c>,
        /// which belongs to the real workstation install and must not
        /// be mutated by an isolated (<c>--user-root &lt;temp&gt;\User</c>)
        /// server. Without an override, registry first, then sibling.
        /// The registry reader is injectable so offline tests can prove
        /// the isolation on a machine with a real registry ini.
        /// </summary>
        internal static string ResolveDefaultIniPath(
            ICitectHostEnvironment hostEnvironment, Func<string> registryDefaultIniPathProvider)
        {
            ResolvedPath resolvedUserRoot = null;
            try
            {
                resolvedUserRoot = hostEnvironment != null ? hostEnvironment.ResolveUserRootPath() : null;
            }
            catch (Exception)
            {
                resolvedUserRoot = null;
            }

            bool overrideIsolated = resolvedUserRoot != null
                && (resolvedUserRoot.Source == PathResolutionSource.CliOverride
                    || resolvedUserRoot.Source == PathResolutionSource.EnvironmentVariable);
            if (overrideIsolated)
            {
                string overrideSibling = SiblingIniPath(resolvedUserRoot.Path);
                return overrideSibling != null && File.Exists(overrideSibling) ? overrideSibling : null;
            }

            try
            {
                string fromRegistry = registryDefaultIniPathProvider != null
                    ? registryDefaultIniPathProvider()
                    : null;
                if (!string.IsNullOrWhiteSpace(fromRegistry) && File.Exists(fromRegistry))
                {
                    return fromRegistry;
                }
            }
            catch (Exception)
            {
                // Fall through to the sibling-config discovery below.
            }

            try
            {
                string userRoot = resolvedUserRoot != null ? resolvedUserRoot.Path : null;
                if (string.IsNullOrWhiteSpace(userRoot) && hostEnvironment != null)
                {
                    userRoot = hostEnvironment.ResolveUserRoot();
                }

                string sibling = SiblingIniPath(userRoot);
                if (sibling != null && File.Exists(sibling))
                {
                    return sibling;
                }
            }
            catch (Exception)
            {
                // No resolvable ini: the caller reports the preflight blocker.
            }

            return null;
        }

        private static string SiblingIniPath(string userRoot)
        {
            if (string.IsNullOrWhiteSpace(userRoot))
            {
                return null;
            }

            string dataRoot = Path.GetDirectoryName(
                userRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return dataRoot == null ? null : Path.Combine(dataRoot, "Config", "citect.ini");
        }

        private static string ResolveDefaultCitect32ExePath(ICitectHostEnvironment hostEnvironment)
        {
            try
            {
                string home = hostEnvironment != null ? hostEnvironment.ResolveCitectHome() : null;
                return string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, "Bin", "Citect32.exe");
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string DefaultBackupsRoot()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "backups");
        }

        // ------------------------------------------------------------------
        // citect.ini [CtEdit] parsing/mutation helpers
        // (line-oriented; every byte outside the RUN value is preserved)
        // ------------------------------------------------------------------

        private sealed class CtedItSnapshot
        {
            public bool SectionPresent { get; set; }

            public string RunValue { get; set; }

            public string LastDatabaseValue { get; set; }
        }

        private sealed class IniLine
        {
            public string Content { get; set; }

            public string Ending { get; set; }
        }

        private sealed class StartPollOutcome
        {
            public bool Connected { get; set; }

            public IReadOnlyList<RuntimeServerProcess> Servers { get; set; }

            public string LastError { get; set; }
        }

        private static CtedItSnapshot ParseCtEdit(string text)
        {
            var snapshot = new CtedItSnapshot();
            string section = null;
            foreach (IniLine line in SplitIniLines(text ?? string.Empty))
            {
                string trimmed = line.Content.Trim();
                if (trimmed.Length >= 2 && trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    section = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    if (string.Equals(section, "CtEdit", StringComparison.OrdinalIgnoreCase))
                    {
                        snapshot.SectionPresent = true;
                    }

                    continue;
                }

                if (section == null || !string.Equals(section, "CtEdit", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int equals = line.Content.IndexOf('=');
                if (equals <= 0)
                {
                    continue;
                }

                string key = line.Content.Substring(0, equals).Trim();
                string value = line.Content.Substring(equals + 1).Trim();
                if (snapshot.RunValue == null
                    && string.Equals(key, "RUN", StringComparison.OrdinalIgnoreCase))
                {
                    snapshot.RunValue = value;
                }
                else if (snapshot.LastDatabaseValue == null
                    && string.Equals(key, "LASTDATABASE", StringComparison.OrdinalIgnoreCase))
                {
                    snapshot.LastDatabaseValue = value;
                }
            }

            return snapshot;
        }

        /// <summary>
        /// Returns <paramref name="text"/> with only the first
        /// <c>[CtEdit]RUN</c> value replaced (prefix/whitespace preserved);
        /// inserts <c>RUN=</c> directly under an existing <c>[CtEdit]</c>
        /// header when the key is absent. Never creates a section.
        /// </summary>
        internal static string ReplaceCtEditRunValue(string text, string newRunValue)
        {
            List<IniLine> lines = SplitIniLines(text ?? string.Empty);
            string section = null;
            int sectionHeaderIndex = -1;
            int runLineIndex = -1;

            for (int i = 0; i < lines.Count; i++)
            {
                string trimmed = lines[i].Content.Trim();
                if (trimmed.Length >= 2 && trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    section = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    if (sectionHeaderIndex < 0
                        && string.Equals(section, "CtEdit", StringComparison.OrdinalIgnoreCase))
                    {
                        sectionHeaderIndex = i;
                    }

                    continue;
                }

                if (runLineIndex >= 0 || section == null
                    || !string.Equals(section, "CtEdit", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int equals = lines[i].Content.IndexOf('=');
                if (equals <= 0)
                {
                    continue;
                }

                string key = lines[i].Content.Substring(0, equals).Trim();
                if (string.Equals(key, "RUN", StringComparison.OrdinalIgnoreCase))
                {
                    runLineIndex = i;
                }
            }

            if (runLineIndex >= 0)
            {
                IniLine line = lines[runLineIndex];
                int equals = line.Content.IndexOf('=');
                int valueStart = equals + 1;
                while (valueStart < line.Content.Length
                    && (line.Content[valueStart] == ' ' || line.Content[valueStart] == '\t'))
                {
                    valueStart++;
                }

                line.Content = line.Content.Substring(0, valueStart) + newRunValue;
            }
            else if (sectionHeaderIndex >= 0)
            {
                IniLine header = lines[sectionHeaderIndex];
                string ending = header.Ending;
                if (string.IsNullOrEmpty(ending))
                {
                    header.Ending = "\r\n";
                    ending = string.Empty;
                }

                lines.Insert(sectionHeaderIndex + 1, new IniLine
                {
                    Content = "RUN=" + newRunValue,
                    Ending = ending
                });
            }
            else
            {
                throw new InvalidOperationException("citect.ini has no [CtEdit] section to switch [CtEdit]RUN in.");
            }

            var builder = new StringBuilder();
            foreach (IniLine line in lines)
            {
                builder.Append(line.Content);
                builder.Append(line.Ending);
            }

            return builder.ToString();
        }

        private static List<IniLine> SplitIniLines(string text)
        {
            var lines = new List<IniLine>();
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\r' || text[i] == '\n')
                {
                    int endingStart = i;
                    if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    lines.Add(new IniLine
                    {
                        Content = text.Substring(start, endingStart - start),
                        Ending = text.Substring(endingStart, i - endingStart + 1)
                    });
                    start = i + 1;
                }
            }

            if (start < text.Length || (text.Length > 0 && (text[text.Length - 1] == '\r' || text[text.Length - 1] == '\n')))
            {
                // Trailing segment (possibly empty after a final newline is
                // represented by the loop above; only add a real tail here).
                if (start < text.Length)
                {
                    lines.Add(new IniLine { Content = text.Substring(start), Ending = string.Empty });
                }
            }
            else if (text.Length > 0)
            {
                lines.Add(new IniLine { Content = text.Substring(start), Ending = string.Empty });
            }

            return lines;
        }

        private static bool IniPathEquals(string left, string right)
        {
            if (left == null || right == null)
            {
                return left == null && right == null;
            }

            return string.Equals(TrimIniPath(left), TrimIniPath(right), StringComparison.OrdinalIgnoreCase);
        }

        private static string TrimIniPath(string path)
        {
            string trimmed = path.Trim();
            while (trimmed.Length > 3
                && (trimmed.EndsWith("\\", StringComparison.Ordinal)
                    || trimmed.EndsWith("/", StringComparison.Ordinal)))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }

            return trimmed;
        }

        internal static string DecodeIniBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return string.Empty;
            }

            // ANSI (Encoding.Default) round-trips the install ini's ASCII
            // byte layout; a UTF-8 BOM is honoured when present — and
            // STRIPPED, otherwise U+FEFF at index 0 hides a first-line
            // "[CtEdit]" header from the section parser.
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }

            return Encoding.Default.GetString(bytes);
        }

        internal static byte[] EncodeIniBytes(string text, byte[] originalBytes)
        {
            if (originalBytes != null && originalBytes.Length >= 3
                && originalBytes[0] == 0xEF && originalBytes[1] == 0xBB && originalBytes[2] == 0xBF)
            {
                // Preserve the UTF-8 BOM byte-for-byte around the text.
                byte[] textBytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
                var result = new byte[3 + textBytes.Length];
                result[0] = 0xEF;
                result[1] = 0xBB;
                result[2] = 0xBF;
                Buffer.BlockCopy(textBytes, 0, result, 3, textBytes.Length);
                return result;
            }

            return Encoding.Default.GetBytes(text);
        }
    }
}
