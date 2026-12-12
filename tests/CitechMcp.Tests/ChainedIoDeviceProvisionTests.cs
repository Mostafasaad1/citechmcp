using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>provision_io_device</c> chain presets
    /// (<c>modbus_tcp</c> and <c>opc</c>) through the dispatch boundary
    /// against temp copies of the captured minimal-project fixture.
    /// Frozen field values are researched in
    /// Fixtures\io-device-presets-evidence.txt. Both presets ensure
    /// Board -&gt; Port -&gt; IO Device in one guarded batch (OPC included:
    /// the OFSOPC board driver is a software board, so it is chained like
    /// any other driver - the boardless fixture OFSOPC rows are
    /// MEMORY=TRUE emulations). The real install is never written.
    /// </summary>
    public sealed class ChainedIoDeviceProvisionTests : IDisposable
    {
        private const string ProjectName = "TestProj";

        private static readonly string[] AffectedFiles = { "units.DBF", "BOARDS.DBF", "ports.DBF" };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public ChainedIoDeviceProvisionTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpChainedIoTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _projectDirectory = Path.Combine(_userRoot, ProjectName);
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            string fixtureDirectory = LocateFixtureDirectory();
            foreach (string file in Directory.GetFiles(fixtureDirectory))
            {
                File.Copy(file, Path.Combine(_projectDirectory, Path.GetFileName(file)));
            }

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[ProjectName] = _projectDirectory;
            _host.Projects["System"] = _projectDirectory;

            _registry = new ToolRegistry();
            _registry.Register(ListRecordsTool.CreateDefinition());
            _registry.Register(UpsertRecordTool.CreateDefinition());
            _registry.Register(ProvisionIoDeviceTool.CreateDefinition());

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
            Assert.False(result.Ok);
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

        private ToolResult ProvisionModbus(Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "preset", "modbus_tcp",
                "io_device_name", "ModbusDev",
                "computer_name", "LocalComputer",
                "board_name", "ModbusBoard",
                "port_name", "ModbusPort");
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("provision_io_device", args);
        }

        private ToolResult ProvisionOpc(Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "preset", "opc",
                "io_device_name", "OpcDev",
                "computer_name", "LocalComputer",
                "board_name", "OpcBoard",
                "port_name", "OpcPort");
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("provision_io_device", args);
        }

        private ToolResult ProvisionMemory(Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "preset", "memory_disk",
                "io_device_name", "MemDevSeq",
                "computer_name", "LocalComputer");
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("provision_io_device", args);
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

        private Dictionary<string, object> FindIoDevice(string name)
        {
            return FindRow("io_device", name);
        }

        private string ProjectFile(string fileName)
        {
            return Path.Combine(_projectDirectory, fileName);
        }

        private static string HashOf(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
            }
        }

        private Dictionary<string, string> HashesOf(params string[] fileNames)
        {
            Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string fileName in fileNames)
            {
                hashes[fileName] = HashOf(ProjectFile(fileName));
            }

            return hashes;
        }

        private void AssertHashesUnchanged(Dictionary<string, string> before)
        {
            foreach (KeyValuePair<string, string> pair in before)
            {
                Assert.Equal(pair.Value, HashOf(ProjectFile(pair.Key)));
            }
        }

        private int BackupFileCount()
        {
            string directory = Path.Combine(_backupsDirectory, ProjectName);
            return Directory.Exists(directory) ? Directory.GetFiles(directory).Length : 0;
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
        // Modbus TCP: exact chain fields, result refs, one operation
        // --------------------------------------------------------------

        [Fact]
        public void ModbusTcp_CreatesChainWithExactFieldsAndResultReferences()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            Dictionary<string, object> data = DataOf(ProvisionModbus());

            Assert.Equal("modbus_tcp", data["preset"]);
            Assert.Equal(ProjectName, data["project_name"]);
            Assert.Equal("ModbusDev", data["io_device_name"]);
            Assert.Equal("LocalComputer", data["computer_name"]);
            Assert.Equal("LocalComputer", data["server"]);
            Assert.Equal("ModbusBoard", data["board"]);
            Assert.Equal("ModbusBoard", data["board_name"]);
            Assert.Equal("ModbusPort", data["port"]);
            Assert.Equal("ModbusPort", data["port_name"]);
            // Fixture units carry NUMBER 1..24, so the next unused number is 25.
            Assert.Equal("25", data["number"]);

            Dictionary<string, object> ioDevice = Assert.IsType<Dictionary<string, object>>(data["io_device"]);
            Assert.Equal("ModbusDev", ioDevice["name"]);
            Assert.Equal("25", ioDevice["number"]);
            Assert.Equal("LocalComputer", ioDevice["server"]);
            Assert.Equal("LocalComputer", ioDevice["computer"]);
            Assert.Equal("ModbusPort", ioDevice["port"]);
            Assert.Equal("ModbusBoard", ioDevice["board"]);
            Dictionary<string, object> ioKey = Assert.IsType<Dictionary<string, object>>(ioDevice["key"]);
            Assert.Equal("LocalComputer", ioKey["SERVER"]);
            Assert.Equal("ModbusDev", ioKey["NAME"]);

            List<Dictionary<string, object>> created = EntriesOf(data, "created");
            Assert.Equal(3, created.Count);
            Assert.Equal("board", created[0]["table"]);
            Assert.Equal("BOARDS.DBF", created[0]["dbf_file"]);
            Assert.Equal("port", created[1]["table"]);
            Assert.Equal("ports.DBF", created[1]["dbf_file"]);
            Assert.Equal("io_device", created[2]["table"]);
            Assert.Equal("units.DBF", created[2]["dbf_file"]);
            Dictionary<string, object> boardKey = Assert.IsType<Dictionary<string, object>>(created[0]["key"]);
            Assert.Equal("LocalComputer", boardKey["SERVER"]);
            Assert.Equal("ModbusBoard", boardKey["NAME"]);
            Dictionary<string, object> portKey = Assert.IsType<Dictionary<string, object>>(created[1]["key"]);
            Assert.Equal("LocalComputer", portKey["SERVER"]);
            Assert.Equal("ModbusPort", portKey["NAME"]);
            Assert.Empty(EntriesOf(data, "reused"));

            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            List<string> backups = ListOf(data, "backups").Select(b => (string)b).ToList();
            Assert.Equal(3, backups.Count);
            Assert.Equal(3, BackupFileCount());
            foreach (string backup in backups)
            {
                Assert.True(File.Exists(backup));
                Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backup));
            }

            // Exact persisted Board fields (fixture Computer LocalComputer).
            Dictionary<string, object> board = FindRow("board", "ModbusBoard");
            Assert.Equal("LocalComputer", board["SERVER"]);
            Assert.Equal("ModbusBoard", board["NAME"]);
            Assert.Equal("TCPIP", board["TYPE"]);
            Assert.Equal("0", board["ADDR"]);
            Assert.Equal(string.Empty, board["PORT"]);
            Assert.Equal(string.Empty, board["INTERRUPT"]);
            Assert.Equal(string.Empty, board["OPTIONS"]);
            Assert.Equal(string.Empty, board["COMMENT"]);

            // Exact persisted Port fields: BOARD link to the planned board,
            // serial fields and OPTIONS blank (IP/remote port are caller
            // values in OPTIONS via port_overrides - see evidence note).
            Dictionary<string, object> port = FindRow("port", "ModbusPort");
            Assert.Equal("LocalComputer", port["SERVER"]);
            Assert.Equal("ModbusPort", port["NAME"]);
            Assert.Equal("ModbusBoard", port["BOARD"]);
            Assert.Equal(string.Empty, port["PORT"]);
            Assert.Equal(string.Empty, port["BAUD_RATE"]);
            Assert.Equal(string.Empty, port["DATA_BITS"]);
            Assert.Equal(string.Empty, port["STOP_BITS"]);
            Assert.Equal(string.Empty, port["PARITY"]);
            Assert.Equal(string.Empty, port["OPTIONS"]);
            Assert.Equal(string.Empty, port["COMMENT"]);

            // Exact persisted IO Device fields.
            Dictionary<string, object> unit = FindIoDevice("ModbusDev");
            Assert.Equal("LocalComputer", unit["SERVER"]);
            Assert.Equal("ModbusDev", unit["NAME"]);
            Assert.Equal("25", unit["NUMBER"]);
            Assert.Equal("MODNET", unit["PROTOCOL"]);
            Assert.Equal("1495", unit["PROTOCOLID"]);
            Assert.Equal("Primary", unit["MODE"]);
            Assert.Equal("1", unit["PRIORITY"]);
            Assert.Equal("ModbusPort", unit["PORT"]);
            Assert.Equal(string.Empty, unit["ADDR"]);
            Assert.Equal(string.Empty, unit["DRIVERID"]);
            Assert.Equal(string.Empty, unit["CONNSTRING"]);
            Assert.Equal(string.Empty, unit["MEMORY"]);
            Assert.Equal(string.Empty, unit["PERSIST"]);
            Assert.Equal(string.Empty, unit["COMMENT"]);

            Assert.Single(ListRows("board"));
            Assert.Single(ListRows("port"));
            Assert.Equal(25, ListRows("io_device").Count);

            // All three written tables changed and their .ndx files are gone.
            foreach (string fileName in AffectedFiles)
            {
                Assert.NotEqual(before[fileName], HashOf(ProjectFile(fileName)));
            }

            Assert.False(File.Exists(ProjectFile("boards.NDX")));
            Assert.False(File.Exists(ProjectFile("ports.NDX")));
            Assert.False(File.Exists(ProjectFile("units.NDX")));
        }

        [Fact]
        public void ModbusTcp_SecondIdenticalCallReusesWholeChainWithNoWrites()
        {
            DataOf(ProvisionModbus());
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            int backupsBefore = BackupFileCount();

            Dictionary<string, object> data = DataOf(ProvisionModbus());

            Assert.Empty(EntriesOf(data, "created"));
            List<Dictionary<string, object>> reused = EntriesOf(data, "reused");
            Assert.Equal(3, reused.Count);
            Assert.Equal("board", reused[0]["table"]);
            Assert.Equal("port", reused[1]["table"]);
            Assert.Equal("io_device", reused[2]["table"]);
            Assert.Null(data["operation_id"]);
            Assert.Empty(ListOf(data, "backups"));
            Assert.Equal("25", data["number"]); // adopted, not renumbered

            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
            Assert.Single(ListRows("board"));
            Assert.Single(ListRows("port"));
            Assert.Equal(25, ListRows("io_device").Count);
        }

        [Fact]
        public void ModbusTcp_SecondDeviceReusesExistingBoardAndPortWritesOnlyUnits()
        {
            DataOf(ProvisionModbus());
            Dictionary<string, string> boardsAndPortsBefore = HashesOf("BOARDS.DBF", "ports.DBF");
            int backupsBefore = BackupFileCount();

            Dictionary<string, object> data = DataOf(ProvisionModbus(Args("io_device_name", "ModbusDev2")));

            Dictionary<string, object> created = Assert.Single(EntriesOf(data, "created"));
            Assert.Equal("io_device", created["table"]);
            List<Dictionary<string, object>> reused = EntriesOf(data, "reused");
            Assert.Equal(2, reused.Count);
            Assert.Equal("board", reused[0]["table"]);
            Assert.Equal("port", reused[1]["table"]);
            Assert.Equal("26", data["number"]);

            AssertHashesUnchanged(boardsAndPortsBefore);
            Assert.Equal(backupsBefore + 1, BackupFileCount()); // units backup only
            Assert.Single(ListRows("board"));
            Assert.Single(ListRows("port"));
            Assert.Equal(26, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // OPC (OFSOPC): exact chain fields, chained not boardless
        // --------------------------------------------------------------

        [Fact]
        public void Opc_CreatesChainWithExactFieldsAndSecondCallReuses()
        {
            Dictionary<string, object> data = DataOf(ProvisionOpc());

            Assert.Equal("opc", data["preset"]);
            Assert.Equal("OpcBoard", data["board"]);
            Assert.Equal("OpcBoard", data["board_name"]);
            Assert.Equal("OpcPort", data["port"]);
            Assert.Equal("OpcPort", data["port_name"]);
            Assert.Equal("25", data["number"]);
            Assert.Equal(3, EntriesOf(data, "created").Count);
            Assert.False(string.IsNullOrEmpty((string)data["operation_id"]));
            Assert.Equal(3, ListOf(data, "backups").Count);

            // Chained, not boardless: board and port rows exist (a
            // MEMORY=TRUE emulation would have blank PORT instead).
            Dictionary<string, object> board = FindRow("board", "OpcBoard");
            Assert.Equal("LocalComputer", board["SERVER"]);
            Assert.Equal("OpcBoard", board["NAME"]);
            Assert.Equal("OFSOPC", board["TYPE"]);
            Assert.Equal("0", board["ADDR"]);
            Assert.Equal(string.Empty, board["PORT"]);
            Assert.Equal(string.Empty, board["INTERRUPT"]);
            Assert.Equal(string.Empty, board["OPTIONS"]);
            Assert.Equal(string.Empty, board["COMMENT"]);

            Dictionary<string, object> port = FindRow("port", "OpcPort");
            Assert.Equal("LocalComputer", port["SERVER"]);
            Assert.Equal("OpcPort", port["NAME"]);
            Assert.Equal("OpcBoard", port["BOARD"]);
            Assert.Equal(string.Empty, port["PORT"]);
            Assert.Equal(string.Empty, port["BAUD_RATE"]);
            Assert.Equal(string.Empty, port["DATA_BITS"]);
            Assert.Equal(string.Empty, port["STOP_BITS"]);
            Assert.Equal(string.Empty, port["PARITY"]);
            Assert.Equal(string.Empty, port["OPTIONS"]);
            Assert.Equal(string.Empty, port["COMMENT"]);

            Dictionary<string, object> unit = FindIoDevice("OpcDev");
            Assert.Equal("LocalComputer", unit["SERVER"]);
            Assert.Equal("OpcDev", unit["NAME"]);
            Assert.Equal("25", unit["NUMBER"]);
            Assert.Equal("OFSOPC", unit["PROTOCOL"]);
            Assert.Equal("1396", unit["PROTOCOLID"]);
            Assert.Equal("OFS", unit["DRIVERID"]);
            Assert.Equal("Primary", unit["MODE"]);
            Assert.Equal("1", unit["PRIORITY"]);
            Assert.Equal("OpcPort", unit["PORT"]);
            Assert.Equal(string.Empty, unit["ADDR"]);
            Assert.Equal(string.Empty, unit["CONNSTRING"]);
            Assert.Equal(string.Empty, unit["MEMORY"]);
            Assert.Equal(string.Empty, unit["PERSIST"]);
            Assert.Equal(string.Empty, unit["COMMENT"]);

            Dictionary<string, object> ioDevice = Assert.IsType<Dictionary<string, object>>(data["io_device"]);
            Assert.Equal("OpcBoard", ioDevice["board"]);
            Assert.Equal("OpcPort", ioDevice["port"]);

            // Idempotent recall reuses the whole chain with no writes.
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            int backupsBefore = BackupFileCount();
            Dictionary<string, object> again = DataOf(ProvisionOpc());
            Assert.Empty(EntriesOf(again, "created"));
            Assert.Equal(3, EntriesOf(again, "reused").Count);
            Assert.Null(again["operation_id"]);
            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
        }

        // --------------------------------------------------------------
        // Conflicts: whole chain batch fails, bytes identical
        // --------------------------------------------------------------

        [Fact]
        public void ModbusTcp_ConflictingExistingBoardTypeFailsWholeBatch()
        {
            DataOf(Call("upsert_record", Args(
                "table", "board", "project_name", ProjectName,
                "record", new Dictionary<string, object>
                {
                    { "SERVER", "LocalComputer" }, { "NAME", "ModbusBoard" }, { "TYPE", "SERIAL" }, { "ADDR", "0" }
                })));
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            int backupsBefore = BackupFileCount();

            ToolResult result = ProvisionModbus();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> conflict = Assert.Single(
                ListOf(ErrorDetailsOf(result), "conflicts").Cast<Dictionary<string, object>>());
            Assert.Equal("board", conflict["table"]);
            Dictionary<string, object> typeField = Assert.Single(
                ListOf(conflict, "fields").Cast<Dictionary<string, object>>());
            Assert.Equal("TYPE", typeField["field"]);
            Assert.Equal("TCPIP", typeField["expected"]);
            Assert.Equal("SERIAL", typeField["actual"]);

            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
            Assert.Empty(ListRows("port")); // no partial chain was written
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void ModbusTcp_ConflictingExistingUnitProtocolFailsBatch()
        {
            DataOf(ProvisionModbus(Args(
                "unit_overrides", new Dictionary<string, object> { { "PROTOCOL", "MODBUS30" } })));
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            int backupsBefore = BackupFileCount();

            ToolResult result = ProvisionModbus();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> conflict = Assert.Single(
                ListOf(ErrorDetailsOf(result), "conflicts").Cast<Dictionary<string, object>>());
            Assert.Equal("io_device", conflict["table"]);
            Assert.Contains(ListOf(conflict, "fields").Cast<Dictionary<string, object>>(), f =>
                string.Equals(Convert.ToString(f["field"]), "PROTOCOL", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(f["expected"]), "MODNET", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(f["actual"]), "MODBUS30", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
            Assert.Equal(25, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // Overrides: board/port/unit each win over preset values
        // --------------------------------------------------------------

        [Fact]
        public void ChainOverrides_BoardPortAndUnitEachWinAndRecallReuses()
        {
            Dictionary<string, object> extra = Args(
                "board_overrides", new Dictionary<string, object>
                {
                    { "ADDR", "16" }, { "OPTIONS", "-K" }, { "COMMENT", "Custom board" }
                },
                "port_overrides", new Dictionary<string, object>
                {
                    { "OPTIONS", "-I192.168.1.20 -P502 -T" }, { "PORT", "3" }
                },
                "unit_overrides", new Dictionary<string, object>
                {
                    { "ADDR", "7" }, { "COMMENT", "Line PLC" }
                });

            DataOf(ProvisionModbus(extra));

            Dictionary<string, object> board = FindRow("board", "ModbusBoard");
            Assert.Equal("TCPIP", board["TYPE"]); // preset value kept
            Assert.Equal("16", board["ADDR"]); // override wins over "0"
            Assert.Equal("-K", board["OPTIONS"]);
            Assert.Equal("Custom board", board["COMMENT"]);

            Dictionary<string, object> port = FindRow("port", "ModbusPort");
            Assert.Equal("-I192.168.1.20 -P502 -T", port["OPTIONS"]); // override wins over ""
            Assert.Equal("3", port["PORT"]);
            Assert.Equal("ModbusBoard", port["BOARD"]);

            Dictionary<string, object> unit = FindIoDevice("ModbusDev");
            Assert.Equal("MODNET", unit["PROTOCOL"]); // preset value kept
            Assert.Equal("7", unit["ADDR"]); // override wins over ""
            Assert.Equal("Line PLC", unit["COMMENT"]);
            Assert.Equal("ModbusPort", unit["PORT"]);

            // Repeating the same overrides reuses the whole chain;
            // dropping them would now conflict (overrides are ensured).
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            Dictionary<string, object> again = DataOf(ProvisionModbus(extra));
            Assert.Empty(EntriesOf(again, "created"));
            Assert.Equal(3, EntriesOf(again, "reused").Count);
            AssertHashesUnchanged(before);
        }

        [Fact]
        public void ChainOverrides_IdentityLinkAndUnknownFieldsRejected()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult boardServer = ProvisionModbus(Args(
                "board_overrides", new Dictionary<string, object> { { "SERVER", "OtherComputer" } }));
            Assert.False(boardServer.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, boardServer.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(boardServer)), i =>
                string.Equals(Convert.ToString(i["field"]), "SERVER", StringComparison.Ordinal));

            ToolResult portBoard = ProvisionModbus(Args(
                "port_overrides", new Dictionary<string, object> { { "BOARD", "OtherBoard" } }));
            Assert.False(portBoard.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(portBoard)), i =>
                string.Equals(Convert.ToString(i["field"]), "BOARD", StringComparison.Ordinal));

            ToolResult unitPort = ProvisionModbus(Args(
                "unit_overrides", new Dictionary<string, object> { { "PORT", "OtherPort" } }));
            Assert.False(unitPort.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(unitPort)), i =>
                string.Equals(Convert.ToString(i["field"]), "PORT", StringComparison.Ordinal));

            ToolResult unknownBoard = ProvisionOpc(Args(
                "board_overrides", new Dictionary<string, object> { { "BOGUS", "x" } }));
            Assert.False(unknownBoard.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(unknownBoard)), i =>
                string.Equals(Convert.ToString(i["field"]), "BOGUS", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // Argument + reference validation
        // --------------------------------------------------------------

        [Fact]
        public void ChainPresets_MissingBoardOrPortNameFailValidation()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult neither = Call("provision_io_device", Args(
                "project_name", ProjectName, "preset", "modbus_tcp",
                "io_device_name", "ModbusDev", "computer_name", "LocalComputer"));
            Assert.False(neither.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, neither.Error.Code);
            List<Dictionary<string, object>> issues = IssuesOf(ErrorDetailsOf(neither));
            Assert.Contains(issues, i => string.Equals(Convert.ToString(i["field"]), "board_name", StringComparison.Ordinal));
            Assert.Contains(issues, i => string.Equals(Convert.ToString(i["field"]), "port_name", StringComparison.Ordinal));

            ToolResult opcMissing = Call("provision_io_device", Args(
                "project_name", ProjectName, "preset", "opc",
                "io_device_name", "OpcDev", "computer_name", "LocalComputer",
                "board_name", "OpcBoard"));
            Assert.False(opcMissing.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(opcMissing)), i =>
                string.Equals(Convert.ToString(i["field"]), "port_name", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void ChainPresets_MissingComputerFailsServerReferenceValidation()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult result = ProvisionModbus(Args("computer_name", "NoSuchComputer"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            List<Dictionary<string, object>> issues = IssuesOf(ErrorDetailsOf(result));
            Assert.Contains(issues, i =>
                string.Equals(Convert.ToString(i["field"]), "SERVER", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(i["referenced_table"]), "computer", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // NUMBER sequencing across presets
        // --------------------------------------------------------------

        [Fact]
        public void NumberSequencing_AcrossPresets()
        {
            Assert.Equal("25", DataOf(ProvisionModbus())["number"]);
            Assert.Equal("26", DataOf(ProvisionOpc())["number"]);
            Assert.Equal("27", DataOf(ProvisionMemory())["number"]);

            // Explicit number on a chain preset, then the next auto follows it.
            Dictionary<string, object> explicitData = DataOf(ProvisionOpc(Args(
                "io_device_name", "OpcDev2", "board_name", "OpcBoard2", "port_name", "OpcPort2", "number", 42)));
            Assert.Equal("42", explicitData["number"]);
            Assert.Equal("42", FindIoDevice("OpcDev2")["NUMBER"]);

            Dictionary<string, object> autoData = DataOf(ProvisionModbus(Args(
                "io_device_name", "ModbusDev2", "board_name", "ModbusBoard2", "port_name", "ModbusPort2")));
            Assert.Equal("43", autoData["number"]);
            Assert.Equal("43", FindIoDevice("ModbusDev2")["NUMBER"]);

            // Identical recalls adopt their existing numbers.
            Assert.Equal("25", DataOf(ProvisionModbus())["number"]);
            Assert.Equal("26", DataOf(ProvisionOpc())["number"]);
        }

        // --------------------------------------------------------------
        // Write guards (same pipeline as #8, one case)
        // --------------------------------------------------------------

        [Fact]
        public void Guard_StudioRunningBlocksChainProvision()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            _host.StudioRunning = true;

            ToolResult result = ProvisionModbus();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            AssertHashesUnchanged(before);
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void Guard_RuntimeRunningBlocksChainProvision()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            _host.RuntimeRunning = true;

            ToolResult result = ProvisionModbus();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Assert.Equal("runtime_running", ErrorDetailsOf(result)["reason"]);
            AssertHashesUnchanged(before);
        }
    }
}
