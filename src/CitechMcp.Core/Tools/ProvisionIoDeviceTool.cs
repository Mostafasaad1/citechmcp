using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>provision_io_device</c>: ensures one <b>IO Device</b> record from a
    /// researched driver preset in a single all-or-nothing batch behind the
    /// standard write guards (one lock, one Snapshot Backup set with a shared
    /// operation_id, atomic swap, stale .ndx removal). The only preset in
    /// this ticket is <c>memory_disk</c>: a boardless/portless
    /// persisted-memory device (GENERIC protocol, MEMORY=TRUE, PERSIST=TRUE,
    /// blank PORT/ADDR) whose <c>SERVER</c> names an existing <b>Computer</b>.
    /// Identical existing rows are reused with no write, missing rows are
    /// created, and a same-key row with conflicting specified-field values
    /// fails the whole batch listing the conflicts. <c>unit_overrides</c>
    /// (keyed by units.DBF field names) win over preset values.
    /// </summary>
    public static class ProvisionIoDeviceTool
    {
        public const string ToolName = "provision_io_device";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Provision one IO Device from a driver preset, ensure-style, in one call. "
                + "Arguments: project_name, preset (only \"memory_disk\" in this version), io_device_name, computer_name (the existing Computer used as the IO Device SERVER), "
                + "optional number (else the next unused NUMBER across the Project's IO Devices, max + 1), "
                + "optional unit_overrides object keyed by units.DBF field names (validated against the live header; wins over preset values; SERVER/NAME/NUMBER are rejected there - use computer_name/io_device_name/number). "
                + "The memory_disk preset is boardless/portless: it creates no Board or Port row, and supplying board_name, port_name, board_overrides, or port_overrides is a validation error. "
                + "A same-key record with conflicting values fails the whole batch before any write, listing conflicts; identical records are reused with no write. "
                + "Enforces System Project block, Studio Lockout, per-Project write lock, Snapshot Backup, atomic swap, and stale .ndx removal.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "preset", new Dictionary<string, object> { { "type", "string" } } },
                            { "io_device_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "computer_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "board_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "port_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "number", new Dictionary<string, object> { { "type", "integer" } } },
                            { "unit_overrides", new Dictionary<string, object> { { "type", "object" } } },
                            { "board_overrides", new Dictionary<string, object> { { "type", "object" } } },
                            { "port_overrides", new Dictionary<string, object> { { "type", "object" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "preset", "io_device_name", "computer_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).ProvisionIoDevice(arguments);
                });
        }
    }
}
