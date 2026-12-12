using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_read_tags</c>: reads explicitly named <b>Variable
    /// Tags</b> from the running <b>Runtime</b> with per-tag partial
    /// results (ticket #29, spec story 22).
    /// </summary>
    public static class RuntimeReadTagsTool
    {
        public const string ToolName = "runtime_read_tags";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Read live Variable Tag values from the running Citect Runtime (CtAPI ctTagRead; read-only, no startup flag required). "
                + "Arguments: tag_names (required, non-empty array of tag name strings — missing/empty/blank entries fail validation_failed before any Runtime contact), project_name (optional, accepted for symmetry and validated as a single segment when provided; Runtime tools never switch projects). "
                + "Returns ok=true with a per-tag entry list even on partial failure: success entries carry the engine value string VERBATIM ({name, ok:true, value, error:null} — values are never parsed, scaled, or sanitised, so an implausible REAL string surfaces exactly as the engine returned it); failure entries carry error {code, message, gle, citect_status} (unknown tag => code not_found with citect_status 424; other Citect statuses => validation_failed; raw gle/status always included). There is no quality field (ctTagReadEx quality was not proven by the spike, ADR 0016). "
                + "When no Runtime is reachable (connect gle 2/233) the whole call fails validation_failed with reason=runtime_not_running; CtAPI load failures fail internal_error with gle/detail in details.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "tag_names", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } },
                                    { "minItems", 1 }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "tag_names" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeReadTags(arguments);
                });
        }
    }
}
