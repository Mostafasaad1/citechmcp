using System.Collections.Generic;
using CitechMcp.Core.Runtime;

namespace CitechMcp.Core.Seams
{
    /// <summary>Outcome of a bridged <c>runtime_start</c> attempt (ticket #31).</summary>
    public enum RuntimeStartOutcome
    {
        /// <summary>Runtime processes appeared and a CtAPI probe connected.</summary>
        Started,

        /// <summary>A Citect32/RuntimeManager process was already present; nothing was launched or mutated.</summary>
        AlreadyRunning,

        /// <summary>The resolved Project directory vanished between resolution and the bridge call.</summary>
        ProjectNotFound,

        /// <summary>Read-only ini/project preflight found blockers; nothing was launched or mutated.</summary>
        PreflightFailed,

        /// <summary>The explicit <c>switch_active_project</c> ini mutation failed (original bytes restored when <see cref="RuntimeStartResult.IniRestored"/>); nothing was launched.</summary>
        IniSwitchFailed,

        /// <summary>The documented launch form was attempted but no connectable Runtime resulted.</summary>
        LaunchFailed
    }

    /// <summary>
    /// Request handed from the Core runtime service to
    /// <see cref="ICtApiRuntimeBridge.StartRuntime"/> (ticket #31): the
    /// already-validated Project name, its resolved directory, and the
    /// caller's explicit ini-switch opt-in. Core performs no process or
    /// CtAPI work; the Server adapter owns ini preflight/mutation,
    /// launch, polling, and session ownership behind this DTO.
    /// </summary>
    public sealed class RuntimeStartRequest
    {
        public string ProjectName { get; set; }

        /// <summary>Resolved Project directory (registry/user-root resolution done by the caller).</summary>
        public string ProjectDirectory { get; set; }

        /// <summary>True only when the caller explicitly passed <c>switch_active_project:true</c>.</summary>
        public bool SwitchActiveProject { get; set; }

        /// <summary>
        /// True only when the caller explicitly passed
        /// <c>accept_demo_mode:true</c> (Issue #82, ADR-0025 Probe
        /// 4). Default false is fail-closed: the adapter never
        /// enumerates or clicks any dialog.
        /// </summary>
        public bool AcceptDemoMode { get; set; }
    }

    /// <summary>
    /// One <c>runtime_start</c> outcome as data (ticket #31, ADR 0012/0016):
    /// expected refusals and launch failures ride DTO fields (the Core
    /// service maps them to the frozen wire shapes); the adapter throws
    /// only for truly unexpected faults. Evidence constraints are carried
    /// honestly: ADR 0016 Lane C proves there is no documented CLI naming
    /// a Project — the attempted form is the documented
    /// <c>Citect32.exe -i"&lt;ini&gt;"</c> form only. Facts the service must
    /// still report on failure (whether the ini was switched, which
    /// Snapshot Backups exist, what processes were observed, the launched
    /// pid) all ride here. When a launched process lingers after a failed
    /// connect, its pid is in <see cref="Pids"/> and recorded as owned by
    /// the adapter session so <c>runtime_stop</c> can clean it up.
    /// </summary>
    public sealed class RuntimeStartResult
    {
        public RuntimeStartOutcome Outcome { get; set; }

        public string ProjectName { get; set; }

        public string ProjectDirectory { get; set; }

        /// <summary>Resolved <c>citect.ini</c> path used for preflight/launch; null when unresolved.</summary>
        public string IniPath { get; set; }

        /// <summary>True when this call actually switched <c>[CtEdit]RUN</c> (backup-first); false when RUN already matched or no switch was requested/attempted.</summary>
        public bool IniSwitched { get; set; }

        /// <summary>For <see cref="RuntimeStartOutcome.IniSwitchFailed"/>: true when the original ini bytes were restored after the failed mutation.</summary>
        public bool IniRestored { get; set; }

        /// <summary>Snapshot Backup paths taken by this call (ini backup on an explicit switch), full paths.</summary>
        public IReadOnlyList<string> Backups { get; set; }

        /// <summary>Human-readable attempted launch form (for example <c>Citect32.exe -i"&lt;ini&gt;"</c>), or null when no launch was attempted.</summary>
        public string AttemptedForm { get; set; }

        /// <summary>Pid of the process this call launched (the documented-form <c>Citect32</c>), or null when none was launched.</summary>
        public int? LaunchedPid { get; set; }

