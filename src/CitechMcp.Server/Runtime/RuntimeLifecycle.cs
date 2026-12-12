using System;
using System.Diagnostics;
using System.IO;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Identity of an owned Runtime process captured at ownership
    /// time (PID-recycling guard): a bare PID can be reused by
    /// Windows for an unrelated process after the owned
    /// <c>Citect32</c> exits, so <c>runtime_stop</c> must prove the
    /// live process at that PID is still the captured one before
    /// closing or killing it. <see cref="ProcessName"/> /
    /// <see cref="StartTimeUtc"/> are null when they could not be read
    /// at capture time (graceful fallback to the checks that remain).
    /// </summary>
    internal sealed class OwnedProcessIdentity
    {
        public OwnedProcessIdentity(int pid, string processName, DateTime? startTimeUtc)
        {
            Pid = pid;
            ProcessName = processName;
            StartTimeUtc = startTimeUtc;
        }

        public int Pid { get; }

        public string ProcessName { get; }

        public DateTime? StartTimeUtc { get; }

        /// <summary>
        /// Tolerance for start-time comparison (process start times
        /// are read through different handles/layers; 1s absorbs the
        /// jitter without admitting a recycled PID).
        /// </summary>
        internal const int StartTimeToleranceSeconds = 1;

        internal static bool IsCitectRuntimeProcessName(string processName)
        {
            return string.Equals(processName, "Citect32", StringComparison.OrdinalIgnoreCase)
                || string.Equals(processName, "RuntimeManager", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when a live process with the given name/start time is
        /// still the captured identity: the captured name (when known)
        /// must match case-insensitively and be a Citect runtime
        /// process; with no captured name the live process must be a
        /// Citect runtime process. When a start time was captured the
        /// live start time must be present and match within tolerance.
        /// </summary>
        internal bool Matches(string actualProcessName, DateTime? actualStartTimeUtc)
        {
            if (Pid <= 0)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(ProcessName))
            {
                if (!IsCitectRuntimeProcessName(ProcessName))
                {
                    return false;
                }

                if (!string.Equals(ProcessName, actualProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            else if (!IsCitectRuntimeProcessName(actualProcessName))
            {
                return false;
            }

            if (StartTimeUtc.HasValue)
            {
                if (!actualStartTimeUtc.HasValue)
                {
                    return false;
                }

                TimeSpan delta = StartTimeUtc.Value.Subtract(actualStartTimeUtc.Value);
                if (delta < TimeSpan.Zero) delta = delta.Negate();
                return delta <= TimeSpan.FromSeconds(StartTimeToleranceSeconds);
            }

            return true;
        }
    }

    /// <summary>
    /// Injectable process seam for the Runtime lifecycle lane (ticket #31):
    /// the Server adapter's launch/ownership/polling logic runs against
    /// this interface so offline tests substitute a recording fake
    /// (argv recording, scripted pid sets, close/kill recording) and no
    /// real Citect process is ever launched, closed, or killed by the
    /// test suite. The production implementation is
    /// <see cref="SystemRuntimeProcessRunner"/> (this server process's own
    /// children only).
    /// </summary>
    internal interface IRuntimeProcessRunner
    {
        /// <summary>Launches <paramref name="fileName"/> with <paramref name="arguments"/> (already quoted by the caller) in <paramref name="workingDirectory"/> and returns the child pid. Throws on launch failure.</summary>
        int Launch(string fileName, string arguments, string workingDirectory);

        /// <summary>True while <paramref name="pid"/> identifies a live process.</summary>
        bool IsRunning(int pid);

        /// <summary>Requests a graceful close via the process's main window (<c>CloseMainWindow</c>); true when a close message was sent.</summary>
        bool RequestCloseMainWindow(int pid);

        /// <summary>Force-terminates exactly <paramref name="pid"/> (never a process tree, so foreign descendants are untouched).</summary>
        void Kill(int pid);

        /// <summary>
        /// Captures the identity (name + start time when readable) of
        /// the live process at <paramref name="pid"/>, or null when no
        /// such live process exists. Recorded at ownership time so a
        /// later PID reuse cannot redirect close/kill at a foreign
        /// process.
        /// </summary>
        OwnedProcessIdentity TryCaptureIdentity(int pid);

        /// <summary>Identity-aware liveness: true only while the live process at the identity's pid still matches the captured identity.</summary>
        bool IsRunning(OwnedProcessIdentity identity);

        /// <summary>Identity-aware graceful close: no-op (false) when the live process no longer matches the captured identity.</summary>
        bool RequestCloseMainWindow(OwnedProcessIdentity identity);

        /// <summary>Identity-aware force-terminate: no-op when the live process no longer matches the captured identity.</summary>
        void Kill(OwnedProcessIdentity identity);
    }

    /// <summary>
    /// Production <see cref="IRuntimeProcessRunner"/> over
    /// <see cref="System.Diagnostics.Process"/>: launches are this server
    /// process's own children (discrete quoted arguments, no shell),
    /// close is <c>CloseMainWindow</c> on the pid's main window, and kill
    /// targets the single pid only. Handles are disposed immediately;
    /// liveness is re-queried by pid.
    /// </summary>
    internal sealed class SystemRuntimeProcessRunner : IRuntimeProcessRunner
    {
        public int Launch(string fileName, string arguments, string workingDirectory)
        {
            var startInfo = new ProcessStartInfo(fileName)
            {
                Arguments = arguments ?? string.Empty,
                UseShellExecute = false,
                CreateNoWindow = false
            };
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                startInfo.WorkingDirectory = workingDirectory;
            }

            using (Process process = Process.Start(startInfo))
            {
                if (process == null)
                {
                    throw new InvalidOperationException("Process.Start returned no process for '" + fileName + "'.");
                }

                return process.Id;
            }
        }

        public bool IsRunning(int pid)
        {
            if (pid <= 0)
            {
                return false;
            }

            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    return !process.HasExited;
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public bool RequestCloseMainWindow(int pid)
        {
            if (pid <= 0)
            {
                return false;
            }

            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    if (process.HasExited)
                    {
                        return false;
                    }

                    return process.CloseMainWindow();
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                // No main window (e.g. RuntimeManager): nothing to close gracefully.
                return false;
            }
        }

        public void Kill(int pid)
        {
            if (pid <= 0)
            {
                return;
            }

            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
            }
            catch (ArgumentException)
            {
                // Already gone: the caller's liveness re-check decides success.
            }
        }

        public OwnedProcessIdentity TryCaptureIdentity(int pid)
        {
            if (pid <= 0)
            {
                return null;
            }

            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    if (process.HasExited)
                    {
                        return null;
                    }

                    string name = null;
                    try { name = process.ProcessName; }
                    catch (Exception) { name = null; }

                    DateTime? startTimeUtc = null;
                    try { startTimeUtc = process.StartTime.ToUniversalTime(); }
                    catch (Exception) { startTimeUtc = null; }

                    return new OwnedProcessIdentity(pid, name, startTimeUtc);
                }
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        public bool IsRunning(OwnedProcessIdentity identity)
        {
            if (identity == null || identity.Pid <= 0)
            {
                return false;
            }

            try
            {
                using (Process process = Process.GetProcessById(identity.Pid))
                {
                    return !process.HasExited && IdentityMatches(process, identity);
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public bool RequestCloseMainWindow(OwnedProcessIdentity identity)
        {
            if (identity == null || identity.Pid <= 0)
            {
                return false;
            }

            try
            {
                using (Process process = Process.GetProcessById(identity.Pid))
                {
                    if (process.HasExited || !IdentityMatches(process, identity))
                    {
                        return false;
                    }

                    return process.CloseMainWindow();
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                // No main window (e.g. RuntimeManager): nothing to close gracefully.
                return false;
            }
        }

        public void Kill(OwnedProcessIdentity identity)
        {
            if (identity == null || identity.Pid <= 0)
            {
                return;
            }

            try
            {
                using (Process process = Process.GetProcessById(identity.Pid))
                {
                    if (!process.HasExited && IdentityMatches(process, identity))
                    {
                        process.Kill();
                    }
                }
            }
            catch (ArgumentException)
            {
                // Already gone (or recycled): never kill a process whose
                // identity was not proven to be the owned one.
            }
        }

        private static bool IdentityMatches(Process process, OwnedProcessIdentity identity)
        {
            string actualName = null;
            try { actualName = process.ProcessName; }
            catch (Exception) { actualName = null; }

            DateTime? actualStartTimeUtc = null;
            try { actualStartTimeUtc = process.StartTime.ToUniversalTime(); }
            catch (Exception) { actualStartTimeUtc = null; }

            return identity.Matches(actualName, actualStartTimeUtc);
        }
    }

    /// <summary>
    /// Injectable <c>citect.ini</c> seam for the lifecycle lane
    /// (ticket #31): ini path resolution (registry <c>DefaultINIPath</c>,
    /// sibling-<c>Config</c> fallback — the same discovery
    /// <c>VendorReIndexRunner</c> uses), reads, and atomic writes
    /// (temp-file + swap in the ini's own directory, mirroring the Core
    /// writers). Tests point it at temp ini files and can inject write
    /// failures to prove the adapter's restore-on-failure path.
    /// </summary>
    internal interface IRuntimeIniStore
    {
        /// <summary>Resolved default <c>citect.ini</c> path, or null when none resolves.</summary>
        string ResolveIniPath();

        bool Exists(string path);

        byte[] ReadAllBytes(string path);

        /// <summary>Atomically replaces the target's bytes (temp + swap); throws on failure leaving the target untouched.</summary>
        void WriteAllBytesAtomic(string path, byte[] bytes);
    }

    /// <summary>Production <see cref="IRuntimeIniStore"/> over the real file system.</summary>
    internal sealed class FileRuntimeIniStore : IRuntimeIniStore
    {
        private readonly Func<string> _iniPathResolver;

        public FileRuntimeIniStore(Func<string> iniPathResolver)
        {
            _iniPathResolver = iniPathResolver;
        }

        public string ResolveIniPath()
        {
            return _iniPathResolver != null ? _iniPathResolver() : null;
        }

        public bool Exists(string path)
        {
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }

        public byte[] ReadAllBytes(string path)
        {
            return File.ReadAllBytes(path);
        }

        public void WriteAllBytesAtomic(string path, byte[] bytes)
        {
            string directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = ".";
            }

            string tempPath = Path.Combine(
                directory,
                Path.GetFileName(path) + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, null);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup; the swapped target is already durable.
                }
            }
        }
    }

    /// <summary>
    /// Tuning/injectables for the lifecycle lane (ticket #31): process
    /// runner, ini store, exe/ini/backups resolvers, and the bounded
    /// budgets. Production defaults: a 30s start poll (the spike's launch
    /// stayed up ≥30s with no RuntimeManager child — the poll must be
    /// bounded well beyond a process-appearance grace period yet never
    /// hang), a 10s graceful-stop wait plus a 5s force wait. The start
    /// poll budget is separate from (outside) the 15s CtAPI connect
    /// budget: each connect probe inside the poll keeps its own budget.
    /// Tests inject millisecond budgets and fakes throughout.
    /// </summary>
    internal sealed class RuntimeLifecycleOptions
    {
        public IRuntimeProcessRunner ProcessRunner { get; set; }

        public IRuntimeIniStore IniStore { get; set; }

        /// <summary>Resolves <c>Bin\Citect32.exe</c>; null ⇒ adapter default (host install root).</summary>
        public Func<string> Citect32ExePathProvider { get; set; }

        /// <summary>Snapshot Backup root (the per-Project subfolder is appended); null ⇒ <c>%LOCALAPPDATA%\CitechMcp\backups</c>.</summary>
        public Func<string> BackupsRootProvider { get; set; }

        public TimeSpan StartPollTimeout { get; set; } = TimeSpan.FromSeconds(30);

        public TimeSpan StartPollInterval { get; set; } = TimeSpan.FromMilliseconds(250);

        public TimeSpan StopGracefulTimeout { get; set; } = TimeSpan.FromSeconds(10);

        public TimeSpan StopForceTimeout { get; set; } = TimeSpan.FromSeconds(5);

        public TimeSpan StopPollInterval { get; set; } = TimeSpan.FromMilliseconds(100);
    }
}
