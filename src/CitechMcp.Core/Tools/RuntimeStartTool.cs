using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_start</c>: launches Citect **Runtime** for a compiled
    /// **Project** after a read-only <c>citect.ini</c> preflight
    /// (ticket #31, spec story 20). Honest launch evidence (ADR 0016
    /// Lane C): there is NO documented CLI that starts Runtime for a
    /// named Project — the documented path is Studio → Run — so the
    /// attempted form is the documented <c>Citect32.exe -i"&lt;ini&gt;"</c>
    /// form, verified by a bounded adapter-side poll; failures name the
    /// Studio Run next step. NOT behind the Runtime Write Gate.
    /// </summary>
    public static class RuntimeStartTool
    {
        public const string ToolName = "runtime_start";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Start a Citect Runtime for a compiled Project. Order: the Project must be registered and exist (else not_found); a Runtime already running refuses with validation_failed (reason=runtime_already_running, zero launches/ini writes); then a READ-ONLY citect.ini preflight ([CtEdit]RUN/LASTDATABASE inspected, compiled *.ndx presence checked — never synthesizing Computer Setup sections). "
                + "Arguments: project_name (required single segment), switch_active_project (optional boolean, default false), accept_demo_mode (optional boolean, default false, Issue #82 / ADR-0025 Probe 4). Only switch_active_project:true ever modifies citect.ini, and then only the [CtEdit]RUN value, after a Snapshot Backup of citect.ini (paths returned in backups[]); default start modifies no ini keys. LASTDATABASE is inspected read-only and never written. "
                + "accept_demo_mode is fail-closed by default (false never enumerates or clicks any dialog). With true, during the bounded poll only windows owned by this invocation's owned PID set (launched PID + baseline-diff Runtime children) are inspected, and only the exact Demo Mode modal (#32770 'Error', Static containing 'No protection key found' and 'Demo Mode', Button 'OK' control ID 1) is clicked; any other owned modal is never clicked and fails the start with its captured class/title/text in details. demo_mode_accepted (boolean) is always reported in success data and failure details. "
                + "Launch honesty (ADR 0016 Lane C): no documented CLI starts Runtime for a named Project (the documented path is Citect Studio → Run), so the server attempts the documented form Citect32.exe -i\"<ini>\" and polls (bounded, Server adapter) for Runtime processes + a CtAPI connect. Success returns ok=true data {started:true, project_name, pids, ini_switched, backups, ini_path, attempted_form, demo_mode_accepted, launched_pid} and records session ownership for runtime_stop. Launch/preflight/ini failures are validation_failed with reason runtime_start_failed / runtime_preflight_failed / runtime_ini_switch_failed and details {attempted_form, ini_switched, backups, observed_processes, launched_pid, last_error, demo_mode_accepted, blockers?, unexpected_modal?} — if the ini WAS switched the details still report it, and a lingering launched pid is recorded (ownable via runtime_stop). Messages name the Studio Run next step. "
                + "Not gated by --allow-runtime-writes (that gate covers only runtime_write_tag/runtime_call_cicode). While Runtime runs, configuration/Cicode writes refuse with runtime_lockout.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "switch_active_project", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "accept_demo_mode", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeStart(arguments);
                });
        }
    }
}
