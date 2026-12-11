using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Topology
{
    /// <summary>
    /// One researched <c>provision_io_device</c> preset: the frozen DBF field
    /// values a preset writes for its <b>Board</b>, <b>Port</b>, and
    /// <b>IO Device</b> records. <c>SERVER</c>/<c>NAME</c> (and the IO Device
    /// <c>NUMBER</c>) are caller/computed values and are never part of a preset
    /// dictionary. Adding a preset in a later ticket is a data-only entry in
    /// <see cref="IoDevicePresetCatalog"/>: set
    /// <see cref="RequiresBoardPortChain"/> and the Board/Port field values,
    /// and the provisioning service ensures the full chain.
    /// </summary>
    public sealed class IoDevicePresetDefinition
    {
        public IoDevicePresetDefinition(
            string name,
            bool requiresBoardPortChain,
            IReadOnlyDictionary<string, object> boardFields,
            IReadOnlyDictionary<string, object> portFields,
            IReadOnlyDictionary<string, object> unitFields)
        {
            Name = name;
            RequiresBoardPortChain = requiresBoardPortChain;
            BoardFields = boardFields ?? new Dictionary<string, object>();
            PortFields = portFields ?? new Dictionary<string, object>();
            UnitFields = unitFields ?? new Dictionary<string, object>();
        }

        /// <summary>Canonical preset name returned in tool output (lower-case).</summary>
        public string Name { get; }

        /// <summary>
        /// True when the preset ensures a Board + Port chain before the IO
        /// Device. False for the boardless/portless memory preset, where
        /// supplying board/port names or overrides is a validation error.
        /// </summary>
        public bool RequiresBoardPortChain { get; }

        /// <summary>Preset Board (<c>boards.DBF</c>) fields, keyed by DBF field name; empty when boardless.</summary>
        public IReadOnlyDictionary<string, object> BoardFields { get; }

        /// <summary>Preset Port (<c>ports.DBF</c>) fields, keyed by DBF field name; empty when portless.</summary>
        public IReadOnlyDictionary<string, object> PortFields { get; }

        /// <summary>Preset IO Device (<c>units.DBF</c>) fields, keyed by DBF field name.</summary>
        public IReadOnlyDictionary<string, object> UnitFields { get; }
    }

    /// <summary>
    /// Frozen preset registry for <c>provision_io_device</c>. Values are
    /// researched from the installed Citect SCADA 2018 R2 definitions and
    /// fixtures (see the <c>memory_disk</c> entry); later tickets add
    /// Modbus/OPC entries here without changing the provisioning service.
    /// </summary>
    public static class IoDevicePresetCatalog
    {
        private static readonly Dictionary<string, IoDevicePresetDefinition> Presets =
            new Dictionary<string, IoDevicePresetDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                {
                    "memory_disk",
                    new IoDevicePresetDefinition(
                        "memory_disk",
                        requiresBoardPortChain: false,
                        boardFields: new Dictionary<string, object>(),
                        portFields: new Dictionary<string, object>(),
                        unitFields: new Dictionary<string, object>
                        {
                            // Persisted-memory IO Device (the Device
                            // Communications Wizard's persisted-memory type,
                            // and the documented successor to classic disk
                            // devices): PORT and ADDR are left blank,
                            // MEMORY=TRUE, PERSIST=TRUE. Installed help:
                            // "If a device is configured with Memory set to
                            // TRUE, the Port Name and Address fields can be
                            // left blank" (Add an I/O Device); the persisted
                            // memory wizard "creates a new I/O device with
                            // the Address and Port Name properties left
                            // blank, Memory set to TRUE, and Persist set to
                            // TRUE" (Persisted I/O Memory Mode). "You are
                            // not required to configure a board [or] port
                            // for a disk I/O device" (Configure a Disk I/O
                            // Device) and Diskdrv.dll reports "No card
                            // needed for disk driver". GENERIC is the
                            // documented protocol for a memory/disk device
                            // emulating no physical equipment (Disk I/O
                            // Device Setup; the wizard lists the Citect
                            // SCADA Generic Protocol for memory/disk
                            // selections), as in the Example fixture's
                            // GENERIC memory rows (SteelMillDisk,
                            // IODevInternal). MODE=Primary/PERSIST=TRUE
                            // match the shipped starter "Internal" memory
                            // device row. Classic disk devices instead set
                            // PORT=DISKDRV and ADDR=[RUN]:DSKDRV.DSK; those
                            // remain reachable through unit_overrides.
                            { "PROTOCOL", "GENERIC" },
                            { "PROTOCOLID", "GENERIC" },
                            { "MODE", "Primary" },
                            { "PORT", string.Empty },
                            { "ADDR", string.Empty },
                            { "MEMORY", "TRUE" },
                            { "PERSIST", "TRUE" }
                        })
                }
            };

        /// <summary>Canonical names of every registered preset, in registration order.</summary>
        public static IReadOnlyList<string> Names
        {
            get
            {
                List<string> names = new List<string>();
                foreach (IoDevicePresetDefinition preset in Presets.Values)
                {
                    names.Add(preset.Name);
                }

                return names;
            }
        }

        /// <summary>Looks up a preset by name, trimmed and case-insensitively.</summary>
        public static bool TryGet(string name, out IoDevicePresetDefinition definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            return Presets.TryGetValue(name.Trim(), out definition);
        }
    }
}
