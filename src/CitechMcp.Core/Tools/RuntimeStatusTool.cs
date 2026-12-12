using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_status</c>: reports whether a Citect **Runtime** is
    /// running, the serving **Project** when positively known, the
    /// evidenced process inventory, and connection state — always as
    /// data, never as an error (ticket #29, spec story 19).
    /// </summary>
    public static class RuntimeStatusTool
    {
        public const string ToolName = "runtime_status";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Report Citect Runtime state as data (never an error): running (Citect32/RuntimeManager process presence), connected (CtAPI probe outcome when a process is present), project_name (the serving Project only when positively known — production returns null because no CtAPI accessor names the serving project, ADR 0016; it is never inferred from citect.ini or window titles), servers (evidenced process inventory: process_name, pid, window_title), ctapi_load_error, and last_error_gle. "
                + "Arguments: project_name (optional, accepted for symmetry and validated as a single segment when provided; Runtime tools never switch projects). "
                + "Disconnected is data, not an error: with no Runtime up the result is {running:false, project_name:null, connected:false, servers:[]}. Read-only; no startup flag required.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeStatus(arguments);
                });
        }
    }
}
