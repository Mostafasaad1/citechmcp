using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>provision_standalone_topology</c> through the
    /// dispatch boundary against temp copies of the captured minimal-project
    /// fixture (Example Cluster1/LocalComputer/AlarmServer1/TrendServer1/
    /// ReportServer1 at localhost). The real install is never written to.
    /// </summary>
    public sealed class StandaloneTopologyProvisionTests : IDisposable
    {
        private const string ProjectName = "TestProj";

        private const string ComputerStandaloneComment = "Stand alone server for running SCADA server processes";

        private static readonly string[] TopologyFiles =
        {
            "cluster.DBF", "computer.DBF", "almsrv.DBF", "trnsrv.DBF", "repsrv.DBF", "scanner.DBF"
        };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public StandaloneTopologyProvisionTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpStandaloneTests-" + Guid.NewGuid().ToString("N"));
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
            _registry.Register(DescribeTableTool.CreateDefinition());
            _registry.Register(ListRecordsTool.CreateDefinition());
            _registry.Register(UpsertRecordTool.CreateDefinition());
            _registry.Register(DeleteRecordTool.CreateDefinition());
            _registry.Register(ProvisionStandaloneTopologyTool.CreateDefinition());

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

        private static List<string> TablesOf(List<Dictionary<string, object>> entries)
        {
            return entries.Select(e => (string)e["table"]).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private ToolResult Provision(Dictionary<string, object> extra = null, string projectName = ProjectName)
        {
            Dictionary<string, object> args = Args(
                "project_name", projectName,
                "cluster_name", "Cluster1",
                "computer_name", "LocalComputer");
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("provision_standalone_topology", args);
        }

        private List<Dictionary<string, object>> ListRows(string table)
        {
            Dictionary<string, object> data = DataOf(Call("list_records", Args("table", table, "project_name", ProjectName)));
            return ListOf(data, "records").Cast<Dictionary<string, object>>().ToList();
        }

        private Dictionary<string, object> FindRow(string table, string name)
        {
            return Assert.Single(ListRows(table), r => string.Equals(Convert.ToString(r["NAME"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private void DeleteViaEngine(string table, string name)
        {
            Dictionary<string, object> data = DataOf(Call("delete_record", Args(
                "table", table, "project_name", ProjectName,
                "key", new Dictionary<string, object> { { "NAME", name } })));
            Assert.Equal(1, data["deleted_count"]);
        }

        private void UpsertViaTool(string table, Dictionary<string, object> record)
        {
            DataOf(Call("upsert_record", Args("table", table, "project_name", ProjectName, "record", record)));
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
        // Starter-clone reuse
        // --------------------------------------------------------------

        [Fact]
        public void StarterClone_FixtureDefaults_FiveReusedIoServerCreated()
        {
            // Phase P: the fixture SCANNER row is "IOServer" (Example), so
            // the computer-named IO Server ensure creates one row; the
            // other five plans reuse the fixture rows untouched.
            Dictionary<string, string> before = HashesOf(TopologyFiles.Concat(new[] { "BOARDS.DBF", "ports.DBF", "units.DBF" }).ToArray());
            int backupsBefore = BackupFileCount();

            Dictionary<string, object> data = DataOf(Provision());

            Assert.Equal(ProjectName, data["project_name"]);
            Assert.Equal("Cluster1", data["cluster_name"]);
            Assert.Equal("LocalComputer", data["computer_name"]);
            Assert.Equal("localhost", data["dns_name"]);
            Assert.Equal(new[] { "io_server" }, TablesOf(EntriesOf(data, "created")));
            Assert.Equal(
                new[] { "alarm_server", "cluster", "computer", "report_server", "trend_server" },
                TablesOf(EntriesOf(data, "reused")));
            Assert.False(string.IsNullOrEmpty((string)data["operation_id"]));
            Assert.Single(ListOf(data, "backups"));
            Assert.Equal("reused", ((Dictionary<string, object>)data["cluster"])["action"]);
            Assert.Equal("reused", ((Dictionary<string, object>)data["computer"])["action"]);
            Assert.Equal("LocalComputer", data["io_server_name"]);
            Assert.Equal("created", ((Dictionary<string, object>)data["io_server"])["action"]);

            // Every pre-existing file except scanner.DBF is byte-identical;
            // scanner.DBF only gained the LocalComputer row.
            foreach (KeyValuePair<string, string> pair in before)
            {
                if (!string.Equals(pair.Key, "scanner.DBF", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Equal(pair.Value, HashOf(ProjectFile(pair.Key)));
                }
            }

            Assert.Equal(backupsBefore + 1, BackupFileCount());
            Assert.True(File.Exists(ProjectFile("computer.NDX"))); // computer table not written => no .ndx invalidation

            Dictionary<string, object> scannerRow = FindScannerRow("LocalComputer");
            Assert.Equal("Cluster1", scannerRow["CLUSTER"]);
            Assert.Equal("localhost", scannerRow["NETADDR"]);
            Assert.Equal("TRUE", scannerRow["ALLOW_RPC"]);
            // (localhost, default 2082) is free here (fixture IOServer
            // uses 2279), so the created row keeps the blank starter port.
            Assert.Equal(string.Empty, Convert.ToString(scannerRow["PORT"]).Trim());

            // Second identical call reuses all six plans and writes nothing.
            Dictionary<string, string> afterFirst = HashesOf(TopologyFiles);
            Dictionary<string, object> second = DataOf(Provision());
            Assert.Empty(EntriesOf(second, "created"));
            Assert.Equal(6, EntriesOf(second, "reused").Count);
            Assert.Equal("reused", ((Dictionary<string, object>)second["io_server"])["action"]);
            AssertHashesUnchanged(afterFirst);
        }

        private Dictionary<string, object> FindScannerRow(string name)
        {
            DbfTableFile table = DbfTableFile.ReadFromFile(ProjectFile("scanner.DBF"));
            foreach (DbfRecord record in table.Records)
            {
                if (!record.IsDeleted
                    && string.Equals(Convert.ToString(record.Values["NAME"]).Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    Dictionary<string, object> row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<string, object> pair in record.Values)
                    {
                        row[pair.Key] = pair.Value;
                    }

                    return row;
                }
            }

            return null;
        }

        [Fact]
        public void IoServerCreation_PortCollisionWithBlankPortRow_PicksExamplePort()
        {
            // Live Phase P E2092: a blank PORT compiles to default 2082;
            // when (localhost, 2082) is already taken (starter IOServer1
            // shape), creation must pick a distinct port (Example: 2279).
            BlankScannerPortViaEngine("IOServer");

            Dictionary<string, object> data = DataOf(Provision());

            Assert.Contains("io_server", TablesOf(EntriesOf(data, "created")));
            Dictionary<string, object> scannerRow = FindScannerRow("LocalComputer");
            Assert.Equal("2279", Convert.ToString(scannerRow["PORT"]).Trim());
        }

        private void BlankScannerPortViaEngine(string name)
        {
            string path = ProjectFile("scanner.DBF");
            DbfTableFile table = DbfTableFile.ReadFromFile(path);
            DbfFieldDefinition portField = table.FindField("PORT");
            Assert.NotNull(portField);
            for (int i = 0; i < table.Records.Count; i++)
            {
                DbfRecord record = table.Records[i];
                if (!record.IsDeleted
                    && string.Equals(Convert.ToString(record.Values["NAME"]).Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    byte[] raw = (byte[])record.RawBytes.Clone();
                    table.ApplyFieldValue(raw, portField, string.Empty);
                    table.Records[i] = new DbfRecord(i, false, raw, table.DecodeRecord(raw));
                }
            }

            File.WriteAllBytes(path, table.ToBytes());
        }

        // --------------------------------------------------------------
        // Missing rows recreated
        // --------------------------------------------------------------

        [Fact]
        public void MissingRows_ComputerAndAlarmDeleted_RecreatesExactlyThose()
        {
            DeleteViaEngine("computer", "LocalComputer");
            DeleteViaEngine("alarm_server", "AlarmServer1");

            Dictionary<string, string> untouchedBefore = HashesOf("cluster.DBF", "trnsrv.DBF", "repsrv.DBF");
            byte[] computerBefore = File.ReadAllBytes(ProjectFile("computer.DBF"));
            byte[] alarmBefore = File.ReadAllBytes(ProjectFile("almsrv.DBF"));

            Dictionary<string, object> data = DataOf(Provision());

            Assert.Equal(new[] { "alarm_server", "computer", "io_server" }, TablesOf(EntriesOf(data, "created")));
            Assert.Equal(new[] { "cluster", "report_server", "trend_server" }, TablesOf(EntriesOf(data, "reused")));

            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            List<string> backups = ListOf(data, "backups").Select(b => (string)b).ToList();
            Assert.Equal(3, backups.Count);
            Assert.All(backups, b =>
            {
                Assert.True(File.Exists(b));
                Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(b));
            });
            Assert.Equal(computerBefore, File.ReadAllBytes(backups.Single(b => Path.GetFileName(b).StartsWith("computer.DBF", StringComparison.OrdinalIgnoreCase))));
            Assert.Equal(alarmBefore, File.ReadAllBytes(backups.Single(b => Path.GetFileName(b).StartsWith("almsrv.DBF", StringComparison.OrdinalIgnoreCase))));

            Dictionary<string, object> computer = FindRow("computer", "LocalComputer");
            Assert.Equal("localhost", computer["DNSNAME"]);
            Assert.Equal(ComputerStandaloneComment, computer["COMMENT"]);

            Dictionary<string, object> alarm = FindRow("alarm_server", "AlarmServer1");
            Assert.Equal("Primary", alarm["MODE"]);
            Assert.Equal("Cluster1", alarm["CLUSTER"]);
            Assert.Equal("localhost", alarm["NETADDR"]);
            Assert.Equal("TRUE", alarm["ALLOW_RPC"]);
            Assert.Equal("Primary Alarm Server", alarm["COMMENT"]);
            Assert.Equal(string.Empty, alarm["PORT"]);

            AssertHashesUnchanged(untouchedBefore);
            Assert.False(File.Exists(ProjectFile("computer.NDX"))); // written table .ndx invalidated
        }

        // --------------------------------------------------------------
        // Fresh creation
        // --------------------------------------------------------------

        [Fact]
        public void Fresh_AllRowsStripped_CreatesAllSixWithAssertedFieldsAndIsIdempotent()
        {
            DeleteViaEngine("cluster", "Cluster1");
            DeleteViaEngine("computer", "LocalComputer");
            DeleteViaEngine("alarm_server", "AlarmServer1");
            DeleteViaEngine("trend_server", "TrendServer1");
            DeleteViaEngine("report_server", "ReportServer1");

            Dictionary<string, object> args = Args(
                "cluster_name", "MyCluster",
                "computer_name", "MyComputer",
                "dns_name", "myhost.example");
            Dictionary<string, object> data = DataOf(Provision(args));

            Assert.Equal(
                new[] { "alarm_server", "cluster", "computer", "io_server", "report_server", "trend_server" },
                TablesOf(EntriesOf(data, "created")));
            Assert.Empty(EntriesOf(data, "reused"));
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            List<string> backups = ListOf(data, "backups").Select(b => (string)b).ToList();
            Assert.Equal(6, backups.Count);
            Assert.All(backups, b => Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(b)));

            Dictionary<string, object> cluster = FindRow("cluster", "MyCluster");
            Assert.Equal(string.Empty, cluster["COMMENT"]);

            Dictionary<string, object> computer = FindRow("computer", "MyComputer");
            Assert.Equal("myhost.example", computer["DNSNAME"]);
            Assert.Equal(ComputerStandaloneComment, computer["COMMENT"]);

            Dictionary<string, object> alarm = FindRow("alarm_server", "AlarmServer1");
            Assert.Equal("Primary", alarm["MODE"]);
            Assert.Equal("MyCluster", alarm["CLUSTER"]);
            Assert.Equal("myhost.example", alarm["NETADDR"]);
            Assert.Equal("TRUE", alarm["ALLOW_RPC"]);
            Assert.Equal("Primary Alarm Server", alarm["COMMENT"]);
            Assert.Equal(string.Empty, alarm["PORT"]);
            Assert.Equal(string.Empty, alarm["PUBPORT"]);
            Assert.Equal(string.Empty, alarm["DBPORT"]);
            Assert.Equal(string.Empty, alarm["ARCHIVE"]);
            Assert.Equal(string.Empty, alarm["ALGORITHM"]);

            Dictionary<string, object> trend = FindRow("trend_server", "TrendServer1");
            Assert.Equal("Primary", trend["MODE"]);
            Assert.Equal("MyCluster", trend["CLUSTER"]);
            Assert.Equal("myhost.example", trend["NETADDR"]);
            Assert.Equal("TRUE", trend["ALLOW_RPC"]);
            Assert.Equal("Primary Trend Server", trend["COMMENT"]);
            Assert.Equal(string.Empty, trend["PFPORT"]);

            Dictionary<string, object> report = FindRow("report_server", "ReportServer1");
            Assert.Equal("Primary", report["MODE"]);
            Assert.Equal("MyCluster", report["CLUSTER"]);
            Assert.Equal("myhost.example", report["NETADDR"]);
            Assert.Equal("TRUE", report["ALLOW_RPC"]);
            Assert.Equal("Primary Report Server", report["COMMENT"]);
            Assert.Equal(string.Empty, report["PFPORT"]);

            Dictionary<string, object> scanner = FindScannerRow("MyComputer");
            Assert.NotNull(scanner);
            Assert.Equal("MyCluster", Convert.ToString(scanner["CLUSTER"]).Trim());
            Assert.Equal("myhost.example", Convert.ToString(scanner["NETADDR"]).Trim());
            Assert.Equal("TRUE", Convert.ToString(scanner["ALLOW_RPC"]).Trim());
            Assert.Equal("Primary IO Server", Convert.ToString(scanner["COMMENT"]).Trim());

            // No Board/Port/IO Device provisioning in this ticket.
            Assert.Empty(ListRows("board"));
            Assert.Empty(ListRows("port"));
            Assert.Equal(24, ListRows("io_device").Count);

            // Second identical call reuses everything and writes nothing.
            Dictionary<string, string> before = HashesOf(TopologyFiles);
            Dictionary<string, object> second = DataOf(Provision(args));
            Assert.Empty(EntriesOf(second, "created"));
            Assert.Equal(6, EntriesOf(second, "reused").Count);
            Assert.Null(second["operation_id"]);
            AssertHashesUnchanged(before);
        }

        // --------------------------------------------------------------
        // Conflicts: whole batch fails, bytes identical
        // --------------------------------------------------------------

        [Fact]
        public void Conflict_RoleModeDiffers_FailsWholeBatchAndLeavesBytesIdentical()
        {
            UpsertViaTool("alarm_server", new Dictionary<string, object>
            {
                { "NAME", "AlarmServer1" }, { "MODE", "Standby" }
            });
            // Also remove a row so a partial write would be visible if the
            // batch were not all-or-nothing.
            DeleteViaEngine("trend_server", "TrendServer1");

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            int backupsBefore = BackupFileCount();

            ToolResult result = Provision();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            List<Dictionary<string, object>> conflicts = ListOf(details, "conflicts").Cast<Dictionary<string, object>>().ToList();
            Dictionary<string, object> conflict = Assert.Single(conflicts);
            Assert.Equal("alarm_server", conflict["table"]);
            Dictionary<string, object> modeField = Assert.Single(
                ListOf(conflict, "fields").Cast<Dictionary<string, object>>());
            Assert.Equal("MODE", modeField["field"]);
            Assert.Equal("Primary", modeField["expected"]);
            Assert.Equal("Standby", modeField["actual"]);

            AssertHashesUnchanged(before);
            Assert.Equal(backupsBefore, BackupFileCount());
            Assert.Empty(ListRows("trend_server")); // missing row was NOT created
        }

        [Fact]
        public void Conflict_RoleClusterAssignedElsewhere_FailsWholeBatch()
        {
            UpsertViaTool("cluster", new Dictionary<string, object> { { "NAME", "OtherCluster" } });
            UpsertViaTool("alarm_server", new Dictionary<string, object>
            {
                { "NAME", "AlarmServer1" }, { "CLUSTER", "OtherCluster" }
            });

            Dictionary<string, string> before = HashesOf(TopologyFiles);

            ToolResult result = Provision();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> conflict = Assert.Single(
                ListOf(ErrorDetailsOf(result), "conflicts").Cast<Dictionary<string, object>>());
            Assert.Equal("alarm_server", conflict["table"]);
            Dictionary<string, object> clusterField = Assert.Single(
                ListOf(conflict, "fields").Cast<Dictionary<string, object>>());
            Assert.Equal("CLUSTER", clusterField["field"]);
            Assert.Equal("Cluster1", clusterField["expected"]);
            Assert.Equal("OtherCluster", clusterField["actual"]);

            AssertHashesUnchanged(before);
        }

        [Fact]
        public void ExistingRoleAllowRpcFalse_ReusesWithoutConflict()
        {
            // Tab-starter role rows ship ALLOW_RPC=FALSE; that must reuse,
            // not conflict (ALLOW_RPC is a creation-only default).
            UpsertViaTool("alarm_server", new Dictionary<string, object>
            {
                { "NAME", "AlarmServer1" }, { "ALLOW_RPC", "FALSE" }
            });

            ToolResult result = Provision();

            Assert.True(result.Ok);
            Dictionary<string, object> alarm = Assert.Single(ListRows("alarm_server"));
            Assert.Equal("FALSE", alarm["ALLOW_RPC"]);
        }

        // --------------------------------------------------------------
        // Argument validation / overflow
        // --------------------------------------------------------------

        [Fact]
        public void MissingRequiredNames_FailValidation()
        {
            ToolResult noCluster = Call("provision_standalone_topology", Args(
                "project_name", ProjectName, "computer_name", "LocalComputer"));
            Assert.False(noCluster.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, noCluster.Error.Code);

            ToolResult noComputer = Call("provision_standalone_topology", Args(
                "project_name", ProjectName, "cluster_name", "Cluster1"));
            Assert.False(noComputer.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, noComputer.Error.Code);

            ToolResult emptyDns = Provision(Args("dns_name", "   "));
            Assert.False(emptyDns.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, emptyDns.Error.Code);
        }

        [Fact]
        public void OversizedDnsName_FailsFieldOverflowAndWritesNothing()
        {
            Dictionary<string, string> before = HashesOf(TopologyFiles);

            // 71 chars exceeds role NETADDR(70) but fits computer DNSNAME(254).
            ToolResult result = Provision(Args("dns_name", new string('h', 71)));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.FieldOverflow, result.Error.Code);
            Assert.Equal("field_overflow", result.Error.WireCode);
            List<Dictionary<string, object>> issues = ListOf(ErrorDetailsOf(result), "issues")
                .Cast<Dictionary<string, object>>().ToList();
            Assert.Contains(issues, i =>
                string.Equals(Convert.ToString(i["field"]), "NETADDR", StringComparison.Ordinal) &&
                (int)i["width"] == 70);
            AssertHashesUnchanged(before);
        }

        // --------------------------------------------------------------
        // Write guards
        // --------------------------------------------------------------

        [Fact]
        public void Guard_SystemProjectBlocked()
        {
            Dictionary<string, string> before = HashesOf(TopologyFiles);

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
            Dictionary<string, string> before = HashesOf(TopologyFiles);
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
            Dictionary<string, string> before = HashesOf(TopologyFiles);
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
            Dictionary<string, string> before = HashesOf(TopologyFiles);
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
                Assert.Equal("2026-12-11T10:00:00.0000000Z", details["owner_timestamp"]);
                AssertHashesUnchanged(before);
            }

            Dictionary<string, object> data = DataOf(Provision());
            Assert.Equal(5, EntriesOf(data, "reused").Count);
        }
    }
}
