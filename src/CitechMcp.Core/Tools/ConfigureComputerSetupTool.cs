using System.Collections.Generic;
using CitechMcp.Core.Runtime;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>configure_computer_setup</c> (ticket #40, ADR-0018 Spike A):
    /// automates the machine-local Computer Setup sections of
    /// <c>Citect.ini</c> for a validated single-machine standalone
    /// Project, replacing the manual Computer Setup Wizard clicks.
    /// Validates exactly one Cluster, Primary-only server modes bound to
    /// that cluster at local addresses, enforces Studio/Runtime Lockout,
    /// resolves the INI through the shared isolated store, supports
    /// <c>dry_run</c> with the exact key-level diff, and otherwise takes
    /// a Snapshot Backup before the atomic surgical swap.
    /// </summary>
    public static class ConfigureComputerSetupTool
    {
        public const string ToolName = "configure_computer_setup";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Write the automated standalone Computer Setup sections to Citect.ini for one Project, derived from its live Topology tables (Spike A contract): [General]MultiProcess=1, [LAN]TCPIP=0, [Server]AutoLoginMode=1, the [CtEdit] RUN/LASTDATABASE/LASTDATABASEPATH/LASTSETUPPATH project keys, the [Client] server-and-control keys, and one section per live local server row (Alarm/IOServer/Trend/Report) with StartupCode derived from param.DBF across the own Project and its Include chain. "
                + "Arguments: project_name, optional dry_run (default false). "
                + "Validation fails fast (validation_failed, no writes) unless there is exactly 1 Cluster, no Standby/Secondary server MODE, every server CLUSTER is blank or the single Cluster, and every server NETADDR and Computer DNSNAME is local (blank/localhost/machine/loopback/local NIC); starter projects with two local computer/scanner rows are accepted. "
                + "Enforces the System Project block, Studio Lockout, Runtime Lockout, and --user-root/CITECHMCP_USER_ROOT INI isolation (never the host production registry INI), preserves UTF-8 BOMs plus all unrelated sections/comments, and clears a machine-local [Page]Startup only when param.DBF defines a non-empty (Page, Startup). "
                + "dry_run:true returns {dry_run:true, ini_path, cluster, servers, startup_page_from_param, changes:[{section,key,before,after}], change_count, backups:[]} with zero writes/backups; live mode takes a Snapshot Backup, swaps atomically, and returns operation_id plus backups. An already-converged INI returns changes:[] with no rewrite or backup.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "dry_run", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new ComputerSetupService(context).ConfigureComputerSetup(arguments);
                });
        }
    }
}
