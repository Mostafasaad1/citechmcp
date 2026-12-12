using System.Collections.Generic;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// One evidenced Citect **Runtime**-side process observed by the
    /// production adapter's process probe (<c>Citect32.exe</c> instances
    /// and <c>RuntimeManager.exe</c>): process name, pid, and the main
    /// window title when one exists (the Client <c>Citect32</c> has one;
    /// IO/Alarm/Trend/Report server processes may not). Only facts the
    /// managed process API can evidence are carried — no command-line
    /// role is decoded because <see cref="System.Diagnostics.Process"/>
    /// does not expose it.
    /// </summary>
    public sealed class RuntimeServerProcess
    {
        public string ProcessName { get; set; }

        public int ProcessId { get; set; }

        /// <summary>Main window title, or null when the process has no visible main window title.</summary>
        public string WindowTitle { get; set; }
    }

    /// <summary>
    /// Snapshot returned by <see cref="ICtApiRuntimeBridge.GetStatus"/>
    /// (ticket #29, ADR 0016): whether a **Runtime** is running, whether
    /// a CtAPI probe connection succeeded, the evidenced process
    /// inventory, and any load/connect failure detail. <see cref="ProjectName"/>
    /// is null in production: ADR 0016 proves no documented CtAPI accessor
    /// names the serving **Project**, and the adapter deliberately does
    /// not infer one from <c>citect.ini</c> or process titles. The
    /// snapshot is data, never an exception — <c>runtime_status</c>
    /// never errors.
    /// </summary>
    public sealed class RuntimeStatusSnapshot
    {
        public bool Running { get; set; }

        public bool Connected { get; set; }

        /// <summary>Serving <b>Project</b> when positively known; null in production (ADR 0016: no accessor exists).</summary>
        public string ProjectName { get; set; }

        /// <summary>Evidenced <b>Runtime</b> process inventory (empty when nothing is running).</summary>
        public IReadOnlyList<RuntimeServerProcess> Servers { get; set; }

        /// <summary>
        /// Human-readable CtAPI load failure detail (missing file/export,
        /// failed <c>LoadLibrary</c>), or null when the CtAPI library
        /// loaded. Status reports this as data; tag reads surface it as
        /// <c>internal_error</c>.
        /// </summary>
        public string LoadError { get; set; }

        /// <summary>
        /// Raw Win32/Citect <c>GetLastError</c> of the last failed probe
        /// connect, when any (for example 2 = file not found when down,
        /// 233 = pipe not connected); null when connected or not probed.
        /// </summary>
        public uint? LastError { get; set; }
    }
}
