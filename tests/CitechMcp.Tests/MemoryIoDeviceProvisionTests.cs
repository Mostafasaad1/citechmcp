using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>provision_io_device</c> (memory_disk preset)
    /// through the dispatch boundary against temp copies of the captured
    /// minimal-project fixture. The memory_disk preset is boardless/
    /// portless (researched model): it ensures only the units.DBF row with
    /// MEMORY=TRUE and blank PORT/ADDR. The real install is never written.
    /// </summary>
    public sealed class MemoryIoDeviceProvisionTests : IDisposable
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

        public MemoryIoDeviceProvisionTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpMemoryIoTests-" + Guid.NewGuid().ToString("N"));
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

        private ToolResult Provision(Dictionary<string, object> extra = null, string projectName = ProjectName)
        {
            Dictionary<string, object> args = Args(
                "project_name", projectName,
                "preset", "memory_disk",
                "io_device_name", "MemDev",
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

        private Dictionary<string, object> FindIoDevice(string name)
        {
            return Assert.Single(ListRows("io_device"),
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
        // Creation: exact preset fields, boardless/portless, result refs
        // --------------------------------------------------------------

        [Fact]
        public void MemoryPreset_CreatesPortlessUnitWithExactFieldsAndResultReferences()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            byte[] unitsBefore = File.ReadAllBytes(ProjectFile("units.DBF"));
            int backupsBefore = BackupFileCount();

            Dictionary<string, object> data = DataOf(Provision());

            Assert.Equal("memory_disk", data["preset"]);
            Assert.Equal(ProjectName, data["project_name"]);
            Assert.Equal("MemDev", data["io_device_name"]);
            Assert.Equal("LocalComputer", data["computer_name"]);
            Assert.Equal("LocalComputer", data["server"]);
            Assert.Null(data["board"]);
            Assert.Null(data["port"]);
            // Fixture units carry NUMBER 1..24, so the next unused number is 25.
            Assert.Equal("25", data["number"]);

            Dictionary<string, object> ioDevice = Assert.IsType<Dictionary<string, object>>(data["io_device"]);
            Assert.Equal("MemDev", ioDevice["name"]);
            Assert.Equal("25", ioDevice["number"]);
            Assert.Equal("LocalComputer", ioDevice["server"]);
            Assert.Null(ioDevice["port"]);
            Assert.Null(ioDevice["board"]);

            Dictionary<string, object> created = Assert.Single(EntriesOf(data, "created"));
            Assert.Equal("io_device", created["table"]);
            Assert.Equal("units.DBF", created["dbf_file"]);
            Dictionary<string, object> createdKey = Assert.IsType<Dictionary<string, object>>(created["key"]);
            Assert.Equal("LocalComputer", createdKey["SERVER"]);
            Assert.Equal("MemDev", createdKey["NAME"]);
            Assert.Empty(EntriesOf(data, "reused"));

            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            List<string> backups = ListOf(data, "backups").Select(b => (string)b).ToList();
            Assert.Equal(backupsBefore + 1, BackupFileCount());
            string backup = Assert.Single(backups);
            Assert.True(File.Exists(backup));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backup));
            Assert.Equal(unitsBefore, File.ReadAllBytes(backup));

            // Exact persisted preset fields via the list path (decoded engine view).
            Dictionary<string, object> row = FindIoDevice("MemDev");
            Assert.Equal("LocalComputer", row["SERVER"]);
            Assert.Equal("MemDev", row["NAME"]);
            Assert.Equal("25", row["NUMBER"]);
            Assert.Equal("GENERIC", row["PROTOCOL"]);
            Assert.Equal("GENERIC", row["PROTOCOLID"]);
            Assert.Equal("Primary", row["MODE"]);
            Assert.Equal("1", row["PRIORITY"]);
            Assert.Equal(string.Empty, row["PORT"]);
            Assert.Equal(string.Empty, row["ADDR"]);
            Assert.Equal("TRUE", row["MEMORY"]);
            Assert.Equal("TRUE", row["PERSIST"]);
            Assert.Equal(string.Empty, row["COMMENT"]);
            Assert.Equal(string.Empty, row["CONNSTRING"]);
            Assert.Equal(string.Empty, row["DRIVERID"]);

            // Boardless/portless model: no Board/Port rows are created and
            // their tables (and indexes) are untouched; only units changed.
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(before["BOARDS.DBF"], HashOf(ProjectFile("BOARDS.DBF")));
            Assert.Equal(before["ports.DBF"], HashOf(ProjectFile("ports.DBF")));
            Assert.True(File.Exists(ProjectFile("ports.NDX")));
            Assert.False(File.Exists(ProjectFile("units.NDX"))); // written table .ndx invalidated
            Assert.Equal(25, ListRows("io_device").Count);
        }

        [Fact]
        public void MemoryPreset_SecondIdenticalCallReusesEverythingWithNoWrites()
        {
            DataOf(Provision());
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            int backupsBefore = BackupFileCount();

            Dictionary<string, object> data = DataOf(Provision());

            Assert.Empty(EntriesOf(data, "created"));
            Dictionary<string, object> reused = Assert.Single(EntriesOf(data, "reused"));
            Assert.Equal("io_device", reused["table"]);
            Assert.Null(data["operation_id"]);
            Assert.Empty(ListOf(data, "backups"));
            Assert.Equal("25", data["number"]); // auto number adopted from the existing row, not renumbered

            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
            Assert.Equal(25, ListRows("io_device").Count);
        }

        [Fact]
        public void MemoryPreset_ExistingIdenticalRowCreatedExternallyIsReusedAndAdoptsItsNumber()
        {
            DataOf(Call("upsert_record", Args(
                "table", "io_device", "project_name", ProjectName,
                "record", new Dictionary<string, object>
                {
                    { "SERVER", "LocalComputer" }, { "NAME", "AdoptedDev" }, { "NUMBER", "77" },
                    { "PROTOCOL", "GENERIC" }, { "PROTOCOLID", "GENERIC" }, { "MODE", "Primary" },
                    { "PRIORITY", "1" },
                    { "PORT", string.Empty }, { "ADDR", string.Empty },
                    { "MEMORY", "TRUE" }, { "PERSIST", "TRUE" }
                })));
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            Dictionary<string, object> data = DataOf(Provision(Args("io_device_name", "AdoptedDev")));

            Assert.Empty(EntriesOf(data, "created"));
            Assert.Single(EntriesOf(data, "reused"));
            Assert.Equal("77", data["number"]);
            Assert.Null(data["operation_id"]);
            AssertHashesUnchanged(before);
            Assert.Equal("77", FindIoDevice("AdoptedDev")["NUMBER"]);
        }

        // --------------------------------------------------------------
        // Number sequencing
        // --------------------------------------------------------------

        [Fact]
        public void MemoryPreset_NumberSequencing_ExplicitThenNextAuto()
        {
            Dictionary<string, object> explicitData = DataOf(Provision(Args(
                "io_device_name", "NumberedDev", "number", 42)));
            Assert.Equal("42", explicitData["number"]);
            Assert.Equal("42", FindIoDevice("NumberedDev")["NUMBER"]);

            // Next auto number is max(1..24, 42) + 1 = 43.
            Dictionary<string, object> autoData = DataOf(Provision(Args("io_device_name", "NextDev")));
            Assert.Equal("43", autoData["number"]);
            Assert.Equal("43", FindIoDevice("NextDev")["NUMBER"]);

            // A second identical recall of the auto-numbered device reuses 43.
            Dictionary<string, object> recalled = DataOf(Provision(Args("io_device_name", "NextDev")));
            Assert.Equal("43", recalled["number"]);
            Assert.Single(EntriesOf(recalled, "reused"));
        }

        [Fact]
        public void MemoryPreset_ExplicitNumberAlreadyUsedByAnotherDeviceFails()
        {
            // Fixture NUMBER 1 belongs to the grandfathered "Internal" row.
            ToolResult result = Provision(Args("number", 1));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(result)), i =>
                string.Equals(Convert.ToString(i["field"]), "NUMBER", StringComparison.Ordinal));
            Assert.Equal(24, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // Conflicts: whole batch fails, bytes identical
        // --------------------------------------------------------------

        [Fact]
        public void MemoryPreset_ConflictingExistingUnitFailsBatchAndLeavesBytesIdentical()
        {
            DataOf(Provision(Args(
                "unit_overrides", new Dictionary<string, object> { { "PROTOCOL", "OFSOPC" } })));

            Dictionary<string, string> before = HashesOf(AffectedFiles);
            int backupsBefore = BackupFileCount();

            ToolResult result = Provision();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Dictionary<string, object> conflict = Assert.Single(
                ListOf(details, "conflicts").Cast<Dictionary<string, object>>());
            Assert.Equal("io_device", conflict["table"]);
            Dictionary<string, object> protocolField = Assert.Single(
                ListOf(conflict, "fields").Cast<Dictionary<string, object>>());
            Assert.Equal("PROTOCOL", protocolField["field"]);
            Assert.Equal("GENERIC", protocolField["expected"]);
            Assert.Equal("OFSOPC", protocolField["actual"]);

            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
            Assert.Equal("OFSOPC", FindIoDevice("MemDev")["PROTOCOL"]);
        }

        // --------------------------------------------------------------
        // Overrides
        // --------------------------------------------------------------

        [Fact]
        public void MemoryPreset_UnitOverridesWinOverPresetValues()
        {
            Dictionary<string, object> data = DataOf(Provision(Args(
                "unit_overrides", new Dictionary<string, object>
                {
                    { "protocol", "OFSOPC" },
                    { "PROTOCOLID", "1396" },
                    { "COMMENT", "Emulated OFS device" }
                })));

            Assert.Equal("25", data["number"]);
            Dictionary<string, object> row = FindIoDevice("MemDev");
            Assert.Equal("OFSOPC", row["PROTOCOL"]);
            Assert.Equal("1396", row["PROTOCOLID"]);
            Assert.Equal("Emulated OFS device", row["COMMENT"]);
            // Non-overridden preset values still apply.
            Assert.Equal("TRUE", row["MEMORY"]);
            Assert.Equal("TRUE", row["PERSIST"]);
            Assert.Equal("Primary", row["MODE"]);
            Assert.Equal("1", row["PRIORITY"]);
            Assert.Equal(string.Empty, row["PORT"]);

            // Repeating the same overrides reuses; dropping them now conflicts.
            Dictionary<string, object> again = DataOf(Provision(Args(
                "unit_overrides", new Dictionary<string, object>
                {
                    { "PROTOCOL", "OFSOPC" }, { "PROTOCOLID", "1396" }, { "COMMENT", "Emulated OFS device" }
                })));
            Assert.Single(EntriesOf(again, "reused"));
        }

        [Fact]
        public void MemoryPreset_UnknownOrIdentityOverrideFieldsFailValidation()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult unknown = Provision(Args(
                "unit_overrides", new Dictionary<string, object> { { "BOGUS", "x" } }));
            Assert.False(unknown.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, unknown.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(unknown)), i =>
                string.Equals(Convert.ToString(i["field"]), "BOGUS", StringComparison.Ordinal));

            ToolResult identity = Provision(Args(
                "unit_overrides", new Dictionary<string, object> { { "SERVER", "OtherComputer" } }));
            Assert.False(identity.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, identity.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(identity)), i =>
                string.Equals(Convert.ToString(i["field"]), "SERVER", StringComparison.Ordinal));

            ToolResult numberOverride = Provision(Args(
                "unit_overrides", new Dictionary<string, object> { { "NUMBER", "9" } }));
            Assert.False(numberOverride.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(numberOverride)), i =>
                string.Equals(Convert.ToString(i["field"]), "NUMBER", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Equal(24, ListRows("io_device").Count);
        }

        // --------------------------------------------------------------
        // Reference validation + MEMORY exemption boundaries
        // --------------------------------------------------------------

        [Fact]
        public void MemoryPreset_MissingComputerFailsServerReferenceValidation()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult result = Provision(Args("computer_name", "NoSuchComputer"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> issue = Assert.Single(IssuesOf(ErrorDetailsOf(result)));
            Assert.Equal("SERVER", issue["field"]);
            Assert.Equal("computer", issue["referenced_table"]);
            Dictionary<string, object> referencedKey = Assert.IsType<Dictionary<string, object>>(issue["referenced_key"]);
            Assert.Equal("NoSuchComputer", referencedKey["NAME"]);

            AssertHashesUnchanged(before);
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void GenericUpsert_MemoryBlankPortPassesButNonMemoryBlankPortStillFails()
        {
            // The MEMORY exemption is in generic reference validation too:
            // a MEMORY=TRUE row with blank PORT validates on an existing
            // Computer...
            DataOf(Call("upsert_record", Args(
                "table", "io_device", "project_name", ProjectName,
                "record", new Dictionary<string, object>
                {
                    { "SERVER", "LocalComputer" }, { "NAME", "GenMem" },
                    { "PROTOCOL", "GENERIC" }, { "MEMORY", "TRUE" }
                })));
            Assert.Equal(string.Empty, FindIoDevice("GenMem")["PORT"]);

            // ...while a non-memory row with blank PORT still fails.
            ToolResult nonMemory = Call("upsert_record", Args(
                "table", "io_device", "project_name", ProjectName,
                "record", new Dictionary<string, object>
                {
                    { "SERVER", "LocalComputer" }, { "NAME", "GenNonMem" }, { "PROTOCOL", "MODBUS" }
                }));
            Assert.False(nonMemory.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, nonMemory.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(nonMemory)), i =>
                string.Equals(Convert.ToString(i["field"]), "PORT", StringComparison.Ordinal));
        }

        [Fact]
        public void GenericUpsert_GrandfatheredIoserverMemoryRowStillFailsServerValidation()
        {
            // Fixture DISK_PLC is MEMORY=TRUE with blank PORT but
            // SERVER=IOServer, which names no Computer: the exemption
            // waives PORT only, so patching it still fails on SERVER.
            ToolResult result = Call("upsert_record", Args(
                "table", "io_device", "project_name", ProjectName,
                "record", new Dictionary<string, object>
                {
                    { "SERVER", "IOServer" }, { "NAME", "DISK_PLC" }, { "COMMENT", "patched" }
                }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            List<Dictionary<string, object>> issues = IssuesOf(ErrorDetailsOf(result));
            Assert.Contains(issues, i =>
                string.Equals(Convert.ToString(i["field"]), "SERVER", StringComparison.Ordinal));
            Assert.DoesNotContain(issues, i =>
                string.Equals(Convert.ToString(i["field"]), "PORT", StringComparison.Ordinal));
            Assert.Equal("Register Image - on Hard DisK", FindIoDevice("DISK_PLC")["COMMENT"]);
        }

        // --------------------------------------------------------------
        // Argument validation
        // --------------------------------------------------------------

        [Fact]
        public void MemoryPreset_MissingRequiredNamesAndUnknownPresetFailValidation()
        {
            ToolResult missing = Call("provision_io_device", Args(
                "project_name", ProjectName, "preset", "memory_disk"));
            Assert.False(missing.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, missing.Error.Code);
            List<Dictionary<string, object>> issues = IssuesOf(ErrorDetailsOf(missing));
            Assert.Contains(issues, i => string.Equals(Convert.ToString(i["field"]), "io_device_name", StringComparison.Ordinal));
            Assert.Contains(issues, i => string.Equals(Convert.ToString(i["field"]), "computer_name", StringComparison.Ordinal));

            // Ticket #9 registered modbus_tcp/opc, so the unknown-preset
            // example now uses a name that is still not registered; the
            // allowed list now carries all three presets.
            ToolResult unknownPreset = Provision(Args("preset", "no_such_preset"));
            Assert.False(unknownPreset.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, unknownPreset.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(unknownPreset);
            Assert.Contains(IssuesOf(details), i =>
                string.Equals(Convert.ToString(i["field"]), "preset", StringComparison.Ordinal));
            List<string> allowedPresets = ListOf(details, "allowed_presets").Select(v => (string)v).ToList();
            Assert.Contains("memory_disk", allowedPresets);
            Assert.Contains("modbus_tcp", allowedPresets);
            Assert.Contains("opc", allowedPresets);
        }

        [Fact]
        public void MemoryPreset_BoardOrPortNamesSuppliedAreValidationErrors()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult board = Provision(Args("board_name", "Board1"));
            Assert.False(board.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, board.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(board)), i =>
                string.Equals(Convert.ToString(i["field"]), "board_name", StringComparison.Ordinal));

            ToolResult port = Provision(Args("port_name", "Port1"));
            Assert.False(port.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, port.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(port)), i =>
                string.Equals(Convert.ToString(i["field"]), "port_name", StringComparison.Ordinal));

            ToolResult boardOverrides = Provision(Args(
                "board_overrides", new Dictionary<string, object> { { "TYPE", "MODBUS" } }));
            Assert.False(boardOverrides.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(boardOverrides)), i =>
                string.Equals(Convert.ToString(i["field"]), "board_overrides", StringComparison.Ordinal));

            AssertHashesUnchanged(before);
            Assert.Equal(24, ListRows("io_device").Count);
        }

        [Fact]
        public void MemoryPreset_OversizedIoDeviceNameFailsFieldOverflowAndWritesNothing()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            // 32 chars exceeds units NAME(31).
            ToolResult result = Provision(Args("io_device_name", new string('m', 32)));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.FieldOverflow, result.Error.Code);
            Assert.Equal("field_overflow", result.Error.WireCode);
            Assert.Contains(IssuesOf(ErrorDetailsOf(result)), i =>
                string.Equals(Convert.ToString(i["field"]), "NAME", StringComparison.Ordinal) && (int)i["width"] == 31);
            AssertHashesUnchanged(before);
        }

        // --------------------------------------------------------------
        // Write guards (inherited pipeline, at least one case each)
        // --------------------------------------------------------------

        [Fact]
        public void Guard_SystemProjectBlocked()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);

            ToolResult result = Provision(projectName: "System");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.Equal("system_project", ErrorDetailsOf(result)["reason"]);
            AssertHashesUnchanged(before);
        }

        [Fact]
        public void Guard_StudioRunningBlocked()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            _host.StudioRunning = true;

            ToolResult result = Provision();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Equal("studio_running", ErrorDetailsOf(result)["reason"]);
            AssertHashesUnchanged(before);
        }

        [Fact]
        public void Guard_RuntimeRunningBlocked()
        {
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            _host.RuntimeRunning = true;

            ToolResult result = Provision();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Assert.Equal("runtime_running", ErrorDetailsOf(result)["reason"]);
            AssertHashesUnchanged(before);
        }

        [Fact]
        public void Guard_HeldWriteLockFailsFastThenSucceedsAfterRelease()
        {
            string lockPath = Path.Combine(_locksDirectory, ProjectName + ".lock");
            Dictionary<string, string> before = HashesOf(AffectedFiles);
            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=424242" + Environment.NewLine
                    + "timestamp=2026-12-11T10:00:00.0000000Z" + Environment.NewLine
                    + "project=" + ProjectName + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult result = Provision();

                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(result);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Equal(424242, details["owner_pid"]);
                AssertHashesUnchanged(before);
            }

            Dictionary<string, object> data = DataOf(Provision());
            Assert.Single(EntriesOf(data, "created"));
        }
    }
}
