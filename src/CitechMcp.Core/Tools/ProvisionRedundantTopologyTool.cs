using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>provision_redundant_topology</c> (Issue #80, V4.1 Track 3):
    /// provisions production-shaped Redundant Topologies in one
    /// all-or-nothing guarded DBF batch — one or more Clusters, multiple
    /// Computers with explicit DNSNAME bindings, Primary/Standby Server
    /// pairs across SCANNER/ALMSRV/TRNSRV/REPSRV (NETADDR resolved from
    /// the referenced Computer, conflict-free scanner PORT allocation
    /// per NETADDR), and optional Primary/Standby IO Device pairs sharing
    /// one NUMBER with PRIORITY=1/2 and MODE=Primary/Standby.
    /// </summary>
    public static class ProvisionRedundantTopologyTool
    {
        public const string ToolName = "provision_redundant_topology";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Provision a redundant/multi-Cluster Topology in one Project in a single all-or-nothing guarded DBF batch (one lock, one Snapshot Backup set with a shared operation_id, atomic swap, stale .ndx removal); identical existing rows are reused with zero writes and same-key rows with conflicting specified values fail the whole batch before any write. "
                + "Arguments: project_name, clusters[] ({name, comment?}; non-empty, unique names), computers[] ({name, dns_name, comment?}; non-empty, unique names, non-empty dns_name), servers[] ({role: \"io\"|\"alarm\"|\"trend\"|\"report\", cluster, name, computer_name, mode: \"Primary\"|\"Standby\" (default \"Primary\"), port?, allow_rpc?, comment?}; non-empty). "
                + "Every server cluster must exist in clusters[] or live CLUSTER.DBF and every computer_name in computers[] or live COMPUTER.DBF; NETADDR resolves from the Computer DNSNAME. Alarm/Trend/Report allow at most one Primary and one Standby per (cluster, role), within the batch and combined with live rows. IO (SCANNER) ports are allocated conflict-free per NETADDR when port is omitted (blank/2082 if unused, else 2279, else next free >= 2083); an explicit port colliding on the same NETADDR fails validation. "
                + "Optional io_device_pairs[] ({name, preset?, primary_computer, primary_board?, primary_port?, standby_computer?, standby_board?, standby_port?, number?, primary_unit_overrides?, standby_unit_overrides?, primary_board_overrides?, standby_board_overrides?, primary_port_overrides?, standby_port_overrides?}) creates the Primary UNITS row (PRIORITY=1, MODE=Primary) and, when standby_computer is given, the Standby row (PRIORITY=2, MODE=Standby) with the same NAME and NUMBER, linked to each host's Board/Port for chain presets; primary and standby computers must be distinct and have IO Server rows. Presets are the shared provision_io_device catalog (memory_disk, modbus_tcp, opc, opc_ua, siemens_s7, siemens_s7_tcp, ab_controllogix, ab_slc, dnp3, snmp; omit preset for raw mode, e.g. third-party IEC61850 drivers); creating a new TYPE=TCPIP ADDR=0 board beside a different-named TCPIP/0 board on one server succeeds with a non-blocking reuse warning. "
                + "Returns {project_name, operation_id, backups, clusters, computers, servers, io_device_pairs, created_count, reused_count}. Enforces the System Project block, Studio Lockout, Runtime Lockout, and the per-Project write lock.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "clusters", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    {
                                        "items", new Dictionary<string, object>
                                        {
                                            { "type", "object" },
                                            {
                                                "properties", new Dictionary<string, object>
                                                {
                                                    { "name", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "comment", new Dictionary<string, object> { { "type", "string" } } }
                                                }
                                            },
                                            { "required", new List<object> { "name" } },
                                            { "additionalProperties", false }
                                        }
                                    }
                                }
                            },
                            {
                                "computers", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    {
                                        "items", new Dictionary<string, object>
                                        {
                                            { "type", "object" },
                                            {
                                                "properties", new Dictionary<string, object>
                                                {
                                                    { "name", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "dns_name", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "comment", new Dictionary<string, object> { { "type", "string" } } }
                                                }
                                            },
                                            { "required", new List<object> { "name", "dns_name" } },
                                            { "additionalProperties", false }
                                        }
                                    }
                                }
                            },
                            {
                                "servers", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    {
                                        "items", new Dictionary<string, object>
                                        {
                                            { "type", "object" },
                                            {
                                                "properties", new Dictionary<string, object>
                                                {
                                                    { "role", new Dictionary<string, object> { { "type", "string" }, { "enum", new List<object> { "io", "alarm", "trend", "report" } } } },
                                                    { "cluster", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "name", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "computer_name", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "mode", new Dictionary<string, object> { { "type", "string" }, { "enum", new List<object> { "Primary", "Standby" } } } },
                                                    { "port", new Dictionary<string, object> { { "type", "integer" } } },
                                                    { "allow_rpc", new Dictionary<string, object> { { "type", "boolean" } } },
                                                    { "comment", new Dictionary<string, object> { { "type", "string" } } }
                                                }
                                            },
                                            { "required", new List<object> { "role", "cluster", "name", "computer_name" } },
                                            { "additionalProperties", false }
                                        }
                                    }
                                }
                            },
                            {
                                "io_device_pairs", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    {
                                        "items", new Dictionary<string, object>
                                        {
                                            { "type", "object" },
                                            {
                                                "properties", new Dictionary<string, object>
                                                {
                                                    { "name", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "preset", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "primary_computer", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "primary_board", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "primary_port", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "standby_computer", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "standby_board", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "standby_port", new Dictionary<string, object> { { "type", "string" } } },
                                                    { "number", new Dictionary<string, object> { { "type", "integer" } } },
                                                    { "primary_unit_overrides", new Dictionary<string, object> { { "type", "object" } } },
                                                    { "standby_unit_overrides", new Dictionary<string, object> { { "type", "object" } } },
                                                    { "primary_board_overrides", new Dictionary<string, object> { { "type", "object" } } },
                                                    { "standby_board_overrides", new Dictionary<string, object> { { "type", "object" } } },
                                                    { "primary_port_overrides", new Dictionary<string, object> { { "type", "object" } } },
                                                    { "standby_port_overrides", new Dictionary<string, object> { { "type", "object" } } }
                                                }
                                            },
                                            { "required", new List<object> { "name", "primary_computer" } },
                                            { "additionalProperties", false }
                                        }
                                    }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "clusters", "computers", "servers" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).ProvisionRedundantTopology(arguments);
                });
        }
    }
}
