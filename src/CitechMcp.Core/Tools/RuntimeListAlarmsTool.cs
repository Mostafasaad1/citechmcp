using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_list_alarms</c>: enumerates live **Alarms** from the
    /// running <b>Runtime</b> over CtAPI (Issue #73, ADR-0024 Phase-0
    /// Spike Probe 1) — read-only, no startup flag required.
    /// </summary>
    public static class RuntimeListAlarmsTool
    {
        public const string ToolName = "runtime_list_alarms";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List live Alarms from the running Citect Runtime (CtAPI ctFindFirst on the \"Alarm\" table + ctFindNext/ctGetProperty(DBTYPE_STR) on the adapter MTA worker, per-call Lane-A connection; read-only, no --allow-runtime-writes required). "
                + "Arguments: cluster, category (integer), tag, name_pattern (server-side CtAPI filter grammar CLUSTER=/CATEGORY=/TAG=/NAME= joined with ';' — values containing ';', '=', quotes, '^', '\\', or control characters are rejected validation_failed before any Runtime contact), state (client-side filter: all (default), active = STATE non-empty and != OFF, off, on, disabled = STATENUMERIC & 0x200, unacknowledged = active and not disabled and not acknowledged per the documented STATENUMERIC decode ((n & 0x10) != 0 is acked, matching live 161/417/430-unack vs 209/177-ack transitions; raw state_numeric is always exposed so callers can re-decode)), limit (default 200, clamped to max 1000; negative fails validation_failed). "
                + "Returns ok=true data {alarms:[{tag,name,desc,state,category,priority,cluster,area,equipment,alarm_type,value,high,low,highhigh,lowlow,time,date,almcomment,state_desc,state_numeric,recno,active,disabled,acknowledged}], counts:{total,returned,active,unacknowledged,disabled} (over the matched pre-limit set), truncated, limit, state}. An empty result (Citect status 347) returns alarms:[] with zero counts — not an error. Invalid server filter (413) fails validation_failed with citect_status/gle in details; disconnected Runtime (gle 2/233) fails validation_failed with reason=runtime_not_running; CtAPI load failure fails internal_error.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "cluster", new Dictionary<string, object> { { "type", "string" } } },
                            { "category", new Dictionary<string, object> { { "type", "integer" } } },
                            { "tag", new Dictionary<string, object> { { "type", "string" } } },
                            { "name_pattern", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "state", new Dictionary<string, object>
                                {
                                    { "type", "string" },
                                    { "enum", new List<object> { "all", "active", "off", "on", "disabled", "unacknowledged" } }
                                }
                            },
                            { "limit", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object>() },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeListAlarms(arguments);
                });
        }
    }
}
