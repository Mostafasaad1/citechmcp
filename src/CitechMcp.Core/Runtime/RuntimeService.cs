using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Runtime
{
    /// <summary>
    /// Core service behind the **Runtime** tools (ticket #29 read-only
    /// tools plus the ticket #30 gated writes), over the
    /// <see cref="ICtApiRuntimeBridge"/> seam (ADR 0012/0016). The
    /// service owns argument validation and the frozen wire shapes;
    /// the Server adapter owns CtAPI/Win32 mechanics on its MTA worker.
    ///
    /// Frozen shapes:
    /// <list type="bullet">
    /// <item><c>runtime_status</c> never errors — disconnected is data
    /// (<c>{running:false, connected:false, project_name:null,
    /// servers:[]}</c>). <c>project_name</c> is null unless positively
    /// known; production never infers it (ADR 0016: no CtAPI project
    /// accessor exists).</item>
    /// <item><c>runtime_read_tags</c> requires a non-empty
    /// <c>tag_names</c> array (missing/empty/blank entries fail
    /// <c>validation_failed</c> before any bridge contact) and returns
    /// ok=true with per-tag entries — success carries the verbatim
    /// <c>ctTagRead</c> string (never parsed/sanitised; spike garbage
    /// REAL strings surface as-is), failure carries
    /// <c>error:{code,message,gle,citect_status,reason?}</c> mapped by
    /// <see cref="RuntimeCtApiErrors"/> (424 ⇒ <c>not_found</c>). There
    /// is deliberately no <c>quality</c> field: <c>ctTagReadEx</c>'s
    /// item struct was not proven live by the spike, so quality is
    /// omitted rather than guessed. Whole-call not-running (connect
    /// gle 2/233) and load failures propagate from the bridge with
    /// their frozen codes.</item>
    /// <item><c>runtime_capture_screenshot</c> returns the capture via
    /// the existing image transport contract
    /// (<c>capture_source="runtime_window"</c>); not-running (no
    /// qualifying Client window) is <c>validation_failed</c> with
    /// <c>reason=runtime_not_running</c> from the bridge.</item>
    /// <item>Gated writes (ticket #30, spec story 23): the
    /// <b>Runtime Write Gate</b> is checked <b>first</b> in this service
    /// — before argument validation and before any bridge contact — via
    /// <see cref="ToolContext.RuntimeWritesAllowed"/> (parsed once from
    /// the <c>--allow-runtime-writes</c> startup flag; default false).
    /// Gate-closed calls fail <c>validation_failed</c> with
    /// <c>reason=runtime_writes_disabled</c> naming the flag, with zero
    /// bridge/native calls; every gated attempt (refused or executed) is
    /// logged through <see cref="ToolContext.Logger"/> only (never
    /// stdout), with expression heads truncated to 200 chars.
    /// <c>runtime_write_tag</c> forwards its string
    /// <c>value</c> verbatim to <c>ctTagWrite</c> (no coercion) and
    /// returns <c>{tag_name, value_written, project_name}</c> on success;
    /// native failures map via <see cref="RuntimeCtApiErrors"/> (424 ⇒
    /// <c>not_found</c>). <c>runtime_call_cicode</c> forwards its
    /// expression verbatim to synchronous <c>ctCicode</c> (4096-char
    /// result buffer): Citect-status failures are data
    /// (<c>success:false</c> on an ok result), Win32 transport /
    /// not-running / load failures are whole-call errors mirroring the
    /// read lane.</item>
    /// <item>Lifecycle (ticket #31, spec stories 20/21): <c>runtime_start</c>
    /// and <c>runtime_stop</c> are <b>not</b> behind the Runtime Write Gate
    /// (ADR 0012 scopes that gate to write/Cicode only). Start resolves the
    /// Project (else <c>not_found</c>) and delegates ini preflight/switch,
    /// the documented <c>Citect32.exe -i"&lt;ini&gt;"</c> launch form (ADR 0016
    /// Lane C: no documented Project switch exists), polling, and session
    /// ownership to the bridge; this service owns only argument validation
    /// and the frozen wire mapping of the outcome DTOs (already-running,
    /// preflight blocker, ini-switch failure, launch failure, not-owned,
    /// not-running, and Project mismatch are all
    /// <c>validation_failed</c> with frozen <c>reason</c> details, except
    /// Project-not-found which is <c>not_found</c>). Stop terminates only
    /// PIDs this server session started and refuses a user-launched
    /// Runtime with an actionable manual-stop message.</item>
    /// </list>
    /// <c>project_name</c> on read/screenshot/write/call is accepted for
    /// symmetry only: when provided it must be a single path segment;
    /// the Runtime tools never switch projects (CtAPI has no such lever
    /// in this slice — for screenshots it only narrows window-title
    /// matching in the adapter).
    /// </summary>
    public sealed class RuntimeService
    {
        /// <summary>Frozen <c>reason</c> detail for whole-call not-running failures (spec story 25).</summary>
        public const string ReasonRuntimeNotRunning = "runtime_not_running";

        /// <summary>Frozen <c>reason</c> detail for Runtime Write Gate refusals (ticket #30, ADR 0012).</summary>
        public const string ReasonRuntimeWritesDisabled = "runtime_writes_disabled";

        /// <summary>Frozen <c>reason</c> detail for mid-call Win32 transport failures on gated calls (ticket #30).</summary>
        public const string ReasonCtapiTransportFailed = "ctapi_transport_failed";

        /// <summary>Frozen <c>reason</c> detail for <c>runtime_start</c> refusals when a Runtime is already running (ticket #31).</summary>
        public const string ReasonRuntimeAlreadyRunning = "runtime_already_running";

        /// <summary>Frozen <c>reason</c> detail for <c>runtime_start</c> read-only preflight blockers (ticket #31).</summary>
        public const string ReasonRuntimePreflightFailed = "runtime_preflight_failed";

        /// <summary>Frozen <c>reason</c> detail for <c>runtime_start</c> ini-switch failures after backup (ticket #31).</summary>
        public const string ReasonRuntimeIniSwitchFailed = "runtime_ini_switch_failed";

        /// <summary>Frozen <c>reason</c> detail for <c>runtime_start</c> launch attempts that produced no connectable Runtime (ticket #31).</summary>
        public const string ReasonRuntimeStartFailed = "runtime_start_failed";

        /// <summary>Frozen <c>reason</c> detail for <c>runtime_stop</c> refusals on a Runtime this session did not start (ticket #31).</summary>
        public const string ReasonRuntimeNotOwned = "runtime_not_owned";

        /// <summary>Frozen <c>reason</c> detail for <c>runtime_stop</c> failures to terminate an owned Runtime (ticket #31).</summary>
        public const string ReasonRuntimeStopFailed = "runtime_stop_failed";

        /// <summary>Frozen <c>reason</c> detail for <c>runtime_stop</c> Project mismatches against the owned session (ticket #31).</summary>
        public const string ReasonRuntimeProjectMismatch = "runtime_project_mismatch";

        /// <summary>The startup flag that opens the <b>Runtime Write Gate</b> (named in every refusal).</summary>
        public const string AllowRuntimeWritesFlag = "--allow-runtime-writes";

        private const int LogExpressionHeadChars = 200;

        private readonly ToolContext _context;

        public RuntimeService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // runtime_status (story 19) — data, never an error
        // ------------------------------------------------------------------

        /// <summary>
        /// Reports running/project/connection state as data. Even a
        /// missing bridge or a bridge-side failure degrades to
        /// not-running data plus a warning — this tool never returns
        /// the failure envelope.
        /// </summary>
        public ToolResult RuntimeStatus(IReadOnlyDictionary<string, object> arguments)
        {
            // Optional and validated for symmetry only; the bridge
            // snapshot is authoritative (no project switching).
            ReadOptionalProjectName(arguments);

            var warnings = new List<string>();
            RuntimeStatusSnapshot snapshot;
            ICtApiRuntimeBridge bridge = _context != null ? _context.RuntimeBridge : null;
            if (bridge == null)
            {
                warnings.Add("Runtime bridge is not configured; reporting not-running state as data.");
                snapshot = new RuntimeStatusSnapshot
                {
                    Running = false,
                    Connected = false,
                    ProjectName = null,
                    Servers = new List<RuntimeServerProcess>()
                };
            }
            else
            {
                try
                {
                    snapshot = bridge.GetStatus();
                }
                catch (Exception ex)
                {
                    // runtime_status never errors (spec story 19): any
                    // bridge failure is reported as data + warning.
                    warnings.Add("Runtime status probe failed: " + ex.Message);
                    snapshot = null;
                }
            }

            if (snapshot == null)
            {
                snapshot = new RuntimeStatusSnapshot
                {
                    Running = false,
                    Connected = false,
                    ProjectName = null,
                    Servers = new List<RuntimeServerProcess>()
                };
            }

            var servers = new List<object>();
            if (snapshot.Servers != null)
            {
                foreach (RuntimeServerProcess server in snapshot.Servers)
                {
                    if (server == null)
                    {
                        continue;
                    }

                    servers.Add(new Dictionary<string, object>
                    {
                        { "process_name", server.ProcessName },
                        { "pid", server.ProcessId },
                        { "window_title", server.WindowTitle }
                    });
                }
            }

            var data = new Dictionary<string, object>
            {
                { "running", snapshot.Running },
                { "project_name", snapshot.ProjectName },
                { "connected", snapshot.Connected },
                { "servers", servers },
                { "ctapi_load_error", snapshot.LoadError },
                { "last_error_gle", snapshot.LastError.HasValue ? (object)snapshot.LastError.Value : null }
            };
            return ToolResult.Success(data, warnings);
        }

        // ------------------------------------------------------------------
        // runtime_read_tags (story 22) — per-tag partials, verbatim values
        // ------------------------------------------------------------------

        /// <summary>
        /// Reads each explicitly named tag through the bridge and returns
        /// per-tag partial results (overall ok=true). Argument problems
        /// (missing/empty <c>tag_names</c>, blank entries, non-single-segment
        /// <c>project_name</c>) fail <c>validation_failed</c> before any
        /// bridge contact; whole-call bridge failures (not-running,
        /// load failure) propagate with their frozen codes.
        /// </summary>
        public ToolResult RuntimeReadTags(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = ReadOptionalProjectName(arguments);
            List<string> tagNames = ReadTagNames(arguments);

            ICtApiRuntimeBridge bridge = RequireBridge();
            IReadOnlyList<RuntimeTagReadResult> results = bridge.ReadTags(tagNames);

            var tags = new List<object>();
            int succeeded = 0;
            int failed = 0;
            if (results != null)
            {
                foreach (RuntimeTagReadResult result in results)
                {
                    if (result == null)
                    {
                        continue;
                    }

                    if (result.Success)
                    {
                        succeeded++;
                        tags.Add(new Dictionary<string, object>
                        {
                            { "name", result.Name },
                            { "ok", true },
                            // Verbatim engine string — never parsed,
                            // scaled, or sanitised (ADR 0016 Lane D).
                            { "value", result.Value },
                            { "error", null }
                        });
                    }
                    else
                    {
                        failed++;
                        tags.Add(new Dictionary<string, object>
                        {
                            { "name", result.Name },
                            { "ok", false },
                            { "value", null },
                            { "error", PerTagError(result) }
                        });
                    }
                }
            }

            var data = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "tags", tags },
                { "tag_count", tags.Count },
                { "succeeded_count", succeeded },
                { "failed_count", failed }
            };
            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // runtime_write_tag / runtime_call_cicode (story 23) — gated writes
        // ------------------------------------------------------------------

        /// <summary>
        /// Writes exactly one **Variable Tag** through the bridge. The
        /// <b>Runtime Write Gate</b> is checked first (before validation
        /// and any bridge contact): gate-closed ⇒
        /// <c>validation_failed</c>/<c>reason=runtime_writes_disabled</c>
        /// naming <c>--allow-runtime-writes</c>. Gate-open argument
        /// problems (missing/non-string <c>tag_name</c>/<c>value</c>,
        /// blank tag, non-single-segment <c>project_name</c>) fail
        /// <c>validation_failed</c> before bridge contact. <c>value</c>
        /// is a string forwarded verbatim to <c>ctTagWrite</c> — no
        /// numeric/bool coercion (non-string values are rejected) — and
        /// echoed back as <c>value_written</c>. Native failures map via
        /// <see cref="RuntimeCtApiErrors.PerTagErrorCode"/> (424 ⇒
        /// <c>not_found</c> with gle/citect_status details; Win32 2/233
        /// ⇒ <c>validation_failed</c>/<c>reason=runtime_not_running</c>);
        /// load/connect bridge failures propagate mirroring reads.
        /// Every attempt is logged (refused ⇒ Warning; executed ⇒
        /// Info on success, Warning on failure).
        /// </summary>
        public ToolResult RuntimeWriteTag(IReadOnlyDictionary<string, object> arguments)
        {
            // GATE FIRST (ticket #30): before validation, before bridge.
            string peekedTag = PeekStringArgument(arguments, "tag_name");
            RequireRuntimeWritesAllowed(
                "runtime_write_tag",
                "tag '" + (peekedTag ?? "(missing)") + "'");

            string projectName = ReadOptionalProjectName(arguments);
            string tagName = ReadRequiredVerbatimString(arguments, "tag_name", false,
                "Argument 'tag_name' is required and must be a non-empty string.");
            string value = ReadRequiredVerbatimString(arguments, "value", true,
                "Argument 'value' is required and must be a string forwarded verbatim to ctTagWrite "
                + "(no numeric/bool coercion — pass e.g. \"0\", \"1\", \"3.14\").");

            ICtApiRuntimeBridge bridge = RequireBridge();
            RuntimeTagWriteResult result;
            try
            {
                result = bridge.WriteTag(tagName, value);
            }
            catch (Exception ex)
            {
                LogWarning("runtime_write_tag executed: tag '" + tagName
                    + "' failed (outcome=error): " + ex.Message);
                throw;
            }

            if (result == null)
            {
                string message = "Runtime bridge returned no result for runtime_write_tag.";
                LogWarning("runtime_write_tag executed: tag '" + tagName
                    + "' failed (outcome=error): " + message);
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    message,
                    new Dictionary<string, object> { { "tag_name", tagName }, { "project_name", projectName } });
            }

            if (!result.Success)
            {
                uint gle = result.Gle.HasValue ? result.Gle.Value : 0;
                ToolErrorCode code = result.Gle.HasValue
                    ? RuntimeCtApiErrors.PerTagErrorCode(gle)
                    : ToolErrorCode.InternalError;

                var details = new Dictionary<string, object>
                {
                    { "tag_name", tagName },
                    { "project_name", projectName },
                    { "gle", result.Gle.HasValue ? (object)gle : null },
                    { "citect_status", result.CitectStatus.HasValue ? (object)result.CitectStatus.Value : null }
                };
                if (result.Gle.HasValue && RuntimeCtApiErrors.IsNotRunningGle(gle))
                {
                    details["reason"] = ReasonRuntimeNotRunning;
                }

                string message = !string.IsNullOrEmpty(result.ErrorMessage)
                    ? result.ErrorMessage
                    : "ctTagWrite failed for tag '" + tagName + "' (gle=" + gle + ").";
                LogWarning("runtime_write_tag executed: tag '" + tagName
                    + "' failed (outcome=failed, gle=" + gle
                    + ", citect_status=" + StatusText(result.CitectStatus) + ").");
                throw new ToolException(code, message, details);
            }

            LogInfo("runtime_write_tag executed: tag '" + tagName + "' (outcome=success).");
            var data = new Dictionary<string, object>
            {
                { "tag_name", tagName },
                { "value_written", value },
                { "project_name", projectName }
            };
            return ToolResult.Success(data);
        }

        /// <summary>
        /// Executes one verbatim Cicode function-call string through the
        /// bridge. The <b>Runtime Write Gate</b> is checked first
        /// identically to <see cref="RuntimeWriteTag"/>. Gate-open,
        /// <c>expression</c> must be a non-empty string and is forwarded
        /// <b>verbatim</b> to <c>ctCicode</c> (no trimming, no grammar
        /// validation — function-call-shaped input per ADR 0016;
        /// non-call strings surface as Citect errors). Result data is
        /// <c>{expression, project_name, success, return_value, result}</c>
        /// plus <c>gle</c>/<c>citect_status</c> when the call failed as
        /// data (Citect-status failure, e.g. unknown function ⇒ tool
        /// ok=true with <c>success:false</c>). Win32 transport gle
        /// (2/233 ⇒ <c>validation_failed</c>/<c>reason=runtime_not_running</c>;
        /// other Win32 ⇒ <c>internal_error</c>) and load/connect bridge
        /// failures are whole-call errors mirroring reads. Every attempt
        /// is logged with the expression head truncated to 200 chars.
        /// </summary>
        public ToolResult RuntimeCallCicode(IReadOnlyDictionary<string, object> arguments)
        {
            // GATE FIRST (ticket #30): before validation, before bridge.
            string peekedExpression = PeekStringArgument(arguments, "expression");
            RequireRuntimeWritesAllowed(
                "runtime_call_cicode",
                "expression '" + TruncateForLog(peekedExpression, LogExpressionHeadChars) + "'");

            string projectName = ReadOptionalProjectName(arguments);
            string expression = ReadRequiredVerbatimString(arguments, "expression", false,
                "Argument 'expression' is required and must be a non-empty string.");

            ICtApiRuntimeBridge bridge = RequireBridge();
            RuntimeCicodeCallResult result;
            try
            {
                result = bridge.CallCicode(expression);
            }
            catch (Exception ex)
            {
                LogWarning("runtime_call_cicode executed: expression '" + TruncateForLog(expression, LogExpressionHeadChars)
                    + "' failed (outcome=error): " + ex.Message);
                throw;
            }

            if (result == null)
            {
                string message = "Runtime bridge returned no result for runtime_call_cicode.";
                LogWarning("runtime_call_cicode executed: expression '" + TruncateForLog(expression, LogExpressionHeadChars)
                    + "' failed (outcome=error): " + message);
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    message,
                    new Dictionary<string, object> { { "expression", expression }, { "project_name", projectName } });
            }

            // Win32 transport / not-running: whole-call error, mirroring reads.
            if (!result.Success
                && result.Gle.HasValue
                && result.Gle.Value != 0
                && !RuntimeCtApiErrors.IsCitectError(result.Gle.Value))
            {
                uint gle = result.Gle.Value;
                bool notRunning = RuntimeCtApiErrors.IsNotRunningGle(gle);
                var details = new Dictionary<string, object>
                {
                    { "expression", expression },
                    { "project_name", projectName },
                    { "gle", gle },
                    { "citect_status", result.CitectStatus.HasValue ? (object)result.CitectStatus.Value : null },
                    { "reason", notRunning ? ReasonRuntimeNotRunning : ReasonCtapiTransportFailed }
                };
                string message = !string.IsNullOrEmpty(result.ErrorMessage)
                    ? result.ErrorMessage
                    : "ctCicode failed (gle=" + gle + ").";
                LogWarning("runtime_call_cicode executed: expression '" + TruncateForLog(expression, LogExpressionHeadChars)
                    + "' failed (outcome=failed, gle=" + gle
                    + ", citect_status=" + StatusText(result.CitectStatus) + ").");
                throw new ToolException(
                    notRunning ? ToolErrorCode.ValidationFailed : ToolErrorCode.InternalError,
                    message,
                    details);
            }

            var data = new Dictionary<string, object>
            {
                { "expression", expression },
                { "project_name", projectName },
                { "success", result.Success },
                { "return_value", result.ReturnValue },
                { "result", result.Result ?? string.Empty }
            };

            if (result.Success)
            {
                LogInfo("runtime_call_cicode executed: expression '" + TruncateForLog(expression, LogExpressionHeadChars)
                    + "' (outcome=success, return_value=" + result.ReturnValue + ").");
            }
            else
            {
                // Citect-status failure (or FALSE with gle 0) is data, not
                // a tool error: function errors ride the ok envelope.
                data["gle"] = result.Gle.HasValue ? (object)result.Gle.Value : null;
                data["citect_status"] = result.CitectStatus.HasValue ? (object)result.CitectStatus.Value : null;
                LogWarning("runtime_call_cicode executed: expression '" + TruncateForLog(expression, LogExpressionHeadChars)
                    + "' failed-as-data (outcome=failed, gle=" + (result.Gle.HasValue ? result.Gle.Value.ToString() : "null")
                    + ", citect_status=" + StatusText(result.CitectStatus) + ").");
            }

            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // runtime_list_alarms / runtime_alarm_action / runtime_query_trends
        // (Issue #73, ADR-0024 Phase-0 Spike Addendum — locked contracts)
        // ------------------------------------------------------------------

        /// <summary>
        /// Enumerates live **Alarms** (read-only — no Write Gate needed).
        /// Server-side CtAPI filter is built from <c>cluster</c>/<c>category</c>/
        /// <c>tag</c>/<c>name_pattern</c> in that order
        /// (<c>CLUSTER=..;CATEGORY=..;TAG=..;NAME=..</c> grammar; values
        /// containing <c>;</c>, <c>=</c>, quotes, or control chars are
        /// rejected before any bridge contact to prevent filter injection).
        /// The <c>state</c> filter is client-side: <c>all</c> (default),
        /// <c>active</c> (STATE non-empty and != "OFF"), <c>off</c>, <c>on</c>,
        /// <c>disabled</c> (STATENUMERIC &amp; 0x200), <c>unacknowledged</c>
        /// (active, not disabled, and not acknowledged per the decode below).
        /// <c>limit</c> defaults to 200 and clamps to 1000 (negative fails
        /// validation). Counts are computed over the matched (post-filter,
        /// pre-limit) set; <c>truncated</c> reports limit clipping. An empty
        /// result (Citect status 347) is empty data, not an error.
        /// Acknowledged decode (documented heuristic, raw value always
        /// exposed): across all live-observed STATENUMERIC values from the
        /// Phase-0 spike and #75 hardening (unacked: 161=0xA1, 417=0x1A1,
        /// 430=0x1AE; acked: 209=0xD1, 177=0xB1), bit 4 (0x10) is clear
        /// when unacknowledged and set when acknowledged. Acked is therefore
        /// derived as <c>(STATENUMERIC &amp; 0x10) != 0</c>, null when
        /// STATENUMERIC is missing/unparseable. All other bits stay opaque.
        /// </summary>
        public ToolResult RuntimeListAlarms(IReadOnlyDictionary<string, object> arguments)
        {
            string state = ReadAlarmStateFilter(arguments);
            int limitRaw = TopologyToolArguments.GetInt(arguments, "limit", 200);
            if (limitRaw < 0)
            {
                throw AlarmValidation(
                    "Argument 'limit' must not be negative.",
                    "limit");
            }

            int effectiveLimit = Math.Min(limitRaw, 1000);
            string cluster = ReadOptionalFilterString(arguments, "cluster");
            string tag = ReadOptionalFilterString(arguments, "tag");
            string namePattern = ReadOptionalFilterString(arguments, "name_pattern");
            int? category = ReadOptionalCategory(arguments);

            string serverFilter = BuildAlarmServerFilter(cluster, category, tag, namePattern);
            ICtApiRuntimeBridge bridge = RequireBridge();
            IReadOnlyList<RuntimeAlarmRow> rows = bridge.ListLiveAlarms(serverFilter);

            var matched = new List<RuntimeAlarmRow>();
            if (rows != null)
            {
                foreach (RuntimeAlarmRow row in rows)
                {
                    if (row != null && MatchesAlarmState(row, state))
                    {
                        matched.Add(row);
                    }
                }
            }

            int active = 0;
            int unacknowledged = 0;
            int disabled = 0;
            foreach (RuntimeAlarmRow row in matched)
            {
                bool isActive = IsAlarmActive(row);
                bool isDisabled = IsAlarmDisabled(row);
                bool? acknowledged = AlarmAcknowledged(row);
                if (isActive)
                {
                    active++;
                }

                if (isDisabled)
                {
                    disabled++;
                }

                if (isActive && !isDisabled && acknowledged.HasValue && !acknowledged.Value)
                {
                    unacknowledged++;
                }
            }

            var alarms = new List<object>();
            foreach (RuntimeAlarmRow row in matched)
            {
                if (alarms.Count >= effectiveLimit)
                {
                    break;
                }

                alarms.Add(AlarmWire(row));
            }

            var data = new Dictionary<string, object>
            {
                { "alarms", alarms },
                {
                    "counts", new Dictionary<string, object>
                    {
                        { "total", matched.Count },
                        { "returned", alarms.Count },
                        { "active", active },
                        { "unacknowledged", unacknowledged },
                        { "disabled", disabled }
                    }
                },
                { "truncated", matched.Count > effectiveLimit },
                { "limit", effectiveLimit },
                { "state", state }
            };
            return ToolResult.Success(data);
        }

        /// <summary>
        /// Executes one operator alarm action (gated — the <b>Runtime Write
        /// Gate</b> is checked first, before validation and with zero bridge
        /// contact, exactly like <see cref="RuntimeWriteTag"/>). Actions use
        /// the spike-locked Tag forms ONLY: <c>AlarmAckTag(tag, cluster)</c>,
        /// <c>AlarmDisableTag(tag, cluster)</c> (4-arg with end-time/comment
        /// when either is supplied), <c>AlarmEnableTag(tag, cluster)</c>.
        /// Spike success rule: <c>ctCicode</c> return != 0 AND the result
        /// string trims to <c>"0"</c>; a non-zero numeric result (403/274)
        /// is a Citect error even when ret/gle look successful. Single-tag
        /// actions read the alarm back via <c>TAG=</c> before AND after (the
        /// before-lookup catches unknown tags, which Citect silently acks
        /// with "0", as <c>not_found</c> before any Cicode executes).
        /// <c>ack_category</c>/<c>ack_all</c> enumerate active, non-disabled
        /// alarms and ack per-tag (AN/list forms return 274 standalone and
        /// are never used), collecting per-tag results as data.
        /// </summary>
        public ToolResult RuntimeAlarmAction(IReadOnlyDictionary<string, object> arguments)
        {
            // GATE FIRST (ticket #30 pattern): before validation, before bridge.
            string peekedSubject = PeekStringArgument(arguments, "tag")
                ?? PeekStringArgument(arguments, "alarm_name")
                ?? PeekStringArgument(arguments, "action");
            RequireRuntimeWritesAllowed(
                "runtime_alarm_action",
                "action '" + (peekedSubject ?? "(missing)") + "'");

            string actionRaw = TopologyToolArguments.OptionalString(arguments, "action");
            if (string.IsNullOrWhiteSpace(actionRaw))
            {
                throw AlarmValidation("Argument 'action' is required.", "action");
            }

            string action = actionRaw.Trim().ToLowerInvariant();
            if (action != "ack" && action != "disable" && action != "enable"
                && action != "ack_category" && action != "ack_all")
            {
                throw AlarmValidation(
                    "Argument 'action' must be one of ack, disable, enable, ack_category, ack_all.",
                    "action");
            }

            string cluster = ReadOptionalFilterString(arguments, "cluster");
            string tag = ReadOptionalFilterString(arguments, "tag");
            string alarmName = ReadOptionalFilterString(arguments, "alarm_name");
            string comment = ReadOptionalComment(arguments);
            long endTimeEpoch = ReadOptionalLong(arguments, "end_time_epoch", 0);
            if (endTimeEpoch < 0)
            {
                throw AlarmValidation("Argument 'end_time_epoch' must not be negative.", "end_time_epoch");
            }

            int? category = ReadOptionalCategory(arguments);
            bool all = TopologyToolArguments.GetBool(arguments, "all", false);

            ICtApiRuntimeBridge bridge = RequireBridge();

            if (action == "ack_category")
            {
                if (!category.HasValue)
                {
                    throw AlarmValidation("Argument 'category' is required for action 'ack_category'.", "category");
                }

                string filter = BuildAlarmServerFilter(cluster, category, null, null);
                return AlarmFanOut(bridge, action, filter, category, cluster, null);
            }

            if (action == "ack_all")
            {
                if (!all)
                {
                    throw AlarmValidation(
                        "Argument 'all' must be true to confirm action 'ack_all'.",
                        "all");
                }

                string filter = BuildAlarmServerFilter(cluster, null, null, null);
                return AlarmFanOut(bridge, action, filter, null, cluster, true);
            }

            // Single-tag actions: resolve, look up (before), execute, look up (after).
            string targetTag;
            if (!string.IsNullOrWhiteSpace(tag))
            {
                targetTag = tag;
            }
            else if (!string.IsNullOrWhiteSpace(alarmName))
            {
                IReadOnlyList<RuntimeAlarmRow> named = bridge.ListLiveAlarms("NAME=" + alarmName);
                RuntimeAlarmRow resolved = FirstRow(named);
                if (resolved == null)
                {
                    throw AlarmNotFound(action, null, alarmName);
                }

                if (string.IsNullOrWhiteSpace(resolved.Tag))
                {
                    throw AlarmValidation(
                        "Argument 'alarm_name' resolved to an alarm row without a TAG.",
                        "alarm_name");
                }

                targetTag = resolved.Tag.Trim();
            }
            else
            {
                throw AlarmValidation(
                    "Argument 'tag' (or 'alarm_name') is required for action '" + action + "'.",
                    "tag");
            }

            RejectInjectionChars(targetTag, "tag", true);
            string effectiveCluster = cluster ?? string.Empty;

            IReadOnlyList<RuntimeAlarmRow> beforeRows = bridge.ListLiveAlarms("TAG=" + targetTag);
            RuntimeAlarmRow before = FirstRow(beforeRows);
            if (before == null)
            {
                throw AlarmNotFound(action, targetTag, null);
            }

            string expression;
            if (action == "ack")
            {
                expression = AlarmTagExpression("AlarmAckTag", targetTag, effectiveCluster, false, 0, null);
            }
            else if (action == "enable")
            {
                expression = AlarmTagExpression("AlarmEnableTag", targetTag, effectiveCluster, false, 0, null);
            }
            else
            {
                bool fourArg = comment != null || endTimeEpoch != 0;
                expression = AlarmTagExpression("AlarmDisableTag", targetTag, effectiveCluster, fourArg, endTimeEpoch, comment);
            }

            var baseDetails = new Dictionary<string, object>
            {
                { "action", action },
                { "tag", targetTag },
                { "cluster", effectiveCluster }
            };
            RuntimeCicodeCallResult call = ExecuteAlarmCicodeChecked(bridge, expression, baseDetails);

            IReadOnlyList<RuntimeAlarmRow> afterRows = bridge.ListLiveAlarms("TAG=" + targetTag);
            RuntimeAlarmRow after = FirstRow(afterRows);

            LogInfo("runtime_alarm_action executed: action '" + action + "' tag '" + targetTag
                + "' cluster '" + effectiveCluster + "' (outcome=success).");
            var data = new Dictionary<string, object>
            {
                { "action", action },
                { "tag", targetTag },
                { "cluster", effectiveCluster },
                { "success", true },
                { "expression", expression },
                { "cicode_result", call.Result != null ? call.Result.Trim() : string.Empty },
                { "return_value", call.ReturnValue },
                { "state_numeric_before", StateNumericBoxed(before) },
                { "state_numeric_after", StateNumericBoxed(after) },
                { "disabled", after != null && IsAlarmDisabled(after) },
                { "acknowledged", AlarmAcknowledgedBoxed(after) },
                { "alarm_before", AlarmWireOrNull(before) },
                { "alarm_after", AlarmWireOrNull(after) }
            };
            return ToolResult.Success(data);
        }

        /// <summary>
        /// Queries archived historical trend samples (read-only — no Write
        /// Gate needed). Builds the spike-locked 8-arg command
        /// <c>TRNQUERY,&lt;endUnixUtc&gt;,&lt;endMs&gt;,&lt;periodSec&gt;,&lt;numSamples&gt;,&lt;tagRef&gt;,0,1</c>
        /// (tagRef is <c>cluster.trend_name</c> when a cluster is given),
        /// where <c>numSamples = Min(max_samples+2, Ceil(duration/period)+2)</c>.
        /// Window: explicit ISO-8601 UTC <c>start_time</c>/<c>end_time</c>, or
        /// <c>duration_seconds</c> (default 60, bounded 1..86400) ending at
        /// <c>end_time</c>/now; <c>sample_period_seconds</c> default 2 bounded
        /// 1..3600; <c>max_samples</c> default 200 clamped to 2000. Samples
        /// are sorted ascending client-side (Citect returns newest-first),
        /// clipped to the window and to the latest <c>max_samples</c>.
        /// QUALITY decode: value_type = quality &amp; 0xF, value_quality =
        /// (quality &gt;&gt; 4) &amp; 0xF; a sample is valid when value_type != 0
        /// (None rows are marked <c>valid:false</c>) and its VALUE parses —
        /// summary statistics (<c>count</c>/<c>valid_count</c>/<c>min</c>/
        /// <c>max</c>/<c>avg</c>/<c>first_value</c>/<c>last_value</c>/<c>changed</c>)
        /// are computed over the valid numeric samples in the returned set.
        /// </summary>
        public ToolResult RuntimeQueryTrends(IReadOnlyDictionary<string, object> arguments)
        {
            string trendName = TopologyToolArguments.OptionalString(arguments, "trend_name");
            if (string.IsNullOrWhiteSpace(trendName))
            {
                throw AlarmValidation("Argument 'trend_name' is required.", "trend_name");
            }

            RejectTrendNameChars(trendName.Trim(), "trend_name");
            string cluster = TopologyToolArguments.OptionalString(arguments, "cluster");
            if (!string.IsNullOrWhiteSpace(cluster))
            {
                RejectTrendNameChars(cluster.Trim(), "cluster");
            }
            else
            {
                cluster = null;
            }

            int period = TopologyToolArguments.GetInt(arguments, "sample_period_seconds", 2);
            if (period < 1 || period > 3600)
            {
                throw AlarmValidation(
                    "Argument 'sample_period_seconds' must be between 1 and 3600.",
                    "sample_period_seconds");
            }

            int maxSamplesRaw = TopologyToolArguments.GetInt(arguments, "max_samples", 200);
            if (maxSamplesRaw < 1)
            {
                throw AlarmValidation("Argument 'max_samples' must be at least 1.", "max_samples");
            }

            int maxSamples = Math.Min(maxSamplesRaw, 2000);

            int durationSeconds = TopologyToolArguments.GetInt(arguments, "duration_seconds", 60);
            if (durationSeconds < 1 || durationSeconds > 86400)
            {
                throw AlarmValidation(
                    "Argument 'duration_seconds' must be between 1 and 86400.",
                    "duration_seconds");
            }

            DateTimeOffset? start = ReadOptionalUtc(arguments, "start_time");
            DateTimeOffset? end = ReadOptionalUtc(arguments, "end_time");
            DateTimeOffset startUtc;
            DateTimeOffset endUtc;
            if (start.HasValue && end.HasValue)
            {
                startUtc = start.Value;
                endUtc = end.Value;
                if (endUtc <= startUtc)
                {
                    throw AlarmValidation(
                        "Arguments 'start_time'/'end_time' must span a positive window (end_time after start_time).",
                        "end_time");
                }

                if ((endUtc - startUtc).TotalSeconds > 86400)
                {
                    throw AlarmValidation(
                        "Arguments 'start_time'/'end_time' span must not exceed 86400 seconds.",
                        "end_time");
                }
            }
            else if (start.HasValue)
            {
                startUtc = start.Value;
                endUtc = startUtc.AddSeconds(durationSeconds);
            }
            else if (end.HasValue)
            {
                endUtc = end.Value;
                startUtc = endUtc.AddSeconds(-durationSeconds);
            }
            else
            {
                endUtc = TruncateToMilliseconds(DateTimeOffset.UtcNow);
                startUtc = endUtc.AddSeconds(-durationSeconds);
            }

            double spanSeconds = (endUtc - startUtc).TotalSeconds;
            int numSamples = (int)Math.Min(
                (double)(maxSamples + 2),
                Math.Ceiling(spanSeconds / period) + 2);
            if (numSamples < 2)
            {
                numSamples = 2;
            }

            long endUnix = (long)Math.Floor((endUtc - TrendEpoch).TotalSeconds);
            if (endUnix < 0)
            {
                throw AlarmValidation(
                    "Argument 'end_time' must be on or after 1970-01-01T00:00:00Z.",
                    "end_time");
            }

            int endMs = endUtc.Millisecond;
            string tagRef = cluster != null ? cluster + "." + trendName.Trim() : trendName.Trim();
            string tableName = string.Format(
                CultureInfo.InvariantCulture,
                "TRNQUERY,{0},{1},{2},{3},{4},0,1",
                endUnix, endMs, period, numSamples, tagRef);

            ICtApiRuntimeBridge bridge = RequireBridge();
            IReadOnlyList<RuntimeTrendSampleRaw> rawRows = bridge.QueryTrendSamples(tableName);

            var points = new List<TrendSamplePoint>();
            if (rawRows != null)
            {
                foreach (RuntimeTrendSampleRaw raw in rawRows)
                {
                    TrendSamplePoint point = ParseTrendPoint(raw);
                    if (point != null)
                    {
                        points.Add(point);
                    }
                }
            }

            points.Sort(delegate(TrendSamplePoint left, TrendSamplePoint right)
            {
                return left.Timestamp.CompareTo(right.Timestamp);
            });

            var clipped = new List<TrendSamplePoint>();
            foreach (TrendSamplePoint point in points)
            {
                if (point.Timestamp >= startUtc && point.Timestamp <= endUtc)
                {
                    clipped.Add(point);
                }
            }

            if (clipped.Count > maxSamples)
            {
                clipped.RemoveRange(0, clipped.Count - maxSamples);
            }

            var samples = new List<object>();
            int validCount = 0;
            double? min = null;
            double? max = null;
            double sum = 0;
            double? first = null;
            double? last = null;
            foreach (TrendSamplePoint point in clipped)
            {
                samples.Add(new Dictionary<string, object>
                {
                    { "timestamp", FormatUtc(point.Timestamp) },
                    { "value", point.Value.HasValue ? (object)point.Value.Value : null },
                    { "valid", point.Valid },
                    { "quality", point.Quality },
                    { "value_type", point.ValueType },
                    { "value_quality", point.ValueQuality },
                    { "last_value_quality", point.LastValueQuality },
                    { "partial", point.Partial }
                });

                if (point.Valid && point.Value.HasValue)
                {
                    validCount++;
                    double value = point.Value.Value;
                    if (!min.HasValue || value < min.Value) min = value;
                    if (!max.HasValue || value > max.Value) max = value;
                    if (!first.HasValue) first = value;
                    last = value;
                    sum += value;
                }
            }

            var statistics = new Dictionary<string, object>
            {
                { "count", clipped.Count },
                { "valid_count", validCount },
                { "min", min.HasValue ? (object)min.Value : null },
                { "max", max.HasValue ? (object)max.Value : null },
                { "avg", validCount > 0 ? (object)(sum / validCount) : null },
                { "first_value", first.HasValue ? (object)first.Value : null },
                { "last_value", last.HasValue ? (object)last.Value : null },
                { "changed", validCount >= 2 && min.HasValue && max.HasValue && min.Value != max.Value }
            };

            var data = new Dictionary<string, object>
            {
                { "trend_name", trendName.Trim() },
                { "cluster", cluster },
                { "tag_ref", tagRef },
                { "start_time", FormatUtc(startUtc) },
                { "end_time", FormatUtc(endUtc) },
                { "sample_period_seconds", period },
                { "max_samples", maxSamples },
                { "samples", samples },
                { "statistics", statistics }
            };
            return ToolResult.Success(data);
        }

        private ToolResult AlarmFanOut(
            ICtApiRuntimeBridge bridge, string action, string serverFilter,
            int? category, string cluster, bool? all)
        {
            IReadOnlyList<RuntimeAlarmRow> rows = bridge.ListLiveAlarms(serverFilter);
            var results = new List<object>();
            int succeeded = 0;
            int failed = 0;
            int total = 0;

            if (rows != null)
            {
                foreach (RuntimeAlarmRow row in rows)
                {
                    if (row == null || string.IsNullOrWhiteSpace(row.Tag))
                    {
                        continue;
                    }

                    if (!IsAlarmActive(row) || IsAlarmDisabled(row))
                    {
                        continue;
                    }

                    total++;
                    string tag = row.Tag.Trim();
                    string rowCluster = !string.IsNullOrWhiteSpace(row.Cluster)
                        ? row.Cluster.Trim()
                        : (cluster ?? string.Empty);
                    string expression = AlarmTagExpression("AlarmAckTag", tag, rowCluster, false, 0, null);

                    if (ContainsInjectionChars(tag, true) || ContainsInjectionChars(rowCluster, true))
                    {
                        failed++;
                        results.Add(new Dictionary<string, object>
                        {
                            { "tag", tag },
                            { "cluster", rowCluster },
                            { "success", false },
                            { "expression", expression },
                            { "cicode_result", null },
                            { "citect_status", null },
                            { "error", "Alarm TAG/CLUSTER contains characters that cannot be sent to Cicode safely." }
                        });
                        continue;
                    }

                    var baseDetails = new Dictionary<string, object>
                    {
                        { "action", action },
                        { "tag", tag },
                        { "cluster", rowCluster }
                    };
                    try
                    {
                        RuntimeCicodeCallResult call = ExecuteAlarmCicodeChecked(bridge, expression, baseDetails);
                        succeeded++;
                        results.Add(new Dictionary<string, object>
                        {
                            { "tag", tag },
                            { "cluster", rowCluster },
                            { "success", true },
                            { "expression", expression },
                            { "cicode_result", call.Result != null ? call.Result.Trim() : string.Empty },
                            { "return_value", call.ReturnValue },
                            { "citect_status", null },
                            { "error", null }
                        });
                    }
                    catch (ToolException ex)
                    {
                        var detailsDict = ex.Details as IDictionary<string, object>;
                        object reason;
                        if (detailsDict != null
                            && detailsDict.TryGetValue("reason", out reason)
                            && (string.Equals(reason as string, ReasonRuntimeNotRunning, StringComparison.Ordinal)
                                || string.Equals(reason as string, ReasonCtapiTransportFailed, StringComparison.Ordinal)))
                        {
                            throw;
                        }

                        failed++;
                        object cicodeResult = null;
                        object citectStatus = null;
                        if (detailsDict != null)
                        {
                            detailsDict.TryGetValue("cicode_result", out cicodeResult);
                            detailsDict.TryGetValue("citect_status", out citectStatus);
                        }

                        results.Add(new Dictionary<string, object>
                        {
                            { "tag", tag },
                            { "cluster", rowCluster },
                            { "success", false },
                            { "expression", expression },
                            { "cicode_result", cicodeResult },
                            { "citect_status", citectStatus },
                            { "error", ex.Message }
                        });
                    }
                }
            }

            var data = new Dictionary<string, object>
            {
                { "action", action },
                { "category", category.HasValue ? (object)category.Value : null },
                { "cluster", cluster },
                { "success", failed == 0 },
                { "total", total },
                { "succeeded_count", succeeded },
                { "failed_count", failed },
                { "results", results }
            };
            if (all.HasValue)
            {
                data["all"] = all.Value;
            }

            LogInfo("runtime_alarm_action executed: action '" + action + "' fan-out (total=" + total
                + ", succeeded=" + succeeded + ", failed=" + failed + ").");
            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // runtime_capture_screenshot (story 24) — PrintWindow via bridge
        // ------------------------------------------------------------------

        /// <summary>
        /// Captures the Runtime Client window through the bridge and
        /// returns it on the existing image transport contract
        /// (<c>capture_source="runtime_window"</c> when the bridge does
        /// not name a lane). Bridge bytes are re-validated here (magic
        /// bytes + dimensions) exactly like the Graphics preview lane:
        /// empty/corrupt bytes fail <c>preview_failed</c>; not-running
        /// propagates the bridge's <c>validation_failed</c>/
        /// <c>runtime_not_running</c>.
        /// </summary>
        public ToolResult RuntimeCaptureScreenshot(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = ReadOptionalProjectName(arguments);

            ICtApiRuntimeBridge bridge = RequireBridge();
            PreviewCapture capture = bridge.CaptureRuntimeScreenshot(projectName);

            string captureSource = capture != null ? capture.CaptureSource : null;
            byte[] imageBytes = capture != null ? capture.ImageBytes : null;
            if (imageBytes == null || imageBytes.Length == 0)
            {
                throw ScreenshotFailed(projectName, captureSource,
                    "empty_screenshot_bytes",
                    "Runtime bridge returned no screenshot image bytes.");
            }

            string sniffedMime;
            if (!TrySniffImageMime(imageBytes, out sniffedMime))
            {
                throw ScreenshotFailed(projectName, captureSource,
                    "corrupt_screenshot_bytes",
                    "Runtime bridge returned screenshot bytes that are not a recognised PNG/BMP/JPEG/GIF image (bad magic bytes).");
            }

            int width = capture.Width;
            int height = capture.Height;
            if (width <= 0 || height <= 0)
            {
                TrySniffImageDimensions(imageBytes, sniffedMime, out width, out height);
            }

            if (width <= 0 || height <= 0)
            {
                throw ScreenshotFailed(projectName, captureSource,
                    "corrupt_screenshot_bytes",
                    "Runtime bridge returned screenshot bytes without decodable image dimensions.");
            }

            var data = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "mime_type", sniffedMime },
                { "width", width },
                { "height", height },
                { "capture_source", string.IsNullOrEmpty(captureSource) ? PreviewCaptureSources.RuntimeWindow : captureSource }
            };
            return ToolResult.Success(data, new List<string>(), imageBytes, sniffedMime);
        }

        // ------------------------------------------------------------------
        // runtime_start / runtime_stop (stories 20/21, ticket #31)
        // ------------------------------------------------------------------

        /// <summary>
        /// Starts the **Runtime** for a compiled **Project** through the
        /// bridge. Argument problems (missing/non-segment
        /// <c>project_name</c>, non-boolean <c>switch_active_project</c>)
        /// and an unregistered/missing Project (<c>not_found</c>) fail
        /// before bridge contact. The bridge owns the read-only ini
        /// preflight (never synthesizing Computer Setup), the
        /// backup-first <c>[CtEdit]RUN</c> switch on explicit opt-in, the
        /// documented <c>Citect32.exe -i"&lt;ini&gt;"</c> launch attempt
        /// (ADR 0016 Lane C: no documented Project switch exists), the
        /// bounded poll, and session ownership; this method maps the
        /// outcome DTO to the frozen wire shapes. NOT behind the Runtime
        /// Write Gate (ADR 0012 scopes that gate to write/Cicode only).
        /// </summary>
        public ToolResult RuntimeStart(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = ReadRequiredProjectName(arguments);
            bool switchActiveProject = TopologyToolArguments.GetBool(arguments, "switch_active_project", false);
            bool acceptDemoMode = TopologyToolArguments.GetBool(arguments, "accept_demo_mode", false);
            string projectDirectory = ResolveRuntimeProjectDirectoryOrThrow(projectName);

            ICtApiRuntimeBridge bridge = RequireBridge();
            RuntimeStartResult result = bridge.StartRuntime(new RuntimeStartRequest
            {
                ProjectName = projectName,
                ProjectDirectory = projectDirectory,
                SwitchActiveProject = switchActiveProject,
                AcceptDemoMode = acceptDemoMode
            });

            if (result == null)
            {
                string message = "Runtime bridge returned no result for runtime_start.";
                LogWarning("runtime_start failed (outcome=error): " + message);
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    message,
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "demo_mode_accepted", false }
                    });
            }

            switch (result.Outcome)
            {
                case RuntimeStartOutcome.Started:
                {
                    LogInfo("runtime_start executed: Project '" + projectName + "' started (pids="
                        + string.Join(",", PidsOf(result.Pids)) + ", ini_switched=" + result.IniSwitched + ").");
                    var started = new Dictionary<string, object>
                    {
                        { "started", true },
                        { "project_name", projectName },
                        { "project_directory", result.ProjectDirectory ?? projectDirectory },
                        { "pids", new List<int>(PidsOf(result.Pids)) },
                        { "ini_switched", result.IniSwitched },
                        { "backups", new List<string>(StringsOf(result.Backups)) },
                        { "ini_path", result.IniPath },
                        { "attempted_form", result.AttemptedForm },
                        { "demo_mode_accepted", result.DemoModeAccepted },
                        { "launched_pid", result.LaunchedPid.HasValue ? (object)result.LaunchedPid.Value : null }
                    };
                    return ToolResult.Success(started);
                }

                case RuntimeStartOutcome.AlreadyRunning:
                {
                    var details = new Dictionary<string, object>
                    {
                        { "reason", ReasonRuntimeAlreadyRunning },
                        { "project_name", projectName },
                        { "pids", new List<int>(PidsOf(result.Pids)) },
                        { "observed_processes", ServersWire(result.ObservedProcesses) },
                        { "ini_switched", result.IniSwitched },
                        { "demo_mode_accepted", result.DemoModeAccepted },
                        { "backups", new List<string>(StringsOf(result.Backups)) }
                    };
                    string message = "A Citect Runtime is already running (pids: "
                        + string.Join(", ", PidsOf(result.Pids))
                        + "); runtime_start refuses to launch a second Runtime. Stop the running Runtime first "
                        + "(runtime_stop stops only a Runtime this server session started; a manually started "
                        + "Runtime must be stopped by the user via Citect Studio/RuntimeManager).";
                    LogWarning("runtime_start refused (reason=" + ReasonRuntimeAlreadyRunning
                        + ") for Project '" + projectName + "'.");
                    throw new ToolException(ToolErrorCode.ValidationFailed, message, details);
                }

                case RuntimeStartOutcome.ProjectNotFound:
                {
                    var details = new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "project_directory", result.ProjectDirectory ?? projectDirectory },
                        { "demo_mode_accepted", result.DemoModeAccepted }
                    };
                    LogWarning("runtime_start refused (outcome=not_found) for Project '" + projectName + "'.");
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Project '" + projectName + "' was not found.",
                        details);
                }

                case RuntimeStartOutcome.PreflightFailed:
                {
                    var details = StartFailureDetails(result, projectName, projectDirectory);
                    details["reason"] = ReasonRuntimePreflightFailed;
                    details["blockers"] = new List<string>(StringsOf(result.Blockers));
                    string message = "Runtime start preflight failed for Project '" + projectName + "' (blockers: "
                        + string.Join(", ", StringsOf(result.Blockers))
                        + "). No citect.ini keys were modified and no Runtime was launched. Prepare the Project "
                        + "(compile it and select it as the active/run Project in Citect Studio), or retry with "
                        + "switch_active_project:true to point [CtEdit]RUN at this Project (a citect.ini Snapshot "
                        + "Backup is taken first); launch via Citect Studio Run once setup is complete.";
                    LogWarning("runtime_start refused (reason=" + ReasonRuntimePreflightFailed + ", blockers="
                        + string.Join(",", StringsOf(result.Blockers)) + ") for Project '" + projectName + "'.");
                    throw new ToolException(ToolErrorCode.ValidationFailed, message, details);
                }

                case RuntimeStartOutcome.IniSwitchFailed:
                {
                    var details = StartFailureDetails(result, projectName, projectDirectory);
                    details["reason"] = ReasonRuntimeIniSwitchFailed;
                    details["ini_restored"] = result.IniRestored;
                    string message = "Switching the active Project in citect.ini failed for Project '" + projectName
                        + "' (last_error: " + (result.LastError ?? "(none)")
                        + "). No Runtime was launched. The ini Snapshot Backup taken before the attempt is listed "
                        + "in details (backups); the original ini bytes were "
                        + (result.IniRestored ? "restored." : "NOT confirmed restored — restore citect.ini from the listed backup before retrying.");
                    LogWarning("runtime_start failed (reason=" + ReasonRuntimeIniSwitchFailed
                        + ", ini_restored=" + result.IniRestored + ") for Project '" + projectName + "': "
                        + (result.LastError ?? string.Empty));
                    throw new ToolException(ToolErrorCode.ValidationFailed, message, details);
                }

                case RuntimeStartOutcome.LaunchFailed:
                default:
                {
                    var details = StartFailureDetails(result, projectName, projectDirectory);
                    details["reason"] = ReasonRuntimeStartFailed;
                    string pidFact = result.LaunchedPid.HasValue
                        ? "The launched process pid " + result.LaunchedPid.Value
                            + " is recorded in details; while any session processes linger they are owned by "
                            + "this server session and can be terminated with runtime_stop."
                        : "No launched process was recorded.";
                    if (result.UnexpectedDemoModeModal != null)
                    {
                        pidFact += " An unexpected modal dialog on an owned Runtime pid (class '"
                            + (result.UnexpectedDemoModeModal.ClassName ?? string.Empty) + "', title '"
                            + (result.UnexpectedDemoModeModal.Title ?? string.Empty) + "': "
                            + result.UnexpectedDemoModeModal.Text
                            + ") was never clicked — only the exact Demo Mode 'No protection key found' "
                            + "modal with OK control ID 1 may be auto-accepted, and only with "
                            + "accept_demo_mode:true (captured modal details are in details.unexpected_modal).";
                    }
                    string message = "Runtime start failed for Project '" + projectName
                        + "': the attempted launch form '" + (result.AttemptedForm ?? "(none)")
                        + "' did not reach a connectable Runtime"
                        + (string.IsNullOrEmpty(result.LastError) ? "." : " (" + result.LastError + ").")
                        + " There is no documented CLI that starts Runtime for a named Project (ADR 0016): "
                        + "prepare/compile the Project and launch it via Citect Studio Run (select the Project "
                        + "as active, then Run). "
                        + (result.IniSwitched
                            ? "This call did switch [CtEdit]RUN to this Project (see ini_switched/backups in details); that switch is left in place. "
                            : string.Empty)
                        + pidFact;
                    LogWarning("runtime_start failed (reason=" + ReasonRuntimeStartFailed
                        + ", ini_switched=" + result.IniSwitched + ") for Project '" + projectName + "': "
                        + (result.LastError ?? string.Empty));
                    throw new ToolException(ToolErrorCode.ValidationFailed, message, details);
                }
            }
        }

        /// <summary>
        /// Stops only the **Runtime** this server session started
        /// (bridge-tracked ownership, ticket #31). A running but
        /// not-owned Runtime is refused with <c>runtime_not_owned</c> and
        /// an actionable manual-stop message — never terminated; nothing
        /// running is <c>runtime_not_running</c>; a Project mismatch
        /// against the owned session is <c>runtime_project_mismatch</c>.
        /// NOT behind the Runtime Write Gate.
        /// </summary>
        public ToolResult RuntimeStop(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = ReadOptionalProjectName(arguments);

            ICtApiRuntimeBridge bridge = RequireBridge();
            RuntimeStopResult result = bridge.StopRuntime(projectName);

            if (result == null)
            {
                string message = "Runtime bridge returned no result for runtime_stop.";
                LogWarning("runtime_stop failed (outcome=error): " + message);
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    message,
                    new Dictionary<string, object> { { "project_name", projectName } });
            }

            switch (result.Outcome)
            {
                case RuntimeStopOutcome.Stopped:
                {
                    LogInfo("runtime_stop executed: owned Runtime stopped (project='"
                        + (result.OwnedProjectName ?? projectName) + "', pids="
                        + string.Join(",", PidsOf(result.Pids)) + ").");
                    var data = new Dictionary<string, object>
                    {
                        { "stopped", true },
                        { "project_name", result.OwnedProjectName ?? projectName },
                        { "pids", new List<int>(PidsOf(result.Pids)) }
                    };
                    return ToolResult.Success(data);
                }

                case RuntimeStopOutcome.NotRunning:
                {
                    string message = "No Citect Runtime is running "
                        + (projectName != null ? "for Project '" + projectName + "' " : string.Empty)
                        + "and this server session owns none; runtime_stop has nothing to stop.";
                    LogWarning("runtime_stop refused (reason=" + ReasonRuntimeNotRunning
                        + ", project='" + (projectName ?? "(any)") + "').");
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        message,
                        new Dictionary<string, object>
                        {
                            { "reason", ReasonRuntimeNotRunning },
                            { "project_name", projectName },
                            { "pids", new List<int>(PidsOf(result.Pids)) },
                            { "observed_processes", ServersWire(result.ObservedProcesses) }
                        });
                }

                case RuntimeStopOutcome.NotOwned:
                {
                    string message = "A Citect Runtime is running but this server session did not start it, "
                        + "so runtime_stop refuses to terminate it. Stop manually started Runtimes yourself "
                        + "(Citect Studio stop / RuntimeManager); this server only stops a Runtime it started "
                        + "via runtime_start in this session.";
                    LogWarning("runtime_stop refused (reason=" + ReasonRuntimeNotOwned
                        + ", project='" + (projectName ?? "(any)") + "').");
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        message,
                        new Dictionary<string, object>
                        {
                            { "reason", ReasonRuntimeNotOwned },
                            { "project_name", projectName },
                            { "pids", new List<int>(PidsOf(result.Pids)) },
                            { "observed_processes", ServersWire(result.ObservedProcesses) }
                        });
                }

                case RuntimeStopOutcome.ProjectMismatch:
                {
                    string message = "runtime_stop requested Project '" + (projectName ?? "(none)")
                        + "' but this server session owns the Runtime for Project '"
                        + (result.OwnedProjectName ?? "(unknown)")
                        + "'; refusing to stop a different Project's Runtime. Call runtime_stop without "
                        + "project_name (or naming the owned Project) to stop the owned Runtime.";
                    LogWarning("runtime_stop refused (reason=" + ReasonRuntimeProjectMismatch
                        + ", requested='" + (projectName ?? "(none)") + "', owned='"
                        + (result.OwnedProjectName ?? "(unknown)") + "').");
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        message,
                        new Dictionary<string, object>
                        {
                            { "reason", ReasonRuntimeProjectMismatch },
                            { "project_name", projectName },
                            { "owned_project_name", result.OwnedProjectName },
                            { "pids", new List<int>(PidsOf(result.Pids)) },
                            { "observed_processes", ServersWire(result.ObservedProcesses) }
                        });
                }

                case RuntimeStopOutcome.StopFailed:
                default:
                {
                    string message = "Failed to terminate the session-owned Runtime for Project '"
                        + (result.OwnedProjectName ?? projectName ?? "(unknown)")
                        + "' within the bounded waits (pids still running: "
                        + string.Join(", ", PidsOf(result.Pids))
                        + (string.IsNullOrEmpty(result.LastError) ? "" : "; last_error: " + result.LastError)
                        + "). Ownership of the remaining PIDs is retained; retry runtime_stop "
                        + "or terminate them manually (Citect Studio stop / RuntimeManager).";
                    LogWarning("runtime_stop failed (reason=" + ReasonRuntimeStopFailed
                        + ", project='" + (result.OwnedProjectName ?? projectName ?? "(unknown)") + "'): "
                        + (result.LastError ?? string.Empty));
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        message,
                        new Dictionary<string, object>
                        {
                            { "reason", ReasonRuntimeStopFailed },
                            { "project_name", projectName },
                            { "owned_project_name", result.OwnedProjectName },
                            { "pids", new List<int>(PidsOf(result.Pids)) },
                            { "observed_processes", ServersWire(result.ObservedProcesses) },
                            { "last_error", result.LastError }
                        });
                }
            }
        }

        private static Dictionary<string, object> StartFailureDetails(
            RuntimeStartResult result, string projectName, string projectDirectory)
        {
            var details = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "project_directory", result.ProjectDirectory ?? projectDirectory },
                { "ini_path", result.IniPath },
                { "ini_switched", result.IniSwitched },
                { "backups", new List<string>(StringsOf(result.Backups)) },
                { "attempted_form", result.AttemptedForm },
                { "launched_pid", result.LaunchedPid.HasValue ? (object)result.LaunchedPid.Value : null },
                { "pids", new List<int>(PidsOf(result.Pids)) },
                { "observed_processes", ServersWire(result.ObservedProcesses) },
                { "ini_run_value", result.IniRunValue },
                { "ini_lastdatabase_value", result.IniLastDatabaseValue },
                { "index_file_count", result.IndexFileCount },
                { "database_file_count", result.DatabaseFileCount },
                { "last_error", result.LastError },
                { "demo_mode_accepted", result.DemoModeAccepted }
            };
            if (result.UnexpectedDemoModeModal != null)
            {
                details["unexpected_modal"] = UnexpectedModalWire(result.UnexpectedDemoModeModal);
            }

            return details;
        }

        private static Dictionary<string, object> UnexpectedModalWire(DemoModeModalSnapshot modal)
        {
            return new Dictionary<string, object>
            {
                { "class_name", modal.ClassName },
                { "title", modal.Title },
                { "text", modal.Text },
                { "pid", modal.OwnerPid }
            };
        }

        private static List<object> ServersWire(IReadOnlyList<RuntimeServerProcess> servers)
        {
            var wire = new List<object>();
            if (servers != null)
            {
                foreach (RuntimeServerProcess server in servers)
                {
                    if (server == null)
                    {
                        continue;
                    }

                    wire.Add(new Dictionary<string, object>
                    {
                        { "process_name", server.ProcessName },
                        { "pid", server.ProcessId },
                        { "window_title", server.WindowTitle }
                    });
                }
            }

            return wire;
        }

        private static List<int> PidsOf(IReadOnlyList<int> pids)
        {
            return pids == null ? new List<int>() : new List<int>(pids);
        }

        private static List<string> StringsOf(IReadOnlyList<string> values)
        {
            return values == null ? new List<string>() : new List<string>(values);
        }

        private string ResolveRuntimeProjectDirectoryOrThrow(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Runtime lifecycle tools require a host environment, which is not configured.");
            }

            string directory = _context.HostEnvironment.ResolveProjectDirectory(projectName);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                return directory;
            }

            string userRoot = null;
            try
            {
                ResolvedPath resolvedUserRoot = _context.HostEnvironment.ResolveUserRootPath();
                if (resolvedUserRoot != null)
                {
                    userRoot = resolvedUserRoot.Path;
                }
            }
            catch (Exception)
            {
                // Fall through to the plain user-root read below.
            }

            if (string.IsNullOrWhiteSpace(userRoot))
            {
                userRoot = _context.HostEnvironment.ResolveUserRoot();
            }

            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, projectName);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new ToolException(
                ToolErrorCode.NotFound,
                "Project '" + projectName + "' was not found.",
                new Dictionary<string, object> { { "project_name", projectName } });
        }

        private static string ReadRequiredProjectName(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = ReadOptionalProjectName(arguments);
            if (projectName == null)
            {
                string message = "Argument 'project_name' is required and must be a single Project name without path separators.";
                throw TopologyToolArguments.Validation(
                    message,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name_required", true },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, "project_name"))
                        }
                    }));
            }

            return projectName;
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private ICtApiRuntimeBridge RequireBridge()
        {
            ICtApiRuntimeBridge bridge = _context != null ? _context.RuntimeBridge : null;
            if (bridge == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Runtime tools require a CtAPI runtime bridge, which is not configured.");
            }

            return bridge;
        }

        /// <summary>
        /// The <b>Runtime Write Gate</b> (ticket #30, ADR 0012), checked
        /// first in both gated methods: when the startup flag was not
        /// passed (the default) the call is refused
        /// <c>validation_failed</c>/<c>reason=runtime_writes_disabled</c>
        /// naming <c>--allow-runtime-writes</c>, before argument
        /// validation and with zero bridge/native contact. The refusal
        /// itself is logged (Warning) — every gated attempt is logged.
        /// </summary>
        private void RequireRuntimeWritesAllowed(string toolName, string subject)
        {
            if (_context != null && _context.RuntimeWritesAllowed)
            {
                return;
            }

            LogWarning(toolName + " refused (reason=" + ReasonRuntimeWritesDisabled + ") for " + subject
                + "; restart the server with " + AllowRuntimeWritesFlag + " to enable gated runtime writes.");
            throw new ToolException(
                ToolErrorCode.ValidationFailed,
                "Runtime writes are disabled: '" + toolName + "' refused before any Runtime contact. "
                    + "Restart the server with " + AllowRuntimeWritesFlag + " to enable gated runtime writes.",
                new Dictionary<string, object>
                {
                    { "reason", ReasonRuntimeWritesDisabled },
                    { "flag", AllowRuntimeWritesFlag }
                });
        }

        private void LogInfo(string message)
        {
            ICitechMcpLogger logger = _context != null ? _context.Logger : null;
            if (logger != null)
            {
                logger.Info(message);
            }
        }

        private void LogWarning(string message)
        {
            ICitechMcpLogger logger = _context != null ? _context.Logger : null;
            if (logger != null)
            {
                logger.Warning(message);
            }
        }

        private static string StatusText(int? citectStatus)
        {
            return citectStatus.HasValue ? citectStatus.Value.ToString() : "null";
        }

        /// <summary>Best-effort raw string peek for gate-refusal logging (never validates).</summary>
        private static string PeekStringArgument(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (arguments == null || !arguments.TryGetValue(name, out value))
            {
                return null;
            }

            return value as string;
        }

        private static string TruncateForLog(string text, int maxChars)
        {
            if (text == null)
            {
                return "(missing)";
            }

            if (text.Length <= maxChars)
            {
                return text;
            }

            return text.Substring(0, maxChars) + "...";
        }

        /// <summary>
        /// Required string forwarded <b>verbatim</b> (no trimming —
        /// <c>ctTagWrite</c>/<c>ctCicode</c> receive exactly what the
        /// caller sent). Missing/null/non-string input fails
        /// <c>validation_failed</c> before bridge contact;
        /// <paramref name="allowEmpty"/> false additionally rejects
        /// whitespace-only input (tag names, expressions), while the
        /// write <c>value</c> may legitimately be an empty string
        /// (forwarded as-is).
        /// </summary>
        private static string ReadRequiredVerbatimString(
            IReadOnlyDictionary<string, object> arguments, string name, bool allowEmpty, string requiredMessage)
        {
            object value;
            if (arguments == null || !arguments.TryGetValue(name, out value) || value == null)
            {
                throw VerbatimStringValidation(name, requiredMessage);
            }

            string text = value as string;
            if (text == null)
            {
                throw VerbatimStringValidation(name,
                    "Argument '" + name + "' must be a string (no coercion is performed).");
            }

            if (!allowEmpty && string.IsNullOrWhiteSpace(text))
            {
                throw VerbatimStringValidation(name, requiredMessage);
            }

            return text;
        }

        private static ToolException VerbatimStringValidation(string field, string message)
        {
            return TopologyToolArguments.Validation(
                message,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { field + "_required", true },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, field))
                    }
                }));
        }

        /// <summary>
        /// Optional <c>project_name</c>: absent/blank ⇒ null; when
        /// provided it must be a single path segment (validated before
        /// any bridge contact). Never used to switch projects.
        /// </summary>
        private static string ReadOptionalProjectName(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.OptionalString(arguments, "project_name");
            if (string.IsNullOrWhiteSpace(projectName))
            {
                return null;
            }

            projectName = projectName.Trim();
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'project_name' must be a single Project name without path separators.", "project_name"))
                        }
                    }));
            }

            return projectName;
        }

        /// <summary>
        /// Required non-empty <c>tag_names</c> array of non-empty strings.
        /// Missing, non-array, empty, or blank-entry input fails
        /// <c>validation_failed</c> before bridge contact. Names are
        /// passed verbatim (no trimming/normalisation beyond the
        /// blank-check).
        /// </summary>
        private static List<string> ReadTagNames(IReadOnlyDictionary<string, object> arguments)
        {
            object value;
            if (!arguments.TryGetValue("tag_names", out value) || value == null)
            {
                throw TagNamesValidation(
                    "Argument 'tag_names' is required and must be a non-empty array of tag names.");
            }

            if (value is string)
            {
                throw TagNamesValidation(
                    "Argument 'tag_names' must be an array of tag names, not a single string.");
            }

            var enumerable = value as IEnumerable;
            if (enumerable == null)
            {
                throw TagNamesValidation(
                    "Argument 'tag_names' must be an array of tag names.");
            }

            var names = new List<string>();
            foreach (object entry in enumerable)
            {
                string name = entry as string;
                if (name == null)
                {
                    throw TagNamesValidation(
                        "Argument 'tag_names' entries must all be strings.");
                }

                if (string.IsNullOrWhiteSpace(name))
                {
                    throw TagNamesValidation(
                        "Argument 'tag_names' entries must all be non-empty tag names.");
                }

                names.Add(name);
            }

            if (names.Count == 0)
            {
                throw TagNamesValidation(
                    "Argument 'tag_names' must be a non-empty array of tag names.");
            }

            return names;
        }

        private static ToolException TagNamesValidation(string message)
        {
            return TopologyToolArguments.Validation(
                message,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "tag_names_required", true },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, "tag_names"))
                    }
                }));
        }

        // ------------------------------------------------------------------
        // Issue #73 helpers (alarms + trends)
        // ------------------------------------------------------------------

        private static readonly DateTimeOffset TrendEpoch =
            new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private sealed class TrendSamplePoint
        {
            public DateTimeOffset Timestamp { get; set; }

            public double? Value { get; set; }

            public bool Valid { get; set; }

            public long Quality { get; set; }

            public int ValueType { get; set; }

            public int ValueQuality { get; set; }

            public int LastValueQuality { get; set; }

            public bool Partial { get; set; }
        }

        private static ToolException AlarmValidation(string message, string field)
        {
            return TopologyToolArguments.Validation(
                message,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, field))
                    }
                }));
        }

        private static string ReadAlarmStateFilter(IReadOnlyDictionary<string, object> arguments)
        {
            string raw = TopologyToolArguments.OptionalString(arguments, "state");
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "all";
            }

            string normalized = raw.Trim().ToLowerInvariant();
            if (normalized != "all" && normalized != "active" && normalized != "off"
                && normalized != "on" && normalized != "disabled" && normalized != "unacknowledged")
            {
                throw AlarmValidation(
                    "Argument 'state' must be one of all, active, off, on, disabled, unacknowledged.",
                    "state");
            }

            return normalized;
        }

        private static string ReadOptionalFilterString(IReadOnlyDictionary<string, object> arguments, string name)
        {
            string value = TopologyToolArguments.OptionalString(arguments, name);
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            RejectInjectionChars(value, name, true);
            return value;
        }

        private static string ReadOptionalComment(IReadOnlyDictionary<string, object> arguments)
        {
            object value;
            if (arguments == null || !arguments.TryGetValue("comment", out value) || value == null)
            {
                return null;
            }

            string text = value as string;
            if (text == null)
            {
                throw AlarmValidation("Argument 'comment' must be a string.", "comment");
            }

            RejectInjectionChars(text, "comment", false);
            return text;
        }

        private static int? ReadOptionalCategory(IReadOnlyDictionary<string, object> arguments)
        {
            object value;
            if (arguments == null || !arguments.TryGetValue("category", out value) || value == null)
            {
                return null;
            }

            int parsed;
            if (!TopologyToolArguments.TryToInt(value, out parsed) || parsed < 0)
            {
                throw AlarmValidation(
                    "Argument 'category' must be a non-negative integer.",
                    "category");
            }

            return parsed;
        }

        private static long ReadOptionalLong(
            IReadOnlyDictionary<string, object> arguments, string name, long defaultValue)
        {
            object value;
            if (arguments == null || !arguments.TryGetValue(name, out value) || value == null)
            {
                return defaultValue;
            }

            if (value is long)
            {
                return (long)value;
            }

            if (value is int)
            {
                return (int)value;
            }

            if (value is double)
            {
                double d = (double)value;
                if (!double.IsNaN(d) && !double.IsInfinity(d) && d == Math.Truncate(d)
                    && d >= long.MinValue && d <= long.MaxValue)
                {
                    return (long)d;
                }
            }

            string text = value as string;
            long parsed;
            if (text != null && long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                return parsed;
            }

            throw AlarmValidation("Argument '" + name + "' must be an integer.", name);
        }

        private static bool ContainsInjectionChars(string value, bool forbidEquals)
        {
            if (value == null)
            {
                return false;
            }

            foreach (char ch in value)
            {
                if (char.IsControl(ch) || ch == '"' || ch == ';' || ch == '^' || ch == '\\'
                    || (forbidEquals && ch == '='))
                {
                    return true;
                }
            }

            return false;
        }

        private static void RejectInjectionChars(string value, string field, bool forbidEquals)
        {
            if (ContainsInjectionChars(value, forbidEquals))
            {
                throw AlarmValidation(
                    "Argument '" + field + "' contains characters that are not permitted (quotes, ';', '^', '\\'"
                    + (forbidEquals ? ", '='" : string.Empty) + ", or control characters).",
                    field);
            }
        }

        private static void RejectTrendNameChars(string value, string field)
        {
            foreach (char ch in value)
            {
                if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch == ',' || ch == '"'
                    || ch == '\'' || ch == ';' || ch == '=')
                {
                    throw AlarmValidation(
                        "Argument '" + field + "' contains characters that are not permitted in a TRNQUERY tag reference (whitespace, ',', quotes, ';', '=', or control characters).",
                        field);
                }
            }
        }

        private static string BuildAlarmServerFilter(string cluster, int? category, string tag, string namePattern)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(cluster))
            {
                parts.Add("CLUSTER=" + cluster.Trim());
            }

            if (category.HasValue)
            {
                parts.Add("CATEGORY=" + category.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrWhiteSpace(tag))
            {
                parts.Add("TAG=" + tag.Trim());
            }

            if (!string.IsNullOrWhiteSpace(namePattern))
            {
                parts.Add("NAME=" + namePattern.Trim());
            }

            return parts.Count == 0 ? null : string.Join(";", parts);
        }

        private static bool IsAlarmActive(RuntimeAlarmRow row)
        {
            string state = row != null && row.State != null ? row.State.Trim() : string.Empty;
            return state.Length > 0 && !string.Equals(state, "OFF", StringComparison.OrdinalIgnoreCase);
        }

        private static int? StateNumericOf(RuntimeAlarmRow row)
        {
            return row == null ? null : TryParseIntRaw(row.StateNumericRaw);
        }

        private static bool IsAlarmDisabled(RuntimeAlarmRow row)
        {
            int? numeric = StateNumericOf(row);
            return numeric.HasValue && (numeric.Value & RuntimeCtApiErrors.StateNumericDisableMask) != 0;
        }

        /// <summary>
        /// Spike- and live-hardening-derived acknowledged flag: acked iff
        /// <c>(STATENUMERIC &amp; 0x10) != 0</c> (unacked: 161=0xA1,
        /// 417=0x1A1, 430=0x1AE; acked: 209=0xD1, 177=0xB1). Null when
        /// STATENUMERIC is missing/unparseable. Remaining bits stay opaque.
        /// </summary>
        private static bool? AlarmAcknowledged(RuntimeAlarmRow row)
        {
            int? numeric = StateNumericOf(row);
            if (!numeric.HasValue)
            {
                return null;
            }

            return (numeric.Value & 0x10) != 0;
        }

        private static bool MatchesAlarmState(RuntimeAlarmRow row, string state)
        {
            switch (state)
            {
                case "active":
                    return IsAlarmActive(row);
                case "off":
                    return string.Equals(
                        row.State != null ? row.State.Trim() : string.Empty,
                        "OFF", StringComparison.OrdinalIgnoreCase);
                case "on":
                    return string.Equals(
                        row.State != null ? row.State.Trim() : string.Empty,
                        "ON", StringComparison.OrdinalIgnoreCase);
                case "disabled":
                    return IsAlarmDisabled(row);
                case "unacknowledged":
                    bool? acknowledged = AlarmAcknowledged(row);
                    return IsAlarmActive(row) && !IsAlarmDisabled(row)
                        && acknowledged.HasValue && !acknowledged.Value;
                default:
                    return true;
            }
        }

        private static int? TryParseIntRaw(string text)
        {
            int parsed;
            if (text != null && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                return parsed;
            }

            return null;
        }

        private static object IntOrRaw(string text)
        {
            int? parsed = TryParseIntRaw(text);
            if (parsed.HasValue)
            {
                return parsed.Value;
            }

            return text;
        }

        private static object StateNumericBoxed(RuntimeAlarmRow row)
        {
            int? numeric = StateNumericOf(row);
            return numeric.HasValue ? (object)numeric.Value : null;
        }

        private static object AlarmAcknowledgedBoxed(RuntimeAlarmRow row)
        {
            bool? acknowledged = row == null ? null : AlarmAcknowledged(row);
            return acknowledged.HasValue ? (object)acknowledged.Value : null;
        }

        private static Dictionary<string, object> AlarmWireOrNull(RuntimeAlarmRow row)
        {
            return row == null ? null : AlarmWire(row);
        }

        private static Dictionary<string, object> AlarmWire(RuntimeAlarmRow row)
        {
            return new Dictionary<string, object>
            {
                { "tag", row.Tag },
                { "name", row.Name },
                { "desc", row.Desc },
                { "state", row.State },
                { "category", IntOrRaw(row.Category) },
                { "priority", IntOrRaw(row.Priority) },
                { "cluster", row.Cluster },
                { "area", row.Area },
                { "equipment", row.Equipment },
                { "alarm_type", row.AlarmType },
                { "value", row.Value },
                { "high", row.High },
                { "low", row.Low },
                { "highhigh", row.HighHigh },
                { "lowlow", row.LowLow },
                { "time", row.Time },
                { "date", row.Date },
                { "almcomment", row.AlmComment },
                { "state_desc", row.StateDesc },
                { "state_numeric", StateNumericBoxed(row) },
                { "recno", IntOrRaw(row.RecNo) },
                { "active", IsAlarmActive(row) },
                { "disabled", IsAlarmDisabled(row) },
                { "acknowledged", AlarmAcknowledgedBoxed(row) }
            };
        }

        private static RuntimeAlarmRow FirstRow(IReadOnlyList<RuntimeAlarmRow> rows)
        {
            if (rows != null)
            {
                foreach (RuntimeAlarmRow row in rows)
                {
                    if (row != null)
                    {
                        return row;
                    }
                }
            }

            return null;
        }

        private static ToolException AlarmNotFound(string action, string tag, string alarmName)
        {
            var details = new Dictionary<string, object>
            {
                { "reason", "alarm_not_found" },
                { "action", action }
            };
            string message;
            if (tag != null)
            {
                details["tag"] = tag;
                message = "Alarm '" + tag + "' was not found in the live Alarm table.";
            }
            else
            {
                details["alarm_name"] = alarmName;
                message = "Alarm named '" + alarmName + "' was not found in the live Alarm table.";
            }

            return new ToolException(ToolErrorCode.NotFound, message, details);
        }

        private static string AlarmTagExpression(
            string function, string tag, string cluster, bool fourArg, long endTimeEpoch, string comment)
        {
            if (fourArg)
            {
                return function + "(\"" + tag + "\", \"" + cluster + "\", "
                    + endTimeEpoch.ToString(CultureInfo.InvariantCulture)
                    + ", \"" + (comment ?? string.Empty) + "\")";
            }

            return function + "(\"" + tag + "\", \"" + cluster + "\")";
        }

        /// <summary>
        /// Spike-locked ctCicode success rule for alarm actions: return != 0
        /// AND trimmed result string == "0". Win32 transport gles are
        /// whole-call errors (mirror <see cref="RuntimeCallCicode"/>);
        /// everything else (non-zero numeric result such as 403/274, or
        /// ret == 0) is a validation_failed carrying the raw result/gle/status.
        /// </summary>
        private RuntimeCicodeCallResult ExecuteAlarmCicodeChecked(
            ICtApiRuntimeBridge bridge, string expression, Dictionary<string, object> baseDetails)
        {
            RuntimeCicodeCallResult result = bridge.CallCicode(expression);
            if (result == null)
            {
                var nullDetails = new Dictionary<string, object>(baseDetails);
                nullDetails["expression"] = expression;
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Runtime bridge returned no result for runtime_alarm_action.",
                    nullDetails);
            }

            if (!result.Success
                && result.Gle.HasValue
                && result.Gle.Value != 0
                && !RuntimeCtApiErrors.IsCitectError(result.Gle.Value))
            {
                uint gle = result.Gle.Value;
                bool notRunning = RuntimeCtApiErrors.IsNotRunningGle(gle);
                var details = new Dictionary<string, object>(baseDetails);
                details["expression"] = expression;
                details["gle"] = gle;
                details["citect_status"] = result.CitectStatus.HasValue ? (object)result.CitectStatus.Value : null;
                details["reason"] = notRunning ? ReasonRuntimeNotRunning : ReasonCtapiTransportFailed;
                string message = !string.IsNullOrEmpty(result.ErrorMessage)
                    ? result.ErrorMessage
                    : "ctCicode failed (gle=" + gle + ").";
                LogWarning("runtime_alarm_action executed: expression '" + TruncateForLog(expression, LogExpressionHeadChars)
                    + "' failed (outcome=failed, gle=" + gle + ").");
                throw new ToolException(
                    notRunning ? ToolErrorCode.ValidationFailed : ToolErrorCode.InternalError,
                    message,
                    details);
            }

            string resultTrimmed = (result.Result ?? string.Empty).Trim();
            if (result.ReturnValue != 0 && resultTrimmed == "0")
            {
                return result;
            }

            int parsedStatus;
            int? status = int.TryParse(resultTrimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedStatus)
                ? (int?)parsedStatus
                : result.CitectStatus;
            var failureDetails = new Dictionary<string, object>(baseDetails);
            failureDetails["expression"] = expression;
            failureDetails["cicode_result"] = resultTrimmed;
            failureDetails["return_value"] = result.ReturnValue;
            failureDetails["gle"] = result.Gle.HasValue ? (object)result.Gle.Value : null;
            failureDetails["citect_status"] = status.HasValue ? (object)status.Value : null;
            failureDetails["reason"] = "alarm_action_failed";
            string failureMessage = "Alarm action failed: Cicode expression '"
                + TruncateForLog(expression, LogExpressionHeadChars)
                + "' returned result '" + resultTrimmed + "'"
                + (status.HasValue ? " (citect_status=" + status.Value + ")" : string.Empty)
                + (result.Gle.HasValue ? " (gle=" + result.Gle.Value + ")" : string.Empty) + ".";
            LogWarning("runtime_alarm_action failed: " + failureMessage);
            throw new ToolException(ToolErrorCode.ValidationFailed, failureMessage, failureDetails);
        }

        private static DateTimeOffset? ReadOptionalUtc(
            IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (arguments == null || !arguments.TryGetValue(name, out value) || value == null)
            {
                return null;
            }

            string text = value as string;
            if (text == null)
            {
                throw AlarmValidation("Argument '" + name + "' must be an ISO-8601 UTC date/time string.", name);
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            DateTimeOffset parsed;
            if (!DateTimeOffset.TryParse(
                text.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
            {
                throw AlarmValidation("Argument '" + name + "' must be an ISO-8601 UTC date/time string.", name);
            }

            return parsed.ToUniversalTime();
        }

        private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset value)
        {
            long ticks = value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond);
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        private static string FormatUtc(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        private static TrendSamplePoint ParseTrendPoint(RuntimeTrendSampleRaw raw)
        {
            if (raw == null)
            {
                return null;
            }

            DateTimeOffset timestamp;
            try
            {
                timestamp = TrendEpoch.AddSeconds(raw.DateTimeSeconds).AddMilliseconds(raw.MSeconds);
            }
            catch (Exception)
            {
                return null;
            }

            long quality;
            bool qualityParsed = long.TryParse(
                raw.QualityRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out quality);
            if (!qualityParsed)
            {
                quality = 0;
            }

            double parsedValue;
            bool valueParsed = double.TryParse(
                raw.ValueRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedValue);

            int valueType = qualityParsed ? (int)(quality & 0xF) : 0;
            return new TrendSamplePoint
            {
                Timestamp = timestamp,
                Value = valueParsed ? (double?)parsedValue : null,
                Valid = qualityParsed && valueParsed && valueType != 0,
                Quality = quality,
                ValueType = valueType,
                ValueQuality = qualityParsed ? (int)((quality >> 4) & 0xF) : 0,
                LastValueQuality = qualityParsed ? (int)((quality >> 8) & 0xF) : 0,
                Partial = qualityParsed && ((quality >> 12) & 1) != 0
            };
        }

        /// <summary>
        /// Maps one failed per-tag result to its frozen error entry:
        /// code via <see cref="RuntimeCtApiErrors.PerTagErrorCode"/>
        /// (424 ⇒ not_found), raw <c>gle</c> and derived
        /// <c>citect_status</c> always present, plus
        /// <c>reason=runtime_not_running</c> for Win32 gle 2/233.
        /// </summary>
        private static Dictionary<string, object> PerTagError(RuntimeTagReadResult result)
        {
            uint gle = result.Gle.HasValue ? result.Gle.Value : 0;
            ToolErrorCode code = result.Gle.HasValue
                ? RuntimeCtApiErrors.PerTagErrorCode(gle)
                : ToolErrorCode.InternalError;

            var error = new Dictionary<string, object>
            {
                { "code", code.ToWireString() },
                {
                    "message", string.IsNullOrEmpty(result.ErrorMessage)
                        ? "Runtime tag read failed for '" + result.Name + "'."
                        : result.ErrorMessage
                },
                { "gle", result.Gle.HasValue ? (object)result.Gle.Value : null },
                { "citect_status", result.CitectStatus.HasValue ? (object)result.CitectStatus.Value : null }
            };

            if (result.Gle.HasValue && RuntimeCtApiErrors.IsNotRunningGle(gle))
            {
                error["reason"] = ReasonRuntimeNotRunning;
            }

            return error;
        }

        private static ToolException ScreenshotFailed(string projectName, string captureSource, string reason, string message)
        {
            return new ToolException(
                ToolErrorCode.PreviewFailed,
                message,
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "capture_source", captureSource },
                    { "reason", reason }
                });
        }

        // Image sniffing mirrors the Graphics preview lane's Core-side
        // re-validation (GraphicsLibraryService): magic bytes + header
        // dimensions for PNG/BMP/GIF/JPEG. Duplicated deliberately so
        // this service owns its lane without coupling to Graphics.

        private static bool TrySniffImageMime(byte[] bytes, out string mimeType)
        {
            mimeType = null;
            if (bytes == null || bytes.Length < 4)
            {
                return false;
            }

            if (bytes.Length >= 8
                && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            {
                mimeType = "image/png";
                return true;
            }

            if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            {
                mimeType = "image/bmp";
                return true;
            }

            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                mimeType = "image/jpeg";
                return true;
            }

            if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
            {
                mimeType = "image/gif";
                return true;
            }

            return false;
        }

        private static bool TrySniffImageDimensions(byte[] bytes, string mimeType, out int width, out int height)
        {
            width = 0;
            height = 0;
            try
            {
                if (mimeType == "image/png" && bytes.Length >= 24)
                {
                    width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                    height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                }
                else if (mimeType == "image/bmp" && bytes.Length >= 26)
                {
                    width = BitConverter.ToInt32(bytes, 18);
                    height = Math.Abs(BitConverter.ToInt32(bytes, 22));
                }
                else if (mimeType == "image/gif" && bytes.Length >= 10)
                {
                    width = BitConverter.ToUInt16(bytes, 6);
                    height = BitConverter.ToUInt16(bytes, 8);
                }
                else if (mimeType == "image/jpeg")
                {
                    return TrySniffJpegDimensions(bytes, out width, out height);
                }
            }
            catch
            {
                width = 0;
                height = 0;
                return false;
            }

            return width > 0 && height > 0;
        }

        private static bool TrySniffJpegDimensions(byte[] bytes, out int width, out int height)
        {
            width = 0;
            height = 0;
            int offset = 2;
            while (offset + 9 < bytes.Length)
            {
                if (bytes[offset] != 0xFF)
                {
                    offset++;
                    continue;
                }

                byte marker = bytes[offset + 1];
                if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2)
                {
                    height = (bytes[offset + 5] << 8) | bytes[offset + 6];
                    width = (bytes[offset + 7] << 8) | bytes[offset + 8];
                    return width > 0 && height > 0;
                }

                if (marker == 0xD9 || marker == 0xDA)
                {
                    break;
                }

                int segmentLength = (bytes[offset + 2] << 8) | bytes[offset + 3];
                if (segmentLength < 2)
                {
                    break;
                }

                offset += 2 + segmentLength;
            }

            return false;
        }
    }
}
