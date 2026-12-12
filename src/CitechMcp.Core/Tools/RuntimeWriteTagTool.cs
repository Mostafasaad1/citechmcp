using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_write_tag</c>: writes exactly one named
    /// <b>Variable Tag</b> in the running <b>Runtime</b> via
    /// <c>ctTagWrite</c> — gated behind the <b>Runtime Write Gate</b>
    /// (ticket #30, spec story 23).
    /// </summary>
    public static class RuntimeWriteTagTool
    {
        public const string ToolName = "runtime_write_tag";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Write a single Variable Tag value in the running Citect Runtime (CtAPI ctTagWrite, per-call Lane-A connection on the adapter MTA worker, mode 0). GATED: fails closed with validation_failed (reason=runtime_writes_disabled, naming --allow-runtime-writes) and zero Runtime contact unless the server was launched with --allow-runtime-writes; every gated attempt (refused or executed) is logged. "
                + "Arguments: tag_name (required, non-empty string, single tag per call — no batch writes), value (required STRING forwarded VERBATIM to ctTagWrite: no numeric/bool coercion is performed, so pass \"0\"/\"1\"/\"3.14\" as strings; a non-string value fails validation_failed before any Runtime contact; an empty string is forwarded as-is), project_name (optional, accepted for symmetry and validated as a single segment when provided; echoed in the result — Runtime tools never switch projects). "
                + "On success returns ok=true data {tag_name, value_written (the forwarded string), project_name} (no read-back is performed). "
                + "Failures: unknown tag (Citect status 424) => not_found with gle/citect_status in details; other Citect statuses => validation_failed with gle/citect_status; not-running (gle 2/233) => validation_failed with reason=runtime_not_running; CtAPI load failure => internal_error with reason=ctapi_load_failed and gle/detail. Read-only tools are unaffected by the gate flag either way.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "tag_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "value", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "tag_name", "value" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeWriteTag(arguments);
                });
        }
    }
}
