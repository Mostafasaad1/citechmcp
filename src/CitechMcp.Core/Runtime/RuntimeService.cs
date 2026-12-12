using System;
using System.Collections;
using System.Collections.Generic;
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
