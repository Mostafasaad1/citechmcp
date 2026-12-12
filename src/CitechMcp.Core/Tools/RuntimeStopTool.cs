using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_stop</c>: stops ONLY a **Runtime** this server session
    /// started via <c>runtime_start</c> (ticket #31, spec story 21,
    /// ADR 0012 ownership). A user-launched Runtime is refused with
    /// <c>runtime_not_owned</c> and a manual-stop message; nothing is
    /// ever killed that this session did not launch.
    /// </summary>
    public static class RuntimeStopTool
    {
        public const string ToolName = "runtime_stop";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Stop the Citect Runtime this server session started via runtime_start — and only that Runtime (tracked ownership, ADR 0012). Graceful main-window close of the owned PIDs first (bounded wait), force-kill of OWNED PIDs only if hung, ownership cleared once verified gone; success returns ok=true data {stopped:true, project_name, pids}. "
                + "Arguments: project_name (optional; when given it must match the owned session's Project). "
                + "Refusals are validation_failed with a frozen reason and never touch any process: reason=runtime_not_owned when a Runtime is running but this session did not start it (stop manually started Runtimes yourself via Citect Studio stop / RuntimeManager — the message says so), reason=runtime_not_running when nothing is running (including a second stop after a successful one), reason=runtime_project_mismatch when project_name names a different Project than the owned session (details name the owned Project). If owned processes cannot be terminated in the bounded waits the result is reason=runtime_stop_failed with ownership of the remainder retained for a retry. "
                + "Not gated by --allow-runtime-writes (that gate covers only runtime_write_tag/runtime_call_cicode).",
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
                    return new Runtime.RuntimeService(context).RuntimeStop(arguments);
                });
        }
    }
}
