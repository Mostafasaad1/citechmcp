using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_alarm_action</c>: executes one operator alarm action
    /// (ack/disable/enable/ack_category/ack_all) in the running
    /// <b>Runtime</b> via spike-locked Tag-form Cicode — gated behind
    /// the <b>Runtime Write Gate</b> (Issue #73, ADR-0024 Probe 2).
    /// </summary>
    public static class RuntimeAlarmActionTool
    {
        public const string ToolName = "runtime_alarm_action";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Execute an operator alarm action in the running Citect Runtime via ctCicode Tag forms ONLY (ADR-0024 spike: AlarmAckTag(\"<TAG>\", \"<CLUSTER>\"), AlarmDisableTag(\"<TAG>\", \"<CLUSTER>\"[, <endTime>, \"<comment>\"]), AlarmEnableTag(\"<TAG>\", \"<CLUSTER>\" — AN/list forms return 274 standalone and are never used). GATED: fails closed with validation_failed (reason=runtime_writes_disabled, naming --allow-runtime-writes) and zero Runtime contact unless the server was launched with --allow-runtime-writes; every gated attempt is logged. "
                + "Arguments: action (required: ack|disable|enable|ack_category|ack_all), tag (single-tag actions; or alarm_name resolved through the live Alarm table NAME= lookup), cluster (optional, default \"\"), comment + end_time_epoch (optional, disable only; end_time_epoch default 0 = indefinite; supplying either selects the 4-arg AlarmDisableTag form), category (required for ack_category), all:true (required safety confirmation for ack_all). Quotes/semicolons/control characters in tag/cluster/comment are rejected validation_failed before any Runtime contact. "
                + "Spike success rule: ctCicode return != 0 AND trimmed result string == \"0\"; a non-zero numeric result (e.g. 403 unknown cluster, 274) is a Citect error (validation_failed with cicode_result/citect_status/gle in details) even when gle==0. Single-tag actions read the alarm back via TAG= before and after: an unknown tag (which Citect silently acks with \"0\") fails not_found BEFORE any Cicode executes. Success data: {action,tag,cluster,success,expression,cicode_result,return_value,state_numeric_before,state_numeric_after,disabled,acknowledged,alarm_before,alarm_after}. ack_category/ack_all enumerate active non-disabled alarms and ack per-tag, returning {action,category,cluster,all?,success,total,succeeded_count,failed_count,results:[per-tag ok/error entries]}. Disconnected Runtime (gle 2/233) fails validation_failed with reason=runtime_not_running.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            {
                                "action", new Dictionary<string, object>
                                {
                                    { "type", "string" },
                                    { "enum", new List<object> { "ack", "disable", "enable", "ack_category", "ack_all" } }
                                }
                            },
                            { "tag", new Dictionary<string, object> { { "type", "string" } } },
                            { "alarm_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "cluster", new Dictionary<string, object> { { "type", "string" } } },
                            { "category", new Dictionary<string, object> { { "type", "integer" } } },
                            { "all", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "comment", new Dictionary<string, object> { { "type", "string" } } },
                            { "end_time_epoch", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object> { "action" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeAlarmAction(arguments);
                });
        }
    }
}
