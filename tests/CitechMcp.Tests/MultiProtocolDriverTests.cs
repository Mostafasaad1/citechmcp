using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Topology;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Issue #81 (V4.1 Track 1): Phase-0-locked multi-protocol driver
    /// presets for <c>provision_io_device</c> / <c>provision_redundant_topology</c>
    /// plus the pure offline non-blocking <c>ProtocolAddressValidator</c>
    /// wired into <c>bulk_upsert_variable_tags</c>, <c>import_io_list</c>
    /// (including the <c>S7NT</c> TIA address alignment) and
    /// <c>audit_project</c>. Strictly offline: fake host, temp fixture copies.
    /// </summary>
    public sealed class MultiProtocolDriverTests : IDisposable
    {
        private const string ProjectName = "TestProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public MultiProtocolDriverTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpMultiProtocolTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _projectDirectory = Path.Combine(_userRoot, ProjectName);
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildProject();

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[ProjectName] = _projectDirectory;
            _host.Projects["System"] = _projectDirectory;

            _registry = new ToolRegistry();
            _registry.Register(ListRecordsTool.CreateDefinition());
            _registry.Register(UpsertRecordTool.CreateDefinition());
            _registry.Register(ProvisionIoDeviceTool.CreateDefinition());
            _registry.Register(ProvisionRedundantTopologyTool.CreateDefinition());
            _registry.Register(BulkUpsertVariableTagsTool.CreateDefinition());
            _registry.Register(QueryVariableTagsTool.CreateDefinition());
            _registry.Register(ImportIoListTool.CreateDefinition());
            _registry.Register(AuditProjectTool.CreateDefinition());

            _context = new ToolContext(_host, new FakeGraphicsBuilderBridge(), null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory
            };
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        // --------------------------------------------------------------
        // Fixture project (captured headers, crafted protocol units/tags)
        // --------------------------------------------------------------

        private void BuildProject()
        {
            string fixture = LocateFixtureDirectory();
            foreach (string file in Directory.GetFiles(fixture))
            {
                File.Copy(file, Path.Combine(_projectDirectory, Path.GetFileName(file)));
            }

            RewriteTable(_projectDirectory, "cluster.DBF",
                Row(Tuple.Create("NAME", "Cluster1"), Tuple.Create("COMMENT", string.Empty)));
            RewriteTable(_projectDirectory, "computer.DBF",
                Row(Tuple.Create("NAME", "LocalComputer"),
                    Tuple.Create("COMMENT", "local"),
                    Tuple.Create("DNSNAME", "localhost")));

            RewriteTable(_projectDirectory, "units.DBF",
                UnitRow("ModbusDev", "1", "MODNET", "1495"),
                UnitRow("S7NtDev", "2", "S7NT", "1001"),
                UnitRow("S7TcpDev", "3", "S7TCP", "9998"),
                UnitRow("OpcUaDev", "4", "OPCUA", "1600"),
                UnitRow("AbClxDev", "5", "ABCLX", "1316"),
                UnitRow("AbSlcDev", "6", "ABTCP500", "23"),
                UnitRow("DnpDev", "7", "DNPR", "1303"),
                UnitRow("SnmpDev", "8", "SNMPII", "1180"),
                UnitRow("MemDev", "9", "GENERIC", "GENERIC"),
                UnitRow("OpcDev", "10", "OFSOPC", "1396"));

            RewriteTable(_projectDirectory, "variable.DBF",
                VarRow("GoodModbus", "INT", "ModbusDev", "40001"),
                VarRow("BadS7Tag", "INT", "S7NtDev", "DB10,REAL4"),
                VarRow("GoodS7Tag", "INT", "S7NtDev", "DB10,6"),
                VarRow("BadOpcUaTag", "REAL", "OpcUaDev", "not-a-nodeid"),
                VarRow("MemTag1", "INT", "MemDev", "Mem1"),
                VarRow("OpTag1", "STRING", "OpcDev", "SomeOPCItem"));

            RewriteTable(_projectDirectory, "digalm.DBF");
            RewriteTable(_projectDirectory, "anaalm.DBF");
            RewriteTable(_projectDirectory, "advalm.DBF");
            RewriteTable(_projectDirectory, "Trend.dbf");
            RewriteTable(_projectDirectory, "category.DBF",
                Row(Tuple.Create("CATEGORY", "1"), Tuple.Create("COMMENT", "cat one")));
            RewriteTable(_projectDirectory, "param.DBF");
            RewriteTable(_projectDirectory, "pages.DBF");
            WriteIncludeDbf(_projectDirectory);

            // MASTER.DBF registry for the audit path (Redundant-tests pattern).
            string userRootFixture = Path.Combine(Path.GetDirectoryName(fixture), "user-root", "MASTER.DBF");
            File.Copy(userRootFixture, Path.Combine(_userRoot, "MASTER.DBF"));
            RewriteTable(_userRoot, "MASTER.DBF",
                Row(Tuple.Create("NAME", ProjectName),
                    Tuple.Create("PATH", _projectDirectory + "\\")));
        }

        private static Dictionary<string, string> Row(params Tuple<string, string>[] fields)
        {
            Dictionary<string, string> row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string> field in fields)
            {
                row[field.Item1] = field.Item2;
            }

            return row;
        }

        private static Dictionary<string, string> UnitRow(string name, string number, string protocol, string protocolId)
        {
            return Row(
                Tuple.Create("SERVER", "LocalComputer"),
                Tuple.Create("NAME", name),
                Tuple.Create("NUMBER", number),
                Tuple.Create("PROTOCOL", protocol),
                Tuple.Create("PROTOCOLID", protocolId),
                Tuple.Create("MODE", "Primary"),
                Tuple.Create("PRIORITY", "1"),
                Tuple.Create("PORT", string.Empty),
                Tuple.Create("ADDR", string.Empty),
                Tuple.Create("MEMORY", string.Equals(protocol, "GENERIC", StringComparison.OrdinalIgnoreCase) ? "TRUE" : string.Empty));
        }

        private static Dictionary<string, string> VarRow(string name, string type, string unit, string addr)
        {
            return Row(
                Tuple.Create("NAME", name),
                Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", addr),
                Tuple.Create("CLUSTER", "Cluster1"));
        }

        private static void RewriteTable(string directory, string fileName, params Dictionary<string, string>[] rows)
        {
            string path = Path.Combine(directory, fileName);
            DbfTableFile table = DbfTableFile.ReadFromFile(path);
            table.Records.Clear();
            int index = 0;
            foreach (Dictionary<string, string> row in rows)
            {
                byte[] raw = table.CreateBlankRecordBytes();
                foreach (KeyValuePair<string, string> entry in row)
                {
                    DbfFieldDefinition field = table.FindField(entry.Key);
                    Assert.NotNull(field);
                    table.ApplyFieldValue(raw, field, entry.Value);
                }

                table.Records.Add(new DbfRecord(index, false, raw, table.DecodeRecord(raw)));
                index++;
            }

            File.WriteAllBytes(path, table.ToBytes());
        }

        private static byte[] CraftIncludeBytes(IList<string> includeNames)
        {
            const int headerLength = 97;
            const int recordLength = 113;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(includeNames.Count), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                WriteFieldDescriptor(stream, "NAME", 64);
                WriteFieldDescriptor(stream, "COMMENT", 48);
                stream.WriteByte(0x0D);
                foreach (string name in includeNames)
                {
                    stream.WriteByte(0x20);
                    WritePadded(stream, name, 64);
                    WritePadded(stream, string.Empty, 48);
                }

                stream.WriteByte(0x1A);
                return stream.ToArray();
            }
        }

        private static void WriteFieldDescriptor(Stream stream, string name, int width)
        {
            byte[] descriptor = new byte[32];
            byte[] nameBytes = Encoding.ASCII.GetBytes(name);
            Array.Copy(nameBytes, 0, descriptor, 0, nameBytes.Length);
            descriptor[11] = (byte)'C';
            descriptor[16] = (byte)width;
            stream.Write(descriptor, 0, descriptor.Length);
        }

        private static void WritePadded(Stream stream, string value, int width)
        {
            byte[] bytes = Encoding.GetEncoding(1252).GetBytes(value);
            stream.Write(bytes, 0, Math.Min(bytes.Length, width));
            for (int i = Math.Min(bytes.Length, width); i < width; i++)
            {
                stream.WriteByte((byte)' ');
            }
        }

        private static void WriteIncludeDbf(string projectDirectory)
        {
            File.WriteAllBytes(
                Path.Combine(projectDirectory, "INCLUDE.DBF"),
                CraftIncludeBytes(new List<string>()));
        }

        private static string LocateFixtureDirectory()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = Path.Combine(directory, "tests", "CitechMcp.Tests", "Fixtures", "minimal-project");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                if (File.Exists(Path.Combine(directory, "CitechMcp.sln")))
                {
                    throw new Xunit.Sdk.XunitException("Fixture directory not found under solution root: " + candidate);
                }

                DirectoryInfo parent = Directory.GetParent(directory);
                directory = parent != null ? parent.FullName : null;
            }

            throw new Xunit.Sdk.XunitException("Could not locate the minimal-project fixture directory.");
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private static Dictionary<string, object> Args(params object[] nameValues)
        {
            Dictionary<string, object> args = new Dictionary<string, object>();
            for (int i = 0; i + 1 < nameValues.Length; i += 2)
            {
                args[(string)nameValues[i]] = nameValues[i + 1];
            }

            return args;
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Code + ": " + result.Error.Message);
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> ErrorDetailsOf(ToolResult result)
        {
            Assert.False(result.Ok, "Expected failure but call succeeded.");
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static List<object> ListOf(Dictionary<string, object> data, string key)
        {
            return Assert.IsType<List<object>>(data[key]);
        }

        private static List<Dictionary<string, object>> EntriesOf(Dictionary<string, object> data, string key)
        {
            return ListOf(data, key).Cast<Dictionary<string, object>>().ToList();
        }

        private static List<Dictionary<string, object>> IssuesOf(Dictionary<string, object> details)
        {
            return ListOf(details, "issues").Cast<Dictionary<string, object>>().ToList();
        }

        private static List<string> EnvelopeWarningsOf(ToolResult result)
        {
            return result.Warnings != null ? result.Warnings.ToList() : new List<string>();
        }

        private static List<string> DataWarningsOf(Dictionary<string, object> data)
        {
            List<string> warnings = new List<string>();
            object raw;
            if (data.TryGetValue("warnings", out raw) && raw != null)
            {
                foreach (object item in Assert.IsType<List<object>>(raw))
                {
                    warnings.Add(Convert.ToString(item));
                }
            }

            return warnings;
        }

        private List<Dictionary<string, object>> ListRows(string table)
        {
            Dictionary<string, object> data = DataOf(Call("list_records", Args("table", table, "project_name", ProjectName)));
            return ListOf(data, "records").Cast<Dictionary<string, object>>().ToList();
        }

        private Dictionary<string, object> FindRow(string table, string name)
        {
            return Assert.Single(ListRows(table),
                r => string.Equals(Convert.ToString(r["NAME"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private List<Dictionary<string, object>> QueryTags(string pattern)
        {
            Dictionary<string, object> data = DataOf(Call("query_variable_tags", Args(
                "project_name", ProjectName, "name_pattern", pattern)));
            return ListOf(data, "tags").Cast<Dictionary<string, object>>().ToList();
        }

        private Dictionary<string, object> FindTag(string name)
        {
            return Assert.Single(QueryTags(name),
                r => string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private ToolResult Provision(string preset, string device, string board, string port, Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "preset", preset,
                "io_device_name", device,
                "computer_name", "LocalComputer",
                "board_name", board,
                "port_name", port);
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("provision_io_device", args);
        }

        private static Dictionary<string, object> Overrides(params object[] nameValues)
        {
            return Args(nameValues);
        }

        private static string FieldOf(IReadOnlyDictionary<string, object> fields, string name)
        {
            object value;
            return fields.TryGetValue(name, out value) && value != null ? Convert.ToString(value) : null;
        }

        private static IoDevicePresetDefinition PresetOf(string name)
        {
            IoDevicePresetDefinition definition;
            Assert.True(IoDevicePresetCatalog.TryGet(name, out definition), "Preset not registered: " + name);
            return definition;
        }

        // --------------------------------------------------------------
        // Preset catalog: 10 names, locked Phase-0 tuples
        // --------------------------------------------------------------

        [Fact]
        public void PresetCatalog_ListsTenPresetsWithLockedTuples()
        {
            Assert.Equal(
                new[]
                {
                    "memory_disk", "modbus_tcp", "opc", "opc_ua", "siemens_s7",
                    "siemens_s7_tcp", "ab_controllogix", "ab_slc", "dnp3", "snmp"
                },
                IoDevicePresetCatalog.Names.ToArray());

            // Existing presets preserved.
            Assert.Equal("GENERIC", FieldOf(PresetOf("memory_disk").UnitFields, "PROTOCOL"));
            Assert.Equal("MODNET", FieldOf(PresetOf("modbus_tcp").UnitFields, "PROTOCOL"));
            Assert.Equal("TCPIP", FieldOf(PresetOf("modbus_tcp").BoardFields, "TYPE"));
            Assert.Equal("OFSOPC", FieldOf(PresetOf("opc").UnitFields, "PROTOCOL"));
            Assert.Equal("OFSOPC", FieldOf(PresetOf("opc").BoardFields, "TYPE"));

            IoDevicePresetDefinition opcUa = PresetOf("opc_ua");
            Assert.Equal("OPCUA", FieldOf(opcUa.BoardFields, "TYPE"));
            Assert.Equal("0", FieldOf(opcUa.BoardFields, "ADDR"));
            Assert.Equal(string.Empty, FieldOf(opcUa.BoardFields, "OPTIONS"));
            Assert.Equal(string.Empty, FieldOf(opcUa.PortFields, "OPTIONS"));
            Assert.Equal("OPCUA", FieldOf(opcUa.UnitFields, "PROTOCOL"));
            Assert.Equal("1600", FieldOf(opcUa.UnitFields, "PROTOCOLID"));
            Assert.Equal("Primary", FieldOf(opcUa.UnitFields, "MODE"));
            Assert.Equal("1", FieldOf(opcUa.UnitFields, "PRIORITY"));
            Assert.Equal(string.Empty, FieldOf(opcUa.UnitFields, "ADDR"));

            IoDevicePresetDefinition s7 = PresetOf("siemens_s7");
            Assert.Equal("S7NT", FieldOf(s7.BoardFields, "TYPE"));
            Assert.Equal("S7ONLINE", FieldOf(s7.BoardFields, "OPTIONS"));
            Assert.Equal("VFD1", FieldOf(s7.PortFields, "OPTIONS"));
            Assert.Equal("S7NT", FieldOf(s7.UnitFields, "PROTOCOL"));
            Assert.Equal("1001", FieldOf(s7.UnitFields, "PROTOCOLID"));

            IoDevicePresetDefinition s7Tcp = PresetOf("siemens_s7_tcp");
            Assert.Equal("S7TCP", FieldOf(s7Tcp.BoardFields, "TYPE"));
            Assert.Equal(string.Empty, FieldOf(s7Tcp.BoardFields, "OPTIONS"));
            Assert.Equal(string.Empty, FieldOf(s7Tcp.PortFields, "OPTIONS"));
            Assert.Equal("S7TCP", FieldOf(s7Tcp.UnitFields, "PROTOCOL"));
            Assert.Equal("9998", FieldOf(s7Tcp.UnitFields, "PROTOCOLID"));

            IoDevicePresetDefinition abClx = PresetOf("ab_controllogix");
            Assert.Equal("ABCLX", FieldOf(abClx.BoardFields, "TYPE"));
            Assert.Equal("ABCLX", FieldOf(abClx.UnitFields, "PROTOCOL"));
            Assert.Equal("1316", FieldOf(abClx.UnitFields, "PROTOCOLID"));
            Assert.Equal(string.Empty, FieldOf(abClx.UnitFields, "ADDR"));

            IoDevicePresetDefinition abSlc = PresetOf("ab_slc");
            Assert.Equal("TCPIP", FieldOf(abSlc.BoardFields, "TYPE"));
            Assert.Equal(string.Empty, FieldOf(abSlc.PortFields, "OPTIONS"));
            Assert.Equal("ABTCP500", FieldOf(abSlc.UnitFields, "PROTOCOL"));
            Assert.Equal("23", FieldOf(abSlc.UnitFields, "PROTOCOLID"));

            IoDevicePresetDefinition dnp3 = PresetOf("dnp3");
            Assert.Equal("TCPIP", FieldOf(dnp3.BoardFields, "TYPE"));
            Assert.Equal(string.Empty, FieldOf(dnp3.PortFields, "OPTIONS"));
            Assert.Equal("DNPR", FieldOf(dnp3.UnitFields, "PROTOCOL"));
            Assert.Equal("1303", FieldOf(dnp3.UnitFields, "PROTOCOLID"));

            IoDevicePresetDefinition snmp = PresetOf("snmp");
            Assert.Equal("SNMPII", FieldOf(snmp.BoardFields, "TYPE"));
            Assert.Equal("snmpvars.dbf", FieldOf(snmp.PortFields, "OPTIONS"));
            Assert.Equal("SNMPII", FieldOf(snmp.UnitFields, "PROTOCOL"));
            Assert.Equal("1180", FieldOf(snmp.UnitFields, "PROTOCOLID"));

            IoDevicePresetDefinition ignored;
            Assert.False(IoDevicePresetCatalog.TryGet("iec61850", out ignored));
        }

        [Fact]
        public void ProvisionToolDescription_ListsAllTenPresets()
        {
            ToolDefinition definition = ProvisionIoDeviceTool.CreateDefinition();
            foreach (string preset in IoDevicePresetCatalog.Names)
            {
                Assert.Contains(preset, definition.Description);
            }
        }

        [Fact]
        public void ProvisionNewPresets_CreatesLockedChainRowsWithOverridesAndReuses()
        {
            // opc_ua: caller supplies the server URL through unit_overrides.ADDR.
            Dictionary<string, object> opcUaData = DataOf(Provision("opc_ua", "OpcUaDev2", "OpcUaBd", "OpcUaPort",
                Args("unit_overrides", Overrides("ADDR", "opc.tcp://127.0.0.1:4840"))));
            Assert.Equal("opc_ua", opcUaData["preset"]);
            Assert.Equal("OPCUA", FindRow("board", "OpcUaBd")["TYPE"]);
            Assert.Equal("0", FindRow("board", "OpcUaBd")["ADDR"]);
            Assert.Equal(string.Empty, FindRow("board", "OpcUaBd")["OPTIONS"]);
            Assert.Equal(string.Empty, FindRow("port", "OpcUaPort")["OPTIONS"]);
            Assert.Equal("OPCUA", FindRow("io_device", "OpcUaDev2")["PROTOCOL"]);
            Assert.Equal("1600", FindRow("io_device", "OpcUaDev2")["PROTOCOLID"]);
            Assert.Equal("opc.tcp://127.0.0.1:4840", FindRow("io_device", "OpcUaDev2")["ADDR"]);
            Assert.Equal("Primary", FindRow("io_device", "OpcUaDev2")["MODE"]);
            Assert.Equal("1", FindRow("io_device", "OpcUaDev2")["PRIORITY"]);

            // siemens_s7: connection name through unit_overrides.ADDR.
            DataOf(Provision("siemens_s7", "S7Dev2", "S7ntBd", "S7ntPort",
                Args("unit_overrides", Overrides("ADDR", "SpikeS7Connection"))));
            Assert.Equal("S7NT", FindRow("board", "S7ntBd")["TYPE"]);
            Assert.Equal("S7ONLINE", FindRow("board", "S7ntBd")["OPTIONS"]);
            Assert.Equal("VFD1", FindRow("port", "S7ntPort")["OPTIONS"]);
            Assert.Equal("S7NT", FindRow("io_device", "S7Dev2")["PROTOCOL"]);
            Assert.Equal("1001", FindRow("io_device", "S7Dev2")["PROTOCOLID"]);
            Assert.Equal("SpikeS7Connection", FindRow("io_device", "S7Dev2")["ADDR"]);

            // siemens_s7_tcp: PLC IP through unit_overrides.ADDR.
            DataOf(Provision("siemens_s7_tcp", "S7TcpDev2", "S7TcpBd", "S7TcpPort",
                Args("unit_overrides", Overrides("ADDR", "192.168.0.20"))));
            Assert.Equal("S7TCP", FindRow("board", "S7TcpBd")["TYPE"]);
            Assert.Equal("S7TCP", FindRow("io_device", "S7TcpDev2")["PROTOCOL"]);
            Assert.Equal("9998", FindRow("io_device", "S7TcpDev2")["PROTOCOLID"]);
            Assert.Equal("192.168.0.20", FindRow("io_device", "S7TcpDev2")["ADDR"]);

            // ab_controllogix: blank defaults exactly like EXPRWIZ 1316; port name case-preserved.
            DataOf(Provision("ab_controllogix", "AbClxDev2", "AbClxBd", "AbClxPort"));
            Assert.Equal("ABCLX", FindRow("board", "AbClxBd")["TYPE"]);
            Dictionary<string, object> abClxPort = FindRow("port", "AbClxPort");
            Assert.Equal("AbClxPort", abClxPort["NAME"]);
            Assert.Equal(string.Empty, abClxPort["OPTIONS"]);
            Assert.Equal("ABCLX", FindRow("io_device", "AbClxDev2")["PROTOCOL"]);
            Assert.Equal("1316", FindRow("io_device", "AbClxDev2")["PROTOCOLID"]);
            Assert.Equal(string.Empty, FindRow("io_device", "AbClxDev2")["ADDR"]);

            // ab_slc: IP/port through port_overrides.OPTIONS on the TCPIP board.
            DataOf(Provision("ab_slc", "AbSlcDev2", "AbSlcBd", "AbSlcPort",
                Args("port_overrides", Overrides("OPTIONS", "-I192.168.0.10 -P44818 -T"))));
            Assert.Equal("TCPIP", FindRow("board", "AbSlcBd")["TYPE"]);
            Assert.Equal("-I192.168.0.10 -P44818 -T", FindRow("port", "AbSlcPort")["OPTIONS"]);
            Assert.Equal("ABTCP500", FindRow("io_device", "AbSlcDev2")["PROTOCOL"]);
            Assert.Equal("23", FindRow("io_device", "AbSlcDev2")["PROTOCOLID"]);

            // dnp3 (Ethernet/TCPIP/1303 default): station address through unit_overrides.ADDR.
            DataOf(Provision("dnp3", "DnpDev2", "DnpBd", "DnpPort",
                Args(
                    "port_overrides", Overrides("OPTIONS", "-I192.168.0.30 -P20000 -T"),
                    "unit_overrides", Overrides("ADDR", "1"))));
            Assert.Equal("TCPIP", FindRow("board", "DnpBd")["TYPE"]);
            Assert.Equal("-I192.168.0.30 -P20000 -T", FindRow("port", "DnpPort")["OPTIONS"]);
            Assert.Equal("DNPR", FindRow("io_device", "DnpDev2")["PROTOCOL"]);
            Assert.Equal("1303", FindRow("io_device", "DnpDev2")["PROTOCOLID"]);
            Assert.Equal("1", FindRow("io_device", "DnpDev2")["ADDR"]);

            // snmp: "<ip> <community>" through unit_overrides.ADDR.
            DataOf(Provision("snmp", "SnmpDev2", "SnmpBd", "SnmpPort",
                Args("unit_overrides", Overrides("ADDR", "127.0.0.1 public"))));
            Assert.Equal("SNMPII", FindRow("board", "SnmpBd")["TYPE"]);
            Assert.Equal("snmpvars.dbf", FindRow("port", "SnmpPort")["OPTIONS"]);
            Assert.Equal("SNMPII", FindRow("io_device", "SnmpDev2")["PROTOCOL"]);
            Assert.Equal("1180", FindRow("io_device", "SnmpDev2")["PROTOCOLID"]);
            Assert.Equal("127.0.0.1 public", FindRow("io_device", "SnmpDev2")["ADDR"]);

            // Idempotent recall reuses the whole opc_ua chain with no writes.
            Dictionary<string, object> again = DataOf(Provision("opc_ua", "OpcUaDev2", "OpcUaBd", "OpcUaPort",
                Args("unit_overrides", Overrides("ADDR", "opc.tcp://127.0.0.1:4840"))));
            Assert.Empty(EntriesOf(again, "created"));
            Assert.Equal(3, EntriesOf(again, "reused").Count);
        }

        [Fact]
        public void ProvisionSiemensS7_VariantReachableViaUnitOverrides()
        {
            DataOf(Provision("siemens_s7", "S7Dev300", "S7ntBd", "S7ntPort",
                Args("unit_overrides", Overrides(
                    "PROTOCOL", "S7NT300", "PROTOCOLID", "1003", "ADDR", "SpikeS7Connection"))));
            Dictionary<string, object> unit = FindRow("io_device", "S7Dev300");
            Assert.Equal("S7NT300", unit["PROTOCOL"]);
            Assert.Equal("1003", unit["PROTOCOLID"]);
            Assert.Equal("S7NT", FindRow("board", "S7ntBd")["TYPE"]); // same S7NT board/port
        }

        [Fact]
        public void UnknownPreset_Iec61850RejectedListingTenPresetsAndRawMode()
        {
            ToolResult result = Provision("iec61850", "IecDev", "IecBd", "IecPort");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            List<Dictionary<string, object>> issues = IssuesOf(details);
            Assert.Contains(issues, i =>
            {
                string message = Convert.ToString(i["message"]);
                return message.IndexOf("iec61850", StringComparison.OrdinalIgnoreCase) >= 0
                    && message.IndexOf("raw", StringComparison.OrdinalIgnoreCase) >= 0;
            });
            List<string> allowed = ListOf(details, "allowed_presets").Select(v => Convert.ToString(v)).ToList();
            Assert.Equal(10, allowed.Count);
            foreach (string preset in new[]
            {
                "memory_disk", "modbus_tcp", "opc", "opc_ua", "siemens_s7",
                "siemens_s7_tcp", "ab_controllogix", "ab_slc", "dnp3", "snmp"
            })
            {
                Assert.Contains(preset, allowed);
            }
        }

        [Fact]
        public void TcpIpBoardWarning_NewTcpipBoardOnSameServerWarns_ReuseAndCustomAddrDoNot()
        {
            ToolResult first = Provision("ab_slc", "SlcDevA", "AbSlcBd", "AbSlcPortA");
            DataOf(first);
            Assert.DoesNotContain(EnvelopeWarningsOf(first), w => w.IndexOf("TCPIP", StringComparison.OrdinalIgnoreCase) >= 0);

            // A second, different-named TCPIP/0 board on the same server: non-blocking warning.
            ToolResult second = Provision("dnp3", "DnpDevA", "DnpBd", "DnpPortA");
            Dictionary<string, object> secondData = DataOf(second);
            Assert.Contains(EnvelopeWarningsOf(second), w =>
                w.IndexOf("TCPIP", StringComparison.OrdinalIgnoreCase) >= 0
                && w.Contains("AbSlcBd")
                && w.Contains("Address 0 already used"));
            Assert.Contains(DataWarningsOf(secondData), w => w.Contains("AbSlcBd"));

            // Reusing the same board_name (identical recall) produces no TCPIP warning.
            ToolResult again = Provision("dnp3", "DnpDevA", "DnpBd", "DnpPortA");
            DataOf(again);
            Assert.DoesNotContain(EnvelopeWarningsOf(again), w => w.IndexOf("TCPIP", StringComparison.OrdinalIgnoreCase) >= 0);

            // A custom board ADDR is an intentional distinct board: no warning.
            ToolResult custom = Provision("ab_slc", "SlcDevB", "AbSlcBd2", "AbSlcPortB",
                Args("board_overrides", Overrides("ADDR", "1")));
            DataOf(custom);
            Assert.DoesNotContain(EnvelopeWarningsOf(custom), w => w.IndexOf("TCPIP", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.Equal("1", FindRow("board", "AbSlcBd2")["ADDR"]);
        }

        // --------------------------------------------------------------
        // ProtocolAddressValidator matrix
        // --------------------------------------------------------------

        [Fact]
        public void Validator_ValidMatrixProducesZeroWarnings()
        {
            string[][] cases =
            {
                new[] { "MODNET", "40001", "INT" },
                new[] { "MODNET", "00001", "DIGITAL" },
                new[] { "MODNET", "30001", "REAL" },
                new[] { "MODNET", "40001.1", "DIGITAL" },
                new[] { "MODNET20", "49999", "INT" },
                new[] { "OPCUA", "ns=2;s=SpikeOpcUaTag", "REAL" },
                new[] { "OPCUA", "i=1234", "INT" },
                new[] { "OPCUA", "s=Foo", "STRING" },
                new[] { "S7NT", "DB10,0.0", "DIGITAL" },
                new[] { "S7NT", "DB10,2", "INT" },
                new[] { "S7NT", "DB10,4", "REAL" },
                new[] { "S7NT", "I0.0", "DIGITAL" },
                new[] { "S7NT", "Q0.1", "DIGITAL" },
                new[] { "S7NT", "M10.0", "DIGITAL" },
                new[] { "S7NT", "IB1", "BYTE" },
                new[] { "S7NT", "IW2", "INT" },
                new[] { "S7NT", "ID4", "REAL" },
                new[] { "S7NT", "MW20", "INT" },
                new[] { "S7NT", "T3", "INT" },
                new[] { "S7NT", "C5", "DIGITAL" },
                new[] { "S7NT300", "DB1,4", "INT" },
                new[] { "S7NT400", "DB1,6", "INT" },
                new[] { "S7NTSP", "DB2,0", "INT" },
                new[] { "S7TCP", "DB1,REAL0", "REAL" },
                new[] { "S7TCP", "DB10,X0.0", "DIGITAL" },
                new[] { "S7TCP", "DB1,2", "INT" },
                new[] { "S7TCP", "M0.0", "DIGITAL" },
                new[] { "S7TCP", "MW20", "INT" },
                new[] { "ABCLX", "MyTag", "REAL" },
                new[] { "ABCLX", "Program:Main.Valve[0].Cmd", "DIGITAL" },
                new[] { "ABCLX", "TankLevel[0]", "REAL" },
                new[] { "ABTCP500", "N7:0", "INT" },
                new[] { "ABTCP500", "B3:0/0", "DIGITAL" },
                new[] { "ABTCP500", "F8:0", "REAL" },
                new[] { "ABTCP500", "I:1.0/0", "DIGITAL" },
                new[] { "ABTCP500", "O:2", "INT" },
                new[] { "ABTCP500", "T2:1.ACC", "INT" },
                new[] { "ABTCP500", "C3:0.DN", "DIGITAL" },
                new[] { "ABTCP500", "ST4:2", "STRING" },
                new[] { "ABTCP500", "S:5/1", "DIGITAL" },
                new[] { "DNPR", "BI1.Val", "DIGITAL" },
                new[] { "DNPR", "AI1.Val.Float", "REAL" },
                new[] { "DNPR", "BO0.Trip", "DIGITAL" },
                new[] { "DNPR", "FC1.Val", "DIGITAL" },
                new[] { "SNMPII", "N100.1", "LONG" },
                new[] { "SNMPII", "R5.2", "INT" },
                new[] { "SNMPII", "1.3.6.1.2.1", "LONG" },
                new[] { "OFSOPC", "SomeOPCItem", "STRING" },
                new[] { "OFSOPC", "D1", "DIGITAL" },
                new[] { "GENERIC", "Mem1", "INT" },
                new[] { "GENERIC", string.Empty, "INT" },
                new[] { "GENERIC", "1", "INT" }
            };

            foreach (string[] testCase in cases)
            {
                IReadOnlyList<string> warnings = ProtocolAddressValidator.Validate(testCase[0], testCase[1], testCase[2]);
                Assert.True(
                    warnings.Count == 0,
                    "Expected zero warnings for " + testCase[0] + " '" + testCase[1] + "' (" + testCase[2]
                    + ") but got: " + string.Join(" | ", warnings));
            }
        }

        [Fact]
        public void Validator_InvalidMatrixProducesWarnings()
        {
            string[][] cases =
            {
                new[] { "MODNET", "DB10,4", "INT", "Modbus" },
                new[] { "MODNET", "N7:0", "INT", "Modbus" },
                new[] { "MODNET", "ns=2;s=foo", "INT", "Modbus" },
                new[] { "MODNET", "40001", "DIGITAL", "DIGITAL" },
                new[] { "MODNET", "00001", "REAL", "REAL" },
                new[] { "OPCUA", "Foo", "REAL", "OPC UA" },
                new[] { "OPCUA", "ns=;s=", "REAL", "OPC UA" },
                new[] { "OPCUA", string.Empty, "REAL", "OPC UA" },
                new[] { "S7NT", "DB10,REAL4", "REAL", "E2014" },
                new[] { "S7NT", "DB10,INT2", "INT", "E2014" },
                new[] { "S7NT", "DB10,X0.0", "DIGITAL", "E2014" },
                new[] { "S7NT300", "DB1,REAL4", "REAL", "E2014" },
                new[] { "S7NT", "HELLO", "INT", "S7NT" },
                new[] { "S7NT", "DB10,0.8", "DIGITAL", "bit" },
                new[] { "S7TCP", "ns=2;s=Foo", "REAL", "S7TCP" },
                new[] { "S7TCP", "DB1, 2", "INT", "whitespace" },
                new[] { "ABCLX", "My Tag", "REAL", "whitespace" },
                new[] { "ABCLX", string.Empty, "REAL", "ABCLX" },
                new[] { "ABTCP500", "DB1,2", "INT", "ABTCP500" },
                new[] { "ABTCP500", "N7", "INT", "ABTCP500" },
                new[] { "DNPR", "N7:0", "DIGITAL", "DNPR" },
                new[] { "DNPR", "XX1.Val", "DIGITAL", "DNPR" },
                new[] { "SNMPII", "hello", "LONG", "SNMPII" },
                new[] { "SNMPII", "N100.256", "LONG", "SNMPII" },
                new[] { "OFSOPC", string.Empty, "STRING", "OFSOPC" }
            };

            foreach (string[] testCase in cases)
            {
                IReadOnlyList<string> warnings = ProtocolAddressValidator.Validate(testCase[0], testCase[1], testCase[2]);
                Assert.True(
                    warnings.Count > 0,
                    "Expected a warning for " + testCase[0] + " '" + testCase[1] + "' (" + testCase[2] + ").");
                Assert.Contains(warnings, w => w.IndexOf(testCase[3], StringComparison.OrdinalIgnoreCase) >= 0);
            }
        }

        [Fact]
        public void Validator_UnknownBlankAndNullProtocolArePermissiveAndNeverThrow()
        {
            Assert.Empty(ProtocolAddressValidator.Validate("CICODE", "IODeviceInfo(\"X\",12)", "STRING"));
            Assert.Empty(ProtocolAddressValidator.Validate(string.Empty, "40001", "INT"));
            Assert.Empty(ProtocolAddressValidator.Validate(null, null, null));
            Assert.Empty(ProtocolAddressValidator.Validate("GENERic", "MemTag1", "INT"));
            Assert.Empty(ProtocolAddressValidator.Validate("MODBUS", "anything", "INT"));
        }

        // --------------------------------------------------------------
        // bulk_upsert_variable_tags wiring
        // --------------------------------------------------------------

        private static Dictionary<string, object> BulkTag(string name, string type, string unit, string address)
        {
            return Args(
                "name", name, "type", type, "io_device", unit,
                "address", address, "cluster", "Cluster1");
        }

        [Fact]
        public void BulkUpsert_ValidAddressesCleanInvalidAddressesWarnButStillWrite()
        {
            ToolResult valid = Call("bulk_upsert_variable_tags", Args(
                "project_name", ProjectName,
                "tags", new List<object>
                {
                    BulkTag("GoodModbus2", "INT", "ModbusDev", "40002"),
                    BulkTag("MemTag2", "INT", "MemDev", "Mem2"),
                    BulkTag("OpTag2", "STRING", "OpcDev", "Item2")
                }));
            Dictionary<string, object> validData = DataOf(valid);
            Assert.DoesNotContain(EnvelopeWarningsOf(valid), w => w.Contains("protocol_address_warning"));
            Assert.DoesNotContain(DataWarningsOf(validData), w => w.Contains("protocol_address_warning"));
            Assert.Equal("40002", FindTag("GoodModbus2")["address"]);

            ToolResult invalid = Call("bulk_upsert_variable_tags", Args(
                "project_name", ProjectName,
                "tags", new List<object>
                {
                    BulkTag("BadModbus", "INT", "ModbusDev", "DB10,4"),
                    BulkTag("BadS7Bulk", "INT", "S7NtDev", "DB10,REAL4")
                }));
            Dictionary<string, object> invalidData = DataOf(invalid); // non-blocking: ok:true
            Assert.Contains(EnvelopeWarningsOf(invalid), w => w.Contains("protocol_address_warning") && w.Contains("BadModbus"));
            Assert.Contains(EnvelopeWarningsOf(invalid), w => w.Contains("protocol_address_warning") && w.Contains("BadS7Bulk") && w.Contains("E2014"));
            Assert.Contains(DataWarningsOf(invalidData), w => w.Contains("BadS7Bulk"));
            Assert.Equal("DB10,4", FindTag("BadModbus")["address"]); // write was not blocked
            Assert.Equal("DB10,REAL4", FindTag("BadS7Bulk")["address"]);
        }

        // --------------------------------------------------------------
        // import_io_list wiring (canonical + TIA S7NT alignment)
        // --------------------------------------------------------------

        private static Dictionary<string, object> CanonicalRow(string name, string type, string unit, string addr)
        {
            return Args("name", name, "type", type, "unit", unit, "addr", addr, "cluster", "Cluster1");
        }

        [Fact]
        public void ImportCanonical_ProtocolWarningsInDryRunAndLive()
        {
            Dictionary<string, object> dryArgs = Args(
                "project_name", ProjectName,
                "rows", new List<object>
                {
                    CanonicalRow("ImpGood", "INT", "ModbusDev", "40010"),
                    CanonicalRow("ImpBad", "INT", "S7NtDev", "DB10,INT2")
                },
                "dry_run", true);
            Dictionary<string, object> dryData = DataOf(Call("import_io_list", dryArgs));
            Assert.Contains(DataWarningsOf(dryData), w => w.Contains("ImpBad") && w.Contains("E2014"));
            Assert.DoesNotContain(DataWarningsOf(dryData), w => w.Contains("ImpGood"));
            Assert.Empty(QueryTags("ImpGood")); // dry run wrote nothing

            Dictionary<string, object> liveArgs = Args(
                "project_name", ProjectName,
                "rows", new List<object>
                {
                    CanonicalRow("ImpGood", "INT", "ModbusDev", "40010"),
                    CanonicalRow("ImpBad", "INT", "S7NtDev", "DB10,INT2")
                });
            ToolResult live = Call("import_io_list", liveArgs);
            Dictionary<string, object> liveData = DataOf(live);
            Assert.Contains(DataWarningsOf(liveData), w => w.Contains("ImpBad") && w.Contains("E2014"));
            Assert.Contains(EnvelopeWarningsOf(live), w => w.Contains("ImpBad"));
            Assert.Equal("40010", FindTag("ImpGood")["address"]);
            Assert.Equal("DB10,INT2", FindTag("ImpBad")["address"]); // non-blocking write
        }

        private static string TiaCsvFixture()
        {
            return "Name,Data Type,Logical Address,Comment\n"
                + "TiaBool,Bool,%DB10.DBX0.0,db bool\n"
                + "TiaByte,Byte,%DB10.DBB1,db byte\n"
                + "TiaWord,Int,%DB10.DBW2,db word\n"
                + "TiaReal,Real,%DB10.DBD4,db real\n"
                + "TiaDInt,DInt,%DB10.DBD8,db dint\n"
                + "TiaMemBit,Bool,%M10.0,mem bit\n";
        }

        private List<Dictionary<string, object>> PlannedOf(Dictionary<string, object> data)
        {
            return EntriesOf(data, "planned_changes");
        }

        [Fact]
        public void ImportTiaCsv_ToS7NtUnitEmitsLockedS7NtSyntax_ToS7TcpUnitKeepsGeneric()
        {
            Dictionary<string, object> ntData = DataOf(Call("import_io_list", Args(
                "project_name", ProjectName,
                "csv_content", TiaCsvFixture(),
                "format", "tia_csv",
                "default_unit", "S7NtDev",
                "dry_run", true)));
            List<Dictionary<string, object>> ntPlanned = PlannedOf(ntData);
            Assert.Contains(ntPlanned, p => Convert.ToString(p["name"]) == "TiaBool" && Convert.ToString(p["addr"]) == "DB10,0.0");
            Assert.Contains(ntPlanned, p => Convert.ToString(p["name"]) == "TiaByte" && Convert.ToString(p["addr"]) == "DB10,1");
            Assert.Contains(ntPlanned, p => Convert.ToString(p["name"]) == "TiaWord" && Convert.ToString(p["addr"]) == "DB10,2");
            Assert.Contains(ntPlanned, p => Convert.ToString(p["name"]) == "TiaReal" && Convert.ToString(p["addr"]) == "DB10,4");
            Assert.Contains(ntPlanned, p => Convert.ToString(p["name"]) == "TiaDInt" && Convert.ToString(p["addr"]) == "DB10,8");
            Assert.Contains(ntPlanned, p => Convert.ToString(p["name"]) == "TiaMemBit" && Convert.ToString(p["addr"]) == "M10.0");
            Assert.DoesNotContain(DataWarningsOf(ntData), w => w.Contains("protocol_address_warning"));

            Dictionary<string, object> tcpData = DataOf(Call("import_io_list", Args(
                "project_name", ProjectName,
                "csv_content", TiaCsvFixture(),
                "format", "tia_csv",
                "default_unit", "S7TcpDev",
                "dry_run", true)));
            List<Dictionary<string, object>> tcpPlanned = PlannedOf(tcpData);
            Assert.Contains(tcpPlanned, p => Convert.ToString(p["name"]) == "TiaBool" && Convert.ToString(p["addr"]) == "DB10,X0.0");
            Assert.Contains(tcpPlanned, p => Convert.ToString(p["name"]) == "TiaByte" && Convert.ToString(p["addr"]) == "DB10,B1");
            Assert.Contains(tcpPlanned, p => Convert.ToString(p["name"]) == "TiaWord" && Convert.ToString(p["addr"]) == "DB10,INT2");
            Assert.Contains(tcpPlanned, p => Convert.ToString(p["name"]) == "TiaReal" && Convert.ToString(p["addr"]) == "DB10,REAL4");
            Assert.Contains(tcpPlanned, p => Convert.ToString(p["name"]) == "TiaDInt" && Convert.ToString(p["addr"]) == "DB10,D8");
        }

        [Fact]
        public void ImportTiaXml_ToS7NtUnitEmitsLockedS7NtSyntax()
        {
            string xml =
                "<Document>"
                + "<SW.Blocks.GlobalDB Number=\"10\">"
                + "<Interface><Sections><Section Name=\"Static\">"
                + "<Member Name=\"XmlDbBool\" Datatype=\"Bool\"><AttributeList><Offset>0.0</Offset></AttributeList></Member>"
                + "<Member Name=\"XmlDbWord\" Datatype=\"Int\" Offset=\"2\" />"
                + "<Member Name=\"XmlDbReal\" Datatype=\"Real\"><AttributeList><Offset>4</Offset></AttributeList></Member>"
                + "</Section></Sections></Interface>"
                + "</SW.Blocks.GlobalDB>"
                + "</Document>";

            Dictionary<string, object> data = DataOf(Call("import_io_list", Args(
                "project_name", ProjectName,
                "xml_content", xml,
                "format", "tia_xml",
                "default_unit", "S7NtDev",
                "dry_run", true)));
            List<Dictionary<string, object>> planned = PlannedOf(data);
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "XmlDbBool" && Convert.ToString(p["addr"]) == "DB10,0.0");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "XmlDbWord" && Convert.ToString(p["addr"]) == "DB10,2");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "XmlDbReal" && Convert.ToString(p["addr"]) == "DB10,4");
            Assert.DoesNotContain(DataWarningsOf(data), w => w.Contains("protocol_address_warning"));
        }

        // --------------------------------------------------------------
        // audit_project wiring
        // --------------------------------------------------------------

        [Fact]
        public void Audit_ProtocolAddressWarningsForOwnTagsOnly()
        {
            Dictionary<string, object> data = DataOf(Call("audit_project", Args("project_name", ProjectName)));
            List<Dictionary<string, object>> findings = EntriesOf(data, "findings")
                .Where(f => string.Equals(Convert.ToString(f["rule_id"]), "protocol_address_warning", StringComparison.Ordinal))
                .ToList();

            Assert.Equal(2, findings.Count);
            Assert.Contains(findings, f =>
                Convert.ToString(f["symbol"]) == "BadS7Tag"
                && Convert.ToString(f["severity"]) == "warning"
                && Convert.ToString(f["location"]) == "VARIABLE.DBF:BadS7Tag"
                && Convert.ToString(f["message"]).IndexOf("E2014", StringComparison.OrdinalIgnoreCase) >= 0
                && !string.IsNullOrWhiteSpace(Convert.ToString(f["remediation"])));
            Assert.Contains(findings, f =>
                Convert.ToString(f["symbol"]) == "BadOpcUaTag"
                && Convert.ToString(f["location"]) == "VARIABLE.DBF:BadOpcUaTag");
            Assert.DoesNotContain(findings, f =>
            {
                string symbol = Convert.ToString(f["symbol"]);
                return symbol == "GoodModbus" || symbol == "GoodS7Tag" || symbol == "MemTag1" || symbol == "OpTag1";
            });

            Dictionary<string, object> byRule = Assert.IsType<Dictionary<string, object>>(data["counts_by_rule"]);
            Assert.Equal(2, Convert.ToInt32(byRule["protocol_address_warning"]));
        }

        // --------------------------------------------------------------
        // provision_redundant_topology with a new preset + TCPIP warning
        // --------------------------------------------------------------

        [Fact]
        public void RedundantTopology_NewPresetPairCreatedAndTcpIpWarningEmitted()
        {
            RewriteTable(_projectDirectory, "cluster.DBF",
                Row(Tuple.Create("NAME", "Cluster1"), Tuple.Create("COMMENT", string.Empty)));
            RewriteTable(_projectDirectory, "computer.DBF",
                Row(Tuple.Create("NAME", "CompA"), Tuple.Create("COMMENT", "a"), Tuple.Create("DNSNAME", "pri-host")),
                Row(Tuple.Create("NAME", "CompB"), Tuple.Create("COMMENT", "b"), Tuple.Create("DNSNAME", "standby-host")));
            RewriteTable(_projectDirectory, "scanner.DBF",
                Row(Tuple.Create("NAME", "IOPrimaryA"), Tuple.Create("CLUSTER", "Cluster1"),
                    Tuple.Create("NETADDR", "pri-host"), Tuple.Create("PORT", string.Empty),
                    Tuple.Create("ALLOW_RPC", "TRUE")),
                Row(Tuple.Create("NAME", "IOStandbyB"), Tuple.Create("CLUSTER", "Cluster1"),
                    Tuple.Create("NETADDR", "standby-host"), Tuple.Create("PORT", "2279"),
                    Tuple.Create("ALLOW_RPC", "TRUE")));
            RewriteTable(_projectDirectory, "almsrv.DBF");
            RewriteTable(_projectDirectory, "trnsrv.DBF");
            RewriteTable(_projectDirectory, "repsrv.DBF");
            RewriteTable(_projectDirectory, "units.DBF");
            RewriteTable(_projectDirectory, "ports.DBF");
            RewriteTable(_projectDirectory, "BOARDS.DBF",
                Row(Tuple.Create("SERVER", "CompA"), Tuple.Create("NAME", "ExistingTcpBd"),
                    Tuple.Create("TYPE", "TCPIP"), Tuple.Create("ADDR", "0")));

            Dictionary<string, object> pair = Args(
                "name", "AbPairDev",
                "preset", "ab_slc",
                "primary_computer", "CompA",
                "primary_board", "AbBdP",
                "primary_port", "AbPtP",
                "standby_computer", "CompB",
                "standby_board", "AbBdS",
                "standby_port", "AbPtS",
                "primary_port_overrides", Overrides("OPTIONS", "-I192.168.0.11 -P44818 -T"));

            ToolResult result = Call("provision_redundant_topology", Args(
                "project_name", ProjectName,
                "clusters", new List<object> { Args("name", "Cluster1") },
                "computers", new List<object>
                {
                    Args("name", "CompA", "dns_name", "pri-host"),
                    Args("name", "CompB", "dns_name", "standby-host")
                },
                "servers", new List<object>
                {
                    Args("role", "io", "cluster", "Cluster1", "name", "IOPrimaryA", "computer_name", "CompA"),
                    Args("role", "io", "cluster", "Cluster1", "name", "IOStandbyB", "computer_name", "CompB")
                },
                "io_device_pairs", new List<object> { pair }));
            Dictionary<string, object> data = DataOf(result);

            Assert.Contains(EnvelopeWarningsOf(result), w =>
                w.IndexOf("TCPIP", StringComparison.OrdinalIgnoreCase) >= 0 && w.Contains("ExistingTcpBd"));
            Assert.Contains(DataWarningsOf(data), w => w.Contains("ExistingTcpBd"));

            List<Dictionary<string, object>> units = ListRows("io_device")
                .Where(r => string.Equals(Convert.ToString(r["NAME"]), "AbPairDev", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(2, units.Count);
            Dictionary<string, object> primary = Assert.Single(units,
                r => string.Equals(Convert.ToString(r["SERVER"]), "CompA", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("ABTCP500", primary["PROTOCOL"]);
            Assert.Equal("23", primary["PROTOCOLID"]);
            Assert.Equal("Primary", primary["MODE"]);
            Assert.Equal("1", primary["PRIORITY"]);
            Assert.Equal("AbPtP", primary["PORT"]);
            Dictionary<string, object> standby = Assert.Single(units,
                r => string.Equals(Convert.ToString(r["SERVER"]), "CompB", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Standby", standby["MODE"]);
            Assert.Equal("2", standby["PRIORITY"]);
            Assert.Equal(primary["NUMBER"], standby["NUMBER"]);

            Assert.Equal("TCPIP", FindRow("board", "AbBdP")["TYPE"]);
            Assert.Equal("-I192.168.0.11 -P44818 -T", FindRow("port", "AbPtP")["OPTIONS"]);
        }
    }
}
