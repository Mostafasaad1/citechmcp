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
    /// End-to-end tests for <c>provision_io_device</c> raw (preset-less)
    /// mode through the dispatch boundary against temp copies of the
    /// captured minimal-project fixture. Raw mode (ticket #9 follow-up):
    /// preset absent/null/empty, every non-identity field comes only from
    /// board_overrides/port_overrides/unit_overrides, board_name+port_name
    /// together select the chain form, neither selects unit-only, and
    /// exactly one is a validation error. No preset default may leak.
    /// The real install is never written.
    /// </summary>
    public sealed class RawIoDeviceProvisionTests : IDisposable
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

        public RawIoDeviceProvisionTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpRawIoTests-" + Guid.NewGuid().ToString("N"));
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

        /// <summary>Raw call: no preset key unless the caller adds one via <paramref name="extra"/>.</summary>
        private ToolResult ProvisionRaw(Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "io_device_name", "RawDev",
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

        private static Dictionary<string, object> RawChainExtra()
        {
            return Args(
                "board_name", "RawBoard",
                "port_name", "RawPort",
                "number", 31,
                "board_overrides", new Dictionary<string, object>
                {
                    { "TYPE", "S7TCP" }, { "ADDR", "4" }, { "OPTIONS", "-X" }
                },
                "port_overrides", new Dictionary<string, object>
                {
                    { "PORT", "2" }, { "BAUD_RATE", "19200" }, { "OPTIONS", "-I10.0.0.5 -P2000 -T" }
                },
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "S7TCP" }, { "PROTOCOLID", "9001" }, { "ADDR", "PLC1" },
                    { "MODE", "Primary" }, { "COMMENT", "Raw PLC" }
                });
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
        // Raw chain: exact override-only fields, no preset defaults
        // --------------------------------------------------------------

        [Fact]
        public void RawChain_CreatesExactFieldsFromOverridesOnly_AndRecallReuses()
        {
            Dictionary<string, object> data = DataOf(ProvisionRaw(RawChainExtra()));

            Assert.Equal("raw", data["preset"]);
            Assert.Equal("RawDev", data["io_device_name"]);
            Assert.Equal("LocalComputer", data["computer_name"]);
            Assert.Equal("RawBoard", data["board"]);
            Assert.Equal("RawBoard", data["board_name"]);
            Assert.Equal("RawPort", data["port"]);
            Assert.Equal("RawPort", data["port_name"]);
            Assert.Equal("31", data["number"]); // explicit number wins

            Dictionary<string, object> ioDevice = Assert.IsType<Dictionary<string, object>>(data["io_device"]);
            Assert.Equal("RawDev", ioDevice["name"]);
            Assert.Equal("31", ioDevice["number"]);
            Assert.Equal("RawBoard", ioDevice["board"]);
            Assert.Equal("RawPort", ioDevice["port"]);

            List<Dictionary<string, object>> created = EntriesOf(data, "created");
            Assert.Equal(3, created.Count);
            Assert.Equal("board", created[0]["table"]);
            Assert.Equal("port", created[1]["table"]);
            Assert.Equal("io_device", created[2]["table"]);
            Assert.Empty(EntriesOf(data, "reused"));
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            Assert.Equal(3, BackupFileCount());
            foreach (string backup in ListOf(data, "backups").Select(b => (string)b))
            {
                Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backup));
            }

            // Exact persisted Board fields: overrides + computed identity only.
            Dictionary<string, object> board = FindRow("board", "RawBoard");
            Assert.Equal("LocalComputer", board["SERVER"]);
            Assert.Equal("RawBoard", board["NAME"]);
            Assert.Equal("S7TCP", board["TYPE"]);
            Assert.Equal("4", board["ADDR"]);
            Assert.Equal("-X", board["OPTIONS"]);
            Assert.Equal(string.Empty, board["PORT"]); // no preset default leak
            Assert.Equal(string.Empty, board["INTERRUPT"]);
            Assert.Equal(string.Empty, board["COMMENT"]);

            Dictionary<string, object> port = FindRow("port", "RawPort");
            Assert.Equal("LocalComputer", port["SERVER"]);
            Assert.Equal("RawPort", port["NAME"]);
            Assert.Equal("RawBoard", port["BOARD"]); // computed link
            Assert.Equal("2", port["PORT"]);
            Assert.Equal("19200", port["BAUD_RATE"]);
            Assert.Equal(string.Empty, port["DATA_BITS"]); // no preset default leak
            Assert.Equal(string.Empty, port["STOP_BITS"]);
            Assert.Equal(string.Empty, port["PARITY"]);
            Assert.Equal("-I10.0.0.5 -P2000 -T", port["OPTIONS"]);
            Assert.Equal(string.Empty, port["COMMENT"]);

            Dictionary<string, object> unit = FindRow("io_device", "RawDev");
            Assert.Equal("LocalComputer", unit["SERVER"]);
            Assert.Equal("RawDev", unit["NAME"]);
            Assert.Equal("31", unit["NUMBER"]);
            Assert.Equal("S7TCP", unit["PROTOCOL"]);
            Assert.Equal("9001", unit["PROTOCOLID"]);
            Assert.Equal("Primary", unit["MODE"]); // supplied via override, not a default
            Assert.Equal("RawPort", unit["PORT"]); // computed link
            Assert.Equal("PLC1", unit["ADDR"]);
            Assert.Equal("Raw PLC", unit["COMMENT"]);
            Assert.Equal(string.Empty, unit["DRIVERID"]); // no preset default leak
            Assert.Equal(string.Empty, unit["CONNSTRING"]);
            Assert.Equal(string.Empty, unit["MEMORY"]);
            Assert.Equal(string.Empty, unit["PERSIST"]);

            Assert.False(File.Exists(ProjectFile("boards.NDX")));
            Assert.False(File.Exists(ProjectFile("ports.NDX")));
            Assert.False(File.Exists(ProjectFile("units.NDX")));

            // Identical raw recall reuses the whole chain with no writes.
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            int backupsBefore = BackupFileCount();
            Dictionary<string, object> again = DataOf(ProvisionRaw(RawChainExtra()));
            Assert.Equal("raw", again["preset"]);
            Assert.Empty(EntriesOf(again, "created"));
            Assert.Equal(3, EntriesOf(again, "reused").Count);
            Assert.Null(again["operation_id"]);
            Assert.Equal("31", again["number"]);
            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
            Assert.Single(ListRows("board"));
            Assert.Single(ListRows("port"));
            Assert.Equal(25, ListRows("io_device").Count);
        }

        [Fact]
        public void RawChain_BoardWithoutTypeFailsValidation()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult result = ProvisionRaw(Args(
                "board_name", "RawBoard",
                "port_name", "RawPort",
                "unit_overrides", new Dictionary<string, object> { { "PROTOCOL", "S7TCP" } }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(result)), i =>
                string.Equals(Convert.ToString(i["field"]), "TYPE", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(i["table"]), "board", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void RawChain_IdentityAndLinkOverrideFieldsRejected()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            Dictionary<string, object> extra = RawChainExtra();
            extra["board_overrides"] = new Dictionary<string, object> { { "TYPE", "S7TCP" }, { "SERVER", "OtherComputer" } };
            ToolResult boardServer = ProvisionRaw(extra);
            Assert.False(boardServer.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(boardServer)), i =>
                string.Equals(Convert.ToString(i["field"]), "SERVER", StringComparison.Ordinal));

            extra = RawChainExtra();
            extra["unit_overrides"] = new Dictionary<string, object> { { "PROTOCOL", "S7TCP" }, { "PORT", "OtherPort" } };
            ToolResult unitPort = ProvisionRaw(extra);
            Assert.False(unitPort.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(unitPort)), i =>
                string.Equals(Convert.ToString(i["field"]), "PORT", StringComparison.Ordinal));

            extra = RawChainExtra();
            extra["port_overrides"] = new Dictionary<string, object> { { "BOARD", "OtherBoard" } };
            ToolResult portBoard = ProvisionRaw(extra);
            Assert.False(portBoard.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(portBoard)), i =>
                string.Equals(Convert.ToString(i["field"]), "BOARD", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // Raw unit-only: MEMORY exemption boundaries + PROTOCOL required
        // --------------------------------------------------------------

        [Fact]
        public void RawUnitOnly_MemoryTrueBlankPortPassesWithNoPresetDefaults()
        {
            Dictionary<string, object> data = DataOf(ProvisionRaw(Args(
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "GENERIC" }, { "MEMORY", "TRUE" }, { "PERSIST", "TRUE" }
                })));

            Assert.Equal("raw", data["preset"]);
            Assert.Null(data["board"]);
            Assert.Null(data["board_name"]);
            Assert.Null(data["port"]);
            Assert.Null(data["port_name"]);
            Assert.Equal("25", data["number"]); // auto-sequenced (fixture max 24)

            Dictionary<string, object> created = Assert.Single(EntriesOf(data, "created"));
            Assert.Equal("io_device", created["table"]);
            Assert.Equal(1, BackupFileCount()); // units only

            Dictionary<string, object> unit = FindRow("io_device", "RawDev");
            Assert.Equal("LocalComputer", unit["SERVER"]);
            Assert.Equal("25", unit["NUMBER"]);
            Assert.Equal("GENERIC", unit["PROTOCOL"]);
            Assert.Equal("TRUE", unit["MEMORY"]);
            Assert.Equal("TRUE", unit["PERSIST"]);
            Assert.Equal(string.Empty, unit["PORT"]);
            Assert.Equal(string.Empty, unit["ADDR"]);
            // No preset default leaks: memory_disk would have frozen
            // PROTOCOLID=GENERIC, MODE=Primary - raw leaves both blank.
            Assert.Equal(string.Empty, unit["PROTOCOLID"]);
            Assert.Equal(string.Empty, unit["MODE"]);
            Assert.Equal(string.Empty, unit["DRIVERID"]);

            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));

            // Recall with the same overrides reuses; MODE stays blank.
            Dictionary<string, object> again = DataOf(ProvisionRaw(Args(
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "GENERIC" }, { "MEMORY", "TRUE" }, { "PERSIST", "TRUE" }
                })));
            Assert.Single(EntriesOf(again, "reused"));
            Assert.Equal("25", again["number"]);
        }

        [Fact]
        public void RawUnitOnly_NonMemoryBlankPortRejected()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult result = ProvisionRaw(Args(
                "unit_overrides", new Dictionary<string, object> { { "PROTOCOL", "MODNET" } }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(result)), i =>
                string.Equals(Convert.ToString(i["field"]), "PORT", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void RawUnitOnly_MissingProtocolRejected()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            // MEMORY=TRUE passes the PORT exemption, so the PROTOCOL
            // required-field check is the one that must fail the batch.
            ToolResult result = ProvisionRaw(Args(
                "unit_overrides", new Dictionary<string, object> { { "MEMORY", "TRUE" } }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(result)), i =>
                string.Equals(Convert.ToString(i["field"]), "PROTOCOL", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(i["table"]), "io_device", StringComparison.Ordinal));
            Assert.DoesNotContain(IssuesOf(ErrorDetailsOf(result)), i =>
                string.Equals(Convert.ToString(i["field"]), "PORT", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Equal(24, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // Raw form selection: exactly one name / unit-only overrides
        // --------------------------------------------------------------

        [Fact]
        public void Raw_ExactlyOneOfBoardOrPortNameRejected()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult boardOnly = ProvisionRaw(Args(
                "board_name", "RawBoard",
                "unit_overrides", new Dictionary<string, object> { { "PROTOCOL", "S7TCP" } }));
            Assert.False(boardOnly.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, boardOnly.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(boardOnly)), i =>
                string.Equals(Convert.ToString(i["field"]), "port_name", StringComparison.Ordinal));

            ToolResult portOnly = ProvisionRaw(Args(
                "port_name", "RawPort",
                "unit_overrides", new Dictionary<string, object> { { "PROTOCOL", "S7TCP" } }));
            Assert.False(portOnly.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(portOnly)), i =>
                string.Equals(Convert.ToString(i["field"]), "board_name", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void RawUnitOnly_BoardOrPortOverridesRejected()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult boardOverrides = ProvisionRaw(Args(
                "board_overrides", new Dictionary<string, object> { { "TYPE", "S7TCP" } },
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "GENERIC" }, { "MEMORY", "TRUE" }
                }));
            Assert.False(boardOverrides.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(boardOverrides)), i =>
                string.Equals(Convert.ToString(i["field"]), "board_overrides", StringComparison.Ordinal));

            ToolResult portOverrides = ProvisionRaw(Args(
                "port_overrides", new Dictionary<string, object> { { "OPTIONS", "-T" } },
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "GENERIC" }, { "MEMORY", "TRUE" }
                }));
            Assert.False(portOverrides.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(portOverrides)), i =>
                string.Equals(Convert.ToString(i["field"]), "port_overrides", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void Raw_NullOrEmptyPresetSelectsRawMode()
        {
            Dictionary<string, object> emptyPreset = DataOf(ProvisionRaw(Args(
                "preset", string.Empty,
                "io_device_name", "RawEmptyDev",
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "GENERIC" }, { "MEMORY", "TRUE" }
                })));
            Assert.Equal("raw", emptyPreset["preset"]);
            Assert.Equal("25", emptyPreset["number"]);

            Dictionary<string, object> nullPreset = DataOf(ProvisionRaw(Args(
                "preset", null,
                "io_device_name", "RawNullDev",
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "GENERIC" }, { "MEMORY", "TRUE" }
                })));
            Assert.Equal("raw", nullPreset["preset"]);
            Assert.Equal("26", nullPreset["number"]); // sequencing continues across raw calls

            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
        }
    }
}
