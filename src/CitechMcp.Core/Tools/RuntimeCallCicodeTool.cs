using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_call_cicode</c>: executes one verbatim Cicode
    /// function-call string in the running <b>Runtime</b> via
    /// synchronous <c>ctCicode</c> — gated behind the
    /// <b>Runtime Write Gate</b> (ticket #30, spec story 23).
    /// </summary>
    public static class RuntimeCallCicodeTool
    {
        public const string ToolName = "runtime_call_cicode";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Execute one Cicode function call in the running Citect Runtime (CtAPI ctCicode, synchronous with NULL overlapped, per-call Lane-A connection on the adapter MTA worker; result buffer is 4096 chars — a function result longer than the buffer makes ctCicode report failure even though the function still executed). GATED: fails closed with validation_failed (reason=runtime_writes_disabled, naming --allow-runtime-writes) and zero Runtime contact unless the server was launched with --allow-runtime-writes; every gated attempt (refused or executed) is logged with the expression head truncated to 200 chars. "
                + "Arguments: expression (required, non-empty single string forwarded VERBATIM to ctCicode — no trimming and no grammar validation: per ADR 0016 ctCicode takes a single function-call-shaped string such as Version(0) or AlarmAck(0,), not a general expression, and non-call-shaped input surfaces as a Citect error from ctCicode itself), project_name (optional, accepted for symmetry and validated as a single segment when provided; echoed in the result — Runtime tools never switch projects). "
                + "Returns ok=true data {expression, project_name, success, return_value (raw ctCicode DWORD return), result (result-buffer string exactly as returned)}; when the call failed as data (FALSE + Citect status, e.g. an unknown function) success is false and gle/citect_status are included — function errors are data, like compile failures. EXCEPTIONS that are whole-call tool errors (ok=false): Win32 transport/not-running gle 2/233 => validation_failed with reason=runtime_not_running, other Win32 transport gle => internal_error, and CtAPI load failure => internal_error with reason=ctapi_load_failed (mirroring the read lane). Read-only tools are unaffected by the gate flag either way.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "expression", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "expression" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeCallCicode(arguments);
                });
        }
    }
}
