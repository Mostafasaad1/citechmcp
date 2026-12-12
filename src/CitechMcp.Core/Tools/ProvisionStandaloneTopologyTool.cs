using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>provision_standalone_topology</c>: ensures one <b>Cluster</b>, one
    /// <b>Computer</b>, one each Alarm/Trend/Report <b>Server</b> record
    /// (<c>&lt;Role&gt;Server1</c>, Primary), and the <b>IO Server</b>
    /// (SCANNER) record named after the Computer — the compiler requires
    /// every <c>UNITS.SERVER</c> value in the IO-servers table (live
    /// ticket #17 Phase P: W1037/E2100) — in a single all-or-nothing batch
    /// behind the standard write guards (one lock, one Snapshot Backup set
    /// with a shared operation_id, atomic swaps, stale .ndx removal).
    /// Identical existing rows are reused with no write to their table,
    /// missing rows are created, and a same-key row with conflicting
    /// ensured-field values fails the whole batch listing the conflicts.
    /// No Board, Port, or IO Device is created.
    /// </summary>
    public static class ProvisionStandaloneTopologyTool
    {
        public const string ToolName = "provision_standalone_topology";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Ensure standalone Topology in one Project: exactly one Cluster, one Computer, one each Alarm/Trend/Report Server record (Primary), and the IO Server (SCANNER) record named after the Computer, reusing identical existing rows and creating missing rows. "
                + "Arguments: project_name, cluster_name, computer_name, optional dns_name (default \"localhost\"), optional alarm_server_name/trend_server_name/report_server_name (defaults AlarmServer1/TrendServer1/ReportServer1). "
                + "A same-key record with conflicting values fails the whole batch before any write, listing conflicts per record. Creates no Board, Port, or IO Device. "
                + "Enforces System Project block, Studio Lockout, per-Project write lock, Snapshot Backup, atomic swap, and stale .ndx removal.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "cluster_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "computer_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "dns_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "alarm_server_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "trend_server_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "report_server_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "cluster_name", "computer_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).ProvisionStandaloneTopology(arguments);
                });
        }
    }
}
