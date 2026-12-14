using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_run_fat</c>: stateless single-call declarative FAT
    /// Suite runner over the running <b>Runtime</b> (Issue #74,
    /// ADR-0024) — ordered steps reusing the Runtime service seam, with
    /// a pre-flight Runtime Write Gate, reverse-order finally tag
    /// restoration, and optional out-of-Project JSON/Markdown reports.
    /// </summary>
    public static class RuntimeRunFatTool
    {
        public const string ToolName = "runtime_run_fat";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Run a declarative FAT Suite against the running Citect Runtime in one stateless call (ordered steps over the Runtime service seam; no new CtAPI calls). " +
                "Arguments: suite_name (required non-empty string), steps (required non-empty array, max 100; every step validated BEFORE step 0 executes), project_name (optional single-segment name used for report grouping), auto_restore (optional boolean, default true), stop_on_failure (optional boolean, default true), save_report (optional object {format: json|markdown|both, output_dir?}). " +
                "Step kinds: write_tag {tag|tag_name, value} (mutating); wait {duration_ms 0..30000}; assert_tags {assertions:[{tag, equals?|not_equals?|min?|max?|approx?+tolerance? — at least one matcher required, InvariantCulture numeric parsing}], timeout_ms? 0..30000 default 0, poll_interval_ms? 50..5000 default 250}; assert_alarms {filter? {cluster?,category?,state?,tag?,name_pattern?,limit?}, min_count?|max_count?|contains_tag?|contains_name?|expected_state? — at least one expectation required, expected_state checks the contains_tag alarm when given, otherwise any alarm; timeout/poll as above}; alarm_action {action ack|disable|enable|ack_category|ack_all, tag?|alarm_name?, cluster?, category?, all?, comment?, end_time_epoch?} (mutating; spike-locked Tag forms via runtime_alarm_action); assert_trends {trend_name, cluster?, start_time?, end_time?, duration_seconds?, sample_period_seconds?, max_samples?, min_valid_samples?|min_value?|max_value?|must_change? — at least one expectation required; timeout/poll as above}; call_cicode {expression, expected_result?} (mutating; asserts expected_result against the trimmed result string when provided). " +
                "PRE-FLIGHT WRITE GATE: if any step is mutating (write_tag/alarm_action/call_cicode) and the server was not launched with --allow-runtime-writes, the suite fails closed before step 0 with validation_failed (reason=runtime_writes_disabled) and zero Runtime contact; pure read-only suites (wait/assert_tags/assert_alarms/assert_trends) run without the flag. " +
                "AUTO-RESTORE (default true): each distinct tag is snapshotted via runtime_read_tags before its first write (a failed snapshot read fails that step before any write, so nothing is modified unrestorably); in a finally block all modified tags are restored in reverse first-write order via runtime_write_tag, per-tag failures recorded without stopping remaining restores. Returns ok=true data {suite_name, project_name, timestamp_utc, passed, total_steps, passed_steps, failed_steps, skipped_steps, duration_ms, auto_restore, stop_on_failure, steps:[{index,kind,name,status:passed|failed|skipped,duration_ms,details,error}], restored_tags:[{tag,original_value,restored_ok,error}], saved_reports?{json?,markdown?}} — an assertion failure is data (passed=false), while malformed input, gate refusal, an output_dir inside a registered Project directory, and Runtime-not-running fail as ToolException errors. " +
                "Reports (save_report) are validated before step 0, refuse any destination inside a registered Project directory under the user root (canonical full-path check, traversal included), default to <backup-root>/fat-reports/<project_or_default>/, and are written via temp-file + atomic move as <yyyyMMdd-HHmmss-fff>_<sanitized_suite>.json/.md; the Markdown report carries the suite header, step table, and restored-tags audit table.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "suite_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "steps", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            },
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "auto_restore", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "stop_on_failure", new Dictionary<string, object> { { "type", "boolean" } } },
                            {
                                "save_report", new Dictionary<string, object>
                                {
                                    { "type", "object" },
                                    {
                                        "properties", new Dictionary<string, object>
                                        {
                                            {
                                                "format", new Dictionary<string, object>
                                                {
                                                    { "type", "string" },
                                                    { "enum", new List<object> { "json", "markdown", "both" } }
                                                }
                                            },
                                            { "output_dir", new Dictionary<string, object> { { "type", "string" } } }
                                        }
                                    },
                                    { "required", new List<object> { "format" } },
                                    { "additionalProperties", false }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "suite_name", "steps" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.FatSuiteService(context).RunFat(arguments);
                });
        }
    }
}
