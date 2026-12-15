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
    /// fixtures; see the per-entry evidence comments and
    /// <c>tests\CitechMcp.Tests\Fixtures\io-device-presets-evidence.txt</c>.
    /// Only portable frozen values live in a preset dictionary: identity
    /// keys (SERVER, NAME), the Port-to-Board and IO Device-to-Port links,
    /// and NUMBER are computed by the provisioning service. Fields absent
    /// from a preset dictionary are written blank on creation and are not
    /// conflict-checked on reuse (mirroring the ensured-vs-creation-only
    /// split of ticket #7); preset fields plus explicit overrides are the
    /// ensured (conflict-checked) set.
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
                            // Phase P live evidence (ticket #17): a Primary
                            // device without PRIORITY fails compile with
                            // E2100 "Primary IO device not found for the
                            // cluster" (and E2103 requires priority 1 for
                            // Primary devices). Starter "Internal"/"Cicode"
                            // and Example "Internal" all carry PRIORITY=1
                            // alongside MODE=Primary.
                            { "PRIORITY", "1" },
                            { "PORT", string.Empty },
                            { "ADDR", string.Empty },
                            { "MEMORY", "TRUE" },
                            { "PERSIST", "TRUE" }
                        })
                },
                {
                    "modbus_tcp",
                    new IoDevicePresetDefinition(
                        "modbus_tcp",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            // TCPIP board: Bin\EXPRBRD.DBF row TCPIP
                            // (TYPE=TCPIP, ADDR=0, rest blank) is the board
                            // row the Express Communications Wizard applies
                            // to every Modbus/TCP device (Bin\EXPRWIZ.DBF:
                            // COMM='Modbus/TCP (Ethernet)', BOARD=TCPIP).
                            // Installed help "Using Ethernet"
                            // (Using_a_Ethernet_Card.htm): "Check that the
                            // Boards configuration has TCP/IP as the Type,
                            // and the Address set to 0. The I/O Port,
                            // Interrupt and Special Opt can be left blank."
                            // Bin\HELP.DBF lists TCPIP under BOARDTYPE.
                            { "TYPE", "TCPIP" },
                            { "ADDR", "0" }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            // No frozen positive Port fields: for a TCPIP
                            // board the destination IP/port live in the
                            // Port Special Opt field ("-Ia -Pn -T", help
                            // Using_a_Ethernet_Card.htm and
                            // TCPIP_driver_special_options_reference.html),
                            // which is deployment-specific, so callers set
                            // it through port_overrides (OPTIONS). Serial
                            // fields (PORT, BAUD_RATE, DATA_BITS, STOP_BITS,
                            // PARITY) stay blank, as "Leave other fields
                            // blank" prescribes for Ethernet ports. The
                            // BOARD link field is computed from board_name.
                            { "OPTIONS", string.Empty }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            // Modbus over Ethernet TCP/IP is the MODNET
                            // driver, not the serial MODBUS driver:
                            // Bin\DriverReadMe\readme_MODBUS.html states
                            // "The MODBUS driver should be used for Modbus
                            // communication via RS232. To use Modbus over
                            // Ethernet TCP/IP, please search for the
                            // CitectSCADA driver called MODNET."
                            // Bin\EXPRWIZ.DBF generic row (Industry
                            // Standard Protocols, PROTOCOLID=1495,
                            // COMM='Modbus/TCP (Ethernet)', PROTOCOL=MODNET,
                            // BOARD=TCPIP, ADDRESS blank) freezes
                            // PROTOCOL/PROTOCOLID; Bin\PROTDIR.DBF maps TAG
                            // MODNET to file MODNET_1_1. MODE=Primary is
                            // the Bin\SUNITS.DBF form default (PRIMARY) and
                            // the documented default startup mode
                            // (Add_an_IO_Device.html, Primary). ADDR is
                            // blank: the TCP rows of EXPRWIZ.DBF carry no
                            // unit ADDRESS (the IP address lives in Port
                            // OPTIONS); a slave/unit id is deployment
                            // specific and reachable through
                            // unit_overrides (ADDR). PORT is computed from
                            // port_name. Ambiguity: model-specific variants
                            // MODNET20 (EXPRWIZ PROTOCOLID 203/1484...)
                            // and MODNET30 (1478...) exist; the generic
                            // MODNET/1495 row is the documented-default
                            // pick, switchable through unit_overrides.
                            // The remote TCP port is NOT frozen: install
                            // text documents only the generic TCPIP -Pn
                            // default (2222, Using_a_Ethernet_Card.htm);
                            // MODNET.chm could not be read on this machine
                            // (hh.exe decompile yields nothing), so no
                            // Modbus-specific port (e.g. 502) is asserted
                            // from install evidence - callers put the full
                            // "-I<ip> -P<n> -T" string in port_overrides.
                            { "PROTOCOL", "MODNET" },
                            { "PROTOCOLID", "1495" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                {
                    "opc",
                    new IoDevicePresetDefinition(
                        "opc",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            // OFSOPC board: Bin\EXPRBRD.DBF row OFSOPC
                            // (TYPE=OFSOPC, ADDR=0, rest blank);
                            // Bin\HELP.DBF lists OFSOPC under BOARDTYPE;
                            // Bin\EXPRWIZ.DBF PROTOCOLID 1396 row
                            // (Schneider-Electric OPC Factory Server,
                            // COMM=OFSOPC) specifies BOARD=OFSOPC. The
                            // generic OPC DA Client board (TYPE=OPC,
                            // EXPRBRD row OPC, EXPRWIZ PROTOCOLID
                            // 204/1252/1401) is the documented
                            // alternative reachable through
                            // board_overrides (TYPE=OPC).
                            { "TYPE", "OFSOPC" },
                            { "ADDR", "0" }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            // No frozen positive Port fields for the OPC
                            // board driver (EXPRBRD OPC/OFSOPC rows carry
                            // no Port/OPTIONS values; Bin\SPORTS.DBF form
                            // defaults are serial-oriented). OPTIONS is
                            // frozen blank here so a wizard-created port
                            // carrying driver options conflicts loudly
                            // instead of being silently adopted; serial
                            // fields stay blank on creation. The BOARD
                            // link field is computed from board_name.
                            { "OPTIONS", string.Empty }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            // OFSOPC is Schneider's OPC Factory Server
                            // client driver (Bin\DriverReadMe\
                            // readme_OFSOPC.html: "A special OPC Driver
                            // specifically designed to talk to the OPC
                            // Factory Server (OFS)"; the generic OPC
                            // driver "will continue to be offered for
                            // use with a broad range of OPC Servers").
                            // PROTOCOLID 1396 is the installed default:
                            // Config\citect.ini [CTEDIT]
                            // DefaultProtocolID=1396, and the
                            // EXPRWIZ.DBF row for 1396 froze
                            // PROTOCOL=OFSOPC / BOARD=OFSOPC. The shipped
                            // Example/ExampleSA fixture units use exactly
                            // PROTOCOL=OFSOPC + PROTOCOLID=1396 (Example:
                            // Internal, EnergyDev, RawMilk, Mixer;
                            // ExampleSA: PLC, LOCAL, EnergyDev).
                            // DRIVERID=OFS is the ExampleSA unit pattern
                            // (the Example project's older CONNSTRING=OFS
                            // rows are the pre-DRIVERID spelling; frozen
                            // as DRIVERID). MODE=Primary matches the
                            // ExampleSA OFSOPC rows and the SUNITS default.
                            // ADDR is blank: EXPRWIZ.DBF ADDRESS for 1396
                            // is the wizard placeholder
                            // 'Enter_PLC_Alias_here', i.e. a caller-specific
                            // PLC alias supplied through unit_overrides
                            // (ADDR), not a freezable value. MEMORY/PERSIST
                            // are deliberately absent: every fixture OFSOPC
                            // row is a MEMORY=TRUE emulation (boardless by
                            // the memory exemption); a real OFSOPC device
                            // leaves MEMORY blank (FALSE default, see
                            // Add_an_IO_Device.html). PORT is computed
                            // from port_name.
                            { "PROTOCOL", "OFSOPC" },
                            { "PROTOCOLID", "1396" },
                            { "DRIVERID", "OFS" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                // ------------------------------------------------------
                // V4.1 Track 1 presets (Issue #81), locked verbatim by the
                // Phase-0 Spike (ADR-0025 Probe 1, 2026-12-15): every tuple
                // below compiled clean (0-row Errlog) on Citect SCADA 2018
                // R2 with MODE=Primary, PRIORITY=1, board ADDR=0 and port
                // PORT="" unless overridden. UNITS.DBF carries PROTOCOLID
                // in every live header, so it is set for every preset.
                // ------------------------------------------------------
                {
                    "opc_ua",
                    new IoDevicePresetDefinition(
                        "opc_ua",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            // EXPRBRD OPCUA row; EXPRWIZ 1600 (OPCUA board,
                            // placeholder Enter_OPC_UA_SERVER_URL_here).
                            { "TYPE", "OPCUA" },
                            { "ADDR", "0" },
                            { "OPTIONS", string.Empty }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            { "OPTIONS", string.Empty }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            // ADDR is the server URL (e.g.
                            // opc.tcp://127.0.0.1:4840), supplied by the
                            // caller through unit_overrides.ADDR.
                            { "PROTOCOL", "OPCUA" },
                            { "PROTOCOLID", "1600" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                {
                    "siemens_s7",
                    new IoDevicePresetDefinition(
                        "siemens_s7",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            // EXPRBRD S7NT row carries OPTIONS=S7ONLINE.
                            { "TYPE", "S7NT" },
                            { "ADDR", "0" },
                            { "OPTIONS", "S7ONLINE" }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            // EXPRWIZ 1001 port OPTIONS=VFD1.
                            { "OPTIONS", "VFD1" }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            // Default S7NT/1001. The S7NT300 (1003) and
                            // S7NT400 (1006) variants share this board/port
                            // and stay reachable through unit_overrides
                            // (PROTOCOL + PROTOCOLID); ADDR is the SoftNet
                            // connection name from unit_overrides.
                            { "PROTOCOL", "S7NT" },
                            { "PROTOCOLID", "1001" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                {
                    "siemens_s7_tcp",
                    new IoDevicePresetDefinition(
                        "siemens_s7_tcp",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            { "TYPE", "S7TCP" },
                            { "ADDR", "0" },
                            { "OPTIONS", string.Empty }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            { "OPTIONS", string.Empty }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            // EXPRWIZ 9998; ADDR is the PLC IP supplied
                            // through unit_overrides.ADDR.
                            { "PROTOCOL", "S7TCP" },
                            { "PROTOCOLID", "9998" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                {
                    "ab_controllogix",
                    new IoDevicePresetDefinition(
                        "ab_controllogix",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            { "TYPE", "ABCLX" },
                            { "ADDR", "0" },
                            { "OPTIONS", string.Empty }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            // Blank exactly like EXPRWIZ 1316. Port/board
                            // names are used as supplied (never case-folded):
                            // mixed-case ABCLX port names once caused
                            // "no variables detected" (ADR-0025 Probe 1).
                            { "OPTIONS", string.Empty }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            { "PROTOCOL", "ABCLX" },
                            { "PROTOCOLID", "1316" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                {
                    "ab_slc",
                    new IoDevicePresetDefinition(
                        "ab_slc",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            // ABTCP500 rides the generic TCPIP board
                            // (EXPRWIZ 23, BOARD=TCPIP).
                            { "TYPE", "TCPIP" },
                            { "ADDR", "0" },
                            { "OPTIONS", string.Empty }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            // Frozen blank (deployment IP, mirroring
                            // modbus_tcp): caller sets "-I<ip> -P<port> -T"
                            // through port_overrides.OPTIONS.
                            { "OPTIONS", string.Empty }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            { "PROTOCOL", "ABTCP500" },
                            { "PROTOCOLID", "23" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                {
                    "dnp3",
                    new IoDevicePresetDefinition(
                        "dnp3",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            // Ethernet default per Probe 1 (EXPRWIZ 1303,
                            // BOARD=TCPIP); the Serial COMX/1117 form stays
                            // reachable through board/port overrides.
                            { "TYPE", "TCPIP" },
                            { "ADDR", "0" },
                            { "OPTIONS", string.Empty }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            // Frozen blank: caller sets "-I<ip> -P<port> -T"
                            // through port_overrides.OPTIONS.
                            { "OPTIONS", string.Empty }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            // ADDR is the numeric DNP3 station address,
                            // supplied through unit_overrides.ADDR.
                            { "PROTOCOL", "DNPR" },
                            { "PROTOCOLID", "1303" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
                        })
                },
                {
                    "snmp",
                    new IoDevicePresetDefinition(
                        "snmp",
                        requiresBoardPortChain: true,
                        boardFields: new Dictionary<string, object>
                        {
                            { "TYPE", "SNMPII" },
                            { "ADDR", "0" },
                            { "OPTIONS", string.Empty }
                        },
                        portFields: new Dictionary<string, object>
                        {
                            // Verbatim EXPRWIZ 1180.
                            { "OPTIONS", "snmpvars.dbf" }
                        },
                        unitFields: new Dictionary<string, object>
                        {
                            // ADDR is "<ip> <community>" (e.g.
                            // "127.0.0.1 public") supplied through
                            // unit_overrides.ADDR.
                            { "PROTOCOL", "SNMPII" },
                            { "PROTOCOLID", "1180" },
                            { "MODE", "Primary" },
                            { "PRIORITY", "1" },
                            { "ADDR", string.Empty }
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
