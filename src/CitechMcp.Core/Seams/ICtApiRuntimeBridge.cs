using System.Collections.Generic;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Edge seam over the in-process 32-bit CtAPI (<c>ctapi.dll</c>)
    /// **Runtime** surface (ticket #29, ADR 0012/0016) — the runtime
    /// analogue of <see cref="IGraphicsBuilderBridge"/>: the production
    /// implementation (<c>CtApiRuntimeAdapter</c> in the Server project)
    /// P/Invokes <c>ctapi.dll</c> on a dedicated MTA worker thread and
    /// captures the Runtime Client window with <c>PrintWindow</c>;
    /// tests substitute a deterministic in-memory fake so status,
    /// partial reads, not-running, and load-failure shapes are covered
    /// offline with no live **Runtime** attached. Core stays
    /// <c>ctapi</c>-free: no native handles or Win32 types cross here.
    ///
    /// Contract (ADR 0016 frozen error mapping):
    /// <list type="bullet">
    /// <item><see cref="GetStatus"/> never throws <see cref="ToolException"/>:
    /// disconnected/load-failure states are data on the snapshot.</item>
    /// <item><see cref="ReadTags"/> returns one result per requested tag
    /// (partial success is normal) and throws only whole-call failures:
    /// CtAPI load failure ⇒ <c>internal_error</c> with raw gle/detail in
    /// details; connect failure with Win32 gle 2/233 (or a Win32
    /// transport signature) ⇒ <c>validation_failed</c> with
    /// <c>reason=runtime_not_running</c>; other connect Win32 errors ⇒
    /// <c>internal_error</c> with raw gle in details. Per-tag Citect-status
    /// failures ride on the results for <see cref="RuntimeCtApiErrors"/>
    /// mapping by the caller.</item>
    /// <item><see cref="WriteTag"/>/<see cref="CallCicode"/> (ticket #30,
    /// gated): single-tag <c>ctTagWrite</c> / single verbatim
    /// <c>ctCicode</c> call on the same per-call MTA Lane-A lifecycle as
    /// reads. Native-call failures ride the result DTOs (the caller maps
    /// Citect statuses and Win32 transport gles); load/connect/timeout
    /// whole-call failures throw exactly like <see cref="ReadTags"/>.
    /// Implementations may assume the caller already passed the
    /// <b>Runtime Write Gate</b> — the Core runtime service enforces it
    /// before any bridge contact (and the production adapter refuses
    /// again when constructed gate-closed), so these methods are only
    /// ever reached with the gate open.</item>
    /// <item><see cref="CaptureRuntimeScreenshot"/> throws
    /// <c>validation_failed</c> with <c>reason=runtime_not_running</c>
    /// when no Runtime Client window qualifies; it never touches CtAPI
    /// and never disturbs any process.</item>
    /// <item><see cref="StartRuntime"/>/<see cref="StopRuntime"/>
    /// (ticket #31, ADR 0012): lifecycle operations return outcome DTOs
    /// as data — expected refusals (already-running, preflight blocker,
    /// launch failure, not-owned, not-running, project mismatch) ride
    /// the DTO for the Core service to map to frozen wire shapes, and
    /// only unexpected faults throw. Neither operation is behind the
    /// <b>Runtime Write Gate</b> (ADR 0012 scopes that gate to
    /// <c>runtime_write_tag</c>/<c>runtime_call_cicode</c> only).
    /// Implementations record session ownership of launched PIDs in
    /// adapter state so <see cref="StopRuntime"/> can terminate only a
    /// Runtime this server session started.</item>
    /// </list>
    /// </summary>
    public interface ICtApiRuntimeBridge
    {
        /// <summary>
        /// Current <b>Runtime</b> state as data (never an error):
        /// process-presence inventory plus a CtAPI probe-connect outcome
        /// when a process is present. <c>project_name</c> on the snapshot
        /// is null in production (ADR 0016: no accessor exists; not
        /// inferred).
        /// </summary>
        RuntimeStatusSnapshot GetStatus();

        /// <summary>
        /// Reads each named **Variable Tag** verbatim via
        /// <c>ctTagRead</c> on a fresh per-call connection (opened and
        /// closed on the adapter's dedicated MTA worker; see the adapter
        /// for the lifecycle rationale). Results are returned in request
        /// order with per-tag partial failures; whole-call failures throw
        /// as documented on the interface.
        /// </summary>
        IReadOnlyList<RuntimeTagReadResult> ReadTags(IReadOnlyList<string> tagNames);

        /// <summary>
        /// Writes one named **Variable Tag** via <c>ctTagWrite</c> on a fresh
        /// per-call connection (same lifecycle as <see cref="ReadTags"/>).
        /// <paramref name="value"/> is the caller's string forwarded
        /// <b>verbatim</b> — no numeric/bool coercion (callers pass
        /// <c>"0"</c>/<c>"1"</c>/<c>"3.14"</c>). Native-call failures ride
        /// the returned DTO (424 ⇒ <c>not_found</c> mapping by the caller;
        /// unproven for writes by the spike — designed for it, live
        /// confirmation is hardening #32); load/connect failures throw
        /// whole-call exactly like reads. Gate enforcement is the
        /// caller's contract (see the interface remarks): this method is
        /// only invoked after the **Runtime Write Gate** passed.
        /// </summary>
        RuntimeTagWriteResult WriteTag(string tagName, string value);

        /// <summary>
        /// Executes one Cicode function call via synchronous
        /// <c>ctCicode</c> (NULL overlapped, 4096-char result buffer) on
        /// a fresh per-call connection (same lifecycle as
        /// <see cref="ReadTags"/>). <paramref name="expression"/> is
        /// forwarded <b>verbatim</b> — per ADR 0016 <c>ctCicode</c> takes
        /// a single function-call string (e.g. <c>Version(0)</c>), not a
        /// general expression, and this seam never validates grammar:
        /// non-call-shaped input surfaces as a Citect error on the DTO.
        /// Citect-status failures ride the DTO as data; Win32
        /// transport/not-running gles ride it too and the caller maps them
        /// to whole-call errors; load/connect failures throw like reads.
        /// Gate enforcement is the caller's contract (see
        /// <see cref="WriteTag"/>).
        /// </summary>
        RuntimeCicodeCallResult CallCicode(string expression);

        /// <summary>
        /// Enumerates live **Alarms** over CtAPI (Issue #73, ADR-0024
        /// Phase-0 Spike Probe 1): <c>ctFindFirst(h, "Alarm", serverFilter)</c>
        /// + <c>ctFindNext</c> + <c>ctGetProperty(DBTYPE_STR)</c> for the
        /// Spike-verified `Alarm` fields, on a fresh per-call connection
        /// (same lifecycle as <see cref="ReadTags"/>). A null/empty filter
        /// returns all configured alarms (active and off alike). An empty
        /// result (status 347 on the first search) returns an empty list —
        /// it is NOT an error for alarm listing. Invalid filter (413) and
        /// invalid search (274) throw <c>validation_failed</c> with the raw
        /// gle/citect_status in details; load/connect/not-running failures
        /// throw exactly like <see cref="ReadTags"/>. Individual properties
        /// that fail to read (348) are skipped (null on the row). Client-side
        /// `state` filtering/counts are the Core service's job, not this
        /// seam's.
        /// </summary>
        IReadOnlyList<RuntimeAlarmRow> ListLiveAlarms(string serverFilter);

        /// <summary>
        /// Enumerates raw historical trend samples (Issue #73, ADR-0024
        /// Phase-0 Spike Probe 3): <c>ctFindFirst(h, trnQueryTableName, NULL)</c>
        /// with the 8-arg `TRNQUERY,&lt;endUnixUtc&gt;,&lt;endMs&gt;,&lt;periodSec&gt;,&lt;numSamples&gt;,&lt;tagRef&gt;,0,1`
        /// command in the table-name slot (built by the Core service,
        /// passed verbatim here), reading `DATETIME`/`MSECONDS`/`VALUE`/
        /// `QUALITY` via `ctGetProperty(DBTYPE_STR)`, on a fresh per-call
        /// connection. Rows arrive newest-first (vendor order is not
        /// trusted — the service sorts ascending). An empty lookup (347)
        /// throws <c>not_found</c> and a malformed search (274) throws
        /// <c>validation_failed</c>, both with the raw status in details;
        /// load/connect/not-running failures throw exactly like
        /// <see cref="ReadTags"/>. `ctFindNumRecords` is never used for
        /// trend searches (status 256 on this build, per the spike).
        /// </summary>
        IReadOnlyList<RuntimeTrendSampleRaw> QueryTrendSamples(string trnQueryTableName);

        /// <summary>
        /// <c>PrintWindow</c> capture of the **Runtime** Client window
        /// as a <see cref="PreviewCapture"/> with
        /// <c>capture_source="runtime_window"</c> (existing image
        /// transport contract). <paramref name="projectName"/> (null when
        /// the caller passed none) only narrows window-title matching;
        /// no project is ever switched and Studio/Builder windows are
        /// never captured. Throws <c>validation_failed</c>/
        /// <c>reason=runtime_not_running</c> when no qualifying Client
        /// window exists.
        /// </summary>
        PreviewCapture CaptureRuntimeScreenshot(string projectName);

        /// <summary>
        /// Starts a Citect <b>Runtime</b> for the requested **Project**
        /// (ticket #31): read-only <c>citect.ini</c> preflight first
        /// (never synthesizing Computer Setup sections), the
        /// <c>[CtEdit]RUN</c> mutation only on an explicit
        /// <c>switch_active_project:true</c> after a Snapshot Backup of
        /// <c>citect.ini</c>, refusal when any Runtime process is
        /// already running, then the documented
        /// <c>Citect32.exe -i"&lt;ini&gt;"</c> launch form (ADR 0016 Lane C:
        /// no documented project-name switch exists) with a bounded
        /// adapter-side poll for Runtime processes plus a CtAPI probe
        /// connect. Outcomes ride <see cref="RuntimeStartResult"/> as
        /// data; launched/session PIDs are recorded as owned by this
        /// bridge session on success — and on a lingering-process launch
        /// failure, so <see cref="StopRuntime"/> can clean up exactly
        /// those PIDs.
        /// </summary>
        RuntimeStartResult StartRuntime(RuntimeStartRequest request);

        /// <summary>
        /// Stops the **Runtime** this bridge session itself started
        /// (ticket #31): graceful main-window close of the owned PIDs
        /// first with a bounded wait, force-kill of owned PIDs only if
        /// hung, then ownership cleared once verified gone. A running
        /// Runtime this session did not start is refused as data
        /// (<see cref="RuntimeStopOutcome.NotOwned"/>) and never
        /// touched; <paramref name="projectName"/> (null = the owned
        /// session's Project) must match the owned session when given.
        /// </summary>
        RuntimeStopResult StopRuntime(string projectName);
    }
}
