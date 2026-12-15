using System.Collections.Generic;
using CitechMcp.Core.Runtime;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>configure_computer_setup</c> (ticket #40, ADR-0018 Spike A;
    /// Issue #80 extends it with opt-in networked mode):
    /// automates the machine-local Computer Setup sections of
    /// <c>Citect.ini</c> for a validated single-machine standalone
    /// Project (the strict default), replacing the manual Computer
    /// Setup Wizard clicks.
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
                "Write the automated Computer Setup sections to Citect.ini for one Project, derived from its live Topology tables. Standalone is the strict ADR-0018 Spike A default: [General]MultiProcess=1, [LAN]TCPIP=0, [Server]AutoLoginMode=1, the [CtEdit] RUN/LASTDATABASE/LASTDATABASEPATH/LASTSETUPPATH project keys, the [Client] server-and-control keys, and one section per live local server row (Alarm/IOServer/Trend/Report) with StartupCode derived from param.DBF across the own Project and its Include chain. "
                + "Arguments: project_name, optional dry_run (default false). Opt-in networked mode (topology_mode:\"networked\", Issue #80 extends ADR-0018): computer_role (\"server_and_client\"|\"control_client\"|\"view_only\", required), local_computer (live COMPUTER.DBF name resolving DNSNAME) or local_netaddr (mutually exclusive; exactly one required for server_and_client and rejected for pure clients), and optional clusters[] (subset of live CLUSTER.DBF names; defaults to all live clusters in table order). Networked mode writes [LAN]TCPIP=1, [Client]ComputerRole=0|1|2, PartOfTrustedNetwork=1 for server_and_client (0 for pure clients), AutoLoginMode only for server_and_client, Clusters=<comma-joined selected>, and per-server sections only for rows whose NETADDR matches the local host in the selected clusters (Primary and Standby both allowed; zero matches fails validation); control_client/view_only emit [Client] only. "
                + "Standalone validation fails fast (validation_failed, no writes) unless there is exactly 1 Cluster, no Standby/Secondary server MODE, every server CLUSTER is blank or the single Cluster, and every server NETADDR and Computer DNSNAME is local (blank/localhost/machine/loopback/local NIC); starter projects with two local computer/scanner rows are accepted. Passing a pure-client computer_role in standalone mode fails validation. "
                + "Enforces the System Project block, Studio Lockout, Runtime Lockout, and --user-root/CITECHMCP_USER_ROOT INI isolation (never the host production registry INI), preserves UTF-8 BOMs plus all unrelated sections/comments, and clears a machine-local [Page]Startup only when param.DBF defines a non-empty (Page, Startup). "
                + "dry_run:true returns {dry_run:true, ini_path, cluster, topology_mode, computer_role, clusters, local_netaddr, servers, startup_page_from_param, changes:[{section,key,before,after}], change_count, backups:[]} with zero writes/backups; live mode takes a Snapshot Backup, swaps atomically, and returns operation_id plus backups. An already-converged INI returns changes:[] with no rewrite or backup.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "dry_run", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "topology_mode", new Dictionary<string, object> { { "type", "string" } } },
                            { "computer_role", new Dictionary<string, object> { { "type", "string" } } },
                            { "local_computer", new Dictionary<string, object> { { "type", "string" } } },
                            { "local_netaddr", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "clusters", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } }
                                }
                            }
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