        /// <summary>
        /// Session PIDs: on success the Runtime processes that appeared for
        /// this launch; on a lingering-process launch failure the same set,
        /// recorded as owned so <c>runtime_stop</c> can terminate only them.
        /// </summary>
        public IReadOnlyList<int> Pids { get; set; }

        /// <summary>Last evidenced process inventory from the poll (session processes included).</summary>
        public IReadOnlyList<RuntimeServerProcess> ObservedProcesses { get; set; }

        /// <summary>Structured preflight blocker codes (for example <c>ini_not_found</c>, <c>project_not_compiled</c>, <c>ini_run_mismatch</c>).</summary>
        public IReadOnlyList<string> Blockers { get; set; }

        /// <summary>Raw <c>[CtEdit]RUN</c> value observed read-only during preflight; null when absent/unreadable.</summary>
        public string IniRunValue { get; set; }

        /// <summary>Raw <c>[CtEdit]LASTDATABASE</c> value observed read-only during preflight (never written by this tool); null when absent.</summary>
        public string IniLastDatabaseValue { get; set; }

        /// <summary>Count of <c>*.ndx</c> index files found in the Project directory (compiled-artifact signal).</summary>
        public int IndexFileCount { get; set; }

        /// <summary>Count of <c>*.dbf</c> tables found in the Project directory (diagnostic).</summary>
        public int DatabaseFileCount { get; set; }

        /// <summary>Adapter-composed technical last-error detail (launch exception, final probe gle, ...); null on success.</summary>
        public string LastError { get; set; }

        /// <summary>
        /// True when this start clicked the strict Probe-4 Demo Mode
        /// OK button on an owned PID and verified the modal closed
        /// (Issue #82). Always surfaced as <c>demo_mode_accepted</c>
        /// in success and failure details; false whenever
        /// <c>accept_demo_mode</c> was not passed.
        /// </summary>
        public bool DemoModeAccepted { get; set; }

        /// <summary>
        /// First unexpected modal captured on an owned PID during
        /// the start poll (never clicked; Issue #82 negative
        /// control), or null when no owned <c>#32770</c> modal other
        /// than the verified Demo Mode modal was seen.
        /// </summary>
        public DemoModeModalSnapshot UnexpectedDemoModeModal { get; set; }
    }

    /// <summary>Outcome of a bridged <c>runtime_stop</c> attempt (ticket #31).</summary>
    public enum RuntimeStopOutcome
    {
        /// <summary>The session-owned Runtime was terminated and ownership cleared.</summary>
        Stopped,

        /// <summary>No Runtime process is running and this session owns none.</summary>
        NotRunning,

        /// <summary>A Runtime is running but this server session did not start it; nothing was touched.</summary>
        NotOwned,

        /// <summary>The requested Project does not match the owned session's Project; nothing was touched.</summary>
        ProjectMismatch,

        /// <summary>Owned processes could not be fully terminated within the bounded waits; ownership of the remainder is retained.</summary>
        StopFailed
    }

    /// <summary>
    /// One <c>runtime_stop</c> outcome as data (ticket #31, ADR 0012): the
    /// adapter stops <b>only</b> PIDs recorded by its own
    /// <see cref="ICtApiRuntimeBridge.StartRuntime"/> in this server
    /// session and refuses every other case as data for the Core service
    /// to map (never a kill attempt against a user-launched Runtime).
    /// </summary>
    public sealed class RuntimeStopResult
    {
        public RuntimeStopOutcome Outcome { get; set; }

        /// <summary>Requested <c>project_name</c> (null when the caller passed none).</summary>
        public string ProjectName { get; set; }

        /// <summary>Project of the owned session when one exists; null otherwise.</summary>
        public string OwnedProjectName { get; set; }

        /// <summary>
        /// On <see cref="RuntimeStopOutcome.Stopped"/>: the owned PIDs that
        /// were terminated. On <see cref="RuntimeStopOutcome.StopFailed"/>:
        /// the owned PIDs still running. On refusal outcomes: the owned
        /// PIDs when a session exists, otherwise empty.
        /// </summary>
        public IReadOnlyList<int> Pids { get; set; }

        /// <summary>Evidenced process inventory observed by the adapter (basis for refusals).</summary>
        public IReadOnlyList<RuntimeServerProcess> ObservedProcesses { get; set; }

        /// <summary>Adapter-composed technical last-error detail; null on success.</summary>
        public string LastError { get; set; }
    }
}
