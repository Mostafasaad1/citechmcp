using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>provision_io_device</c>: ensures one <b>IO Device</b> record from a
    /// researched driver preset in a single all-or-nothing batch behind the
    /// standard write guards (one lock, one Snapshot Backup set with a shared
    /// operation_id, atomic swap, stale .ndx removal). <c>memory_disk</c> is a
    /// boardless/portless persisted-memory device (GENERIC protocol,
    /// MEMORY=TRUE, PERSIST=TRUE, blank PORT/ADDR) whose <c>SERVER</c> names
    /// an existing <b>Computer</b>. <c>modbus_tcp</c> (MODNET over a TCPIP
    /// board) and <c>opc</c> (OFSOPC over an OFSOPC board) ensure the full
    /// Board -&gt; Port -&gt; IO Device chain: the <b>Board</b> and <b>Port</b>
    /// identity keys are the (SERVER, NAME) pairs, the Port links to the
    /// Board, and the IO Device links to the Port. Identical existing rows
    /// are reused per table with no write, missing rows are created, and a
    /// same-key row with conflicting specified-field values fails the whole
    /// batch listing the conflicts. <c>unit_overrides</c>,
    /// <c>board_overrides</c>, and <c>port_overrides</c> (keyed by their
    /// table's DBF field names) win over preset values. Omitting
    /// <c>preset</c> (or passing null/empty) selects raw mode for an
    /// unpreset driver: no preset defaults apply, every non-identity field
    /// comes from the overrides objects, and the result reports
    /// <c>preset: "raw"</c>.
    /// </summary>
    public static class ProvisionIoDeviceTool
    {
        public const string ToolName = "provision_io_device";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Provision one IO Device from a driver preset (or raw, preset-less field overrides for an unpreset driver), ensure-style, in one call. "
                + "Arguments: project_name, io_device_name, computer_name (the existing Computer used as the IO Device SERVER), "
                + "optional preset (\"memory_disk\", \"modbus_tcp\", or \"opc\"; absent/null/empty selects raw mode and the result reports preset \"raw\"), "
                + "optional number (else the next unused NUMBER across the Project's IO Devices, max + 1), "
                + "optional unit_overrides object keyed by units.DBF field names (validated against the live header; wins over preset values and is the only field source in raw mode; SERVER/NAME/NUMBER are rejected there - use computer_name/io_device_name/number). "
                + "The memory_disk preset is boardless/portless: it creates no Board or Port row, and supplying board_name, port_name, board_overrides, or port_overrides is a validation error. "
                + "The modbus_tcp and opc presets require board_name and port_name: they ensure Board (SERVER=computer_name) -> Port (SERVER + BOARD=board_name) -> IO Device (SERVER + PORT=port_name) in one guarded batch, and accept optional board_overrides/port_overrides objects keyed by boards.DBF/ports.DBF field names (validated against the live headers; win over preset values; the identity/link fields SERVER/NAME on boards and SERVER/NAME/BOARD on ports are rejected there - use computer_name/board_name/port_name). "
                + "Raw mode: supplying both board_name and port_name ensures the same Board -> Port -> IO Device chain with every Board/Port/IO Device field taken from board_overrides/port_overrides/unit_overrides (no preset defaults; identity/link fields still derive from computer_name/board_name/port_name/io_device_name, a raw Board needs TYPE, a raw IO Device needs PROTOCOL); supplying neither name ensures the IO Device only (board/port overrides are then rejected); supplying exactly one name is a validation error listing the missing one. "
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
                    { "required", new List<object> { "project_name", "io_device_name", "computer_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).ProvisionIoDevice(arguments);
                });
        }
    }
}
