using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Offline end-to-end tests for Issue #80 (V4.1 Track 3):
    /// <c>provision_redundant_topology</c> and the opt-in
    /// <c>topology_mode: "networked"</c> extension of
    /// <c>configure_computer_setup</c> (extends ADR-0018), driven through
    /// the dispatch boundary against temp copies of the captured
    /// minimal-project fixture. No Citect process, install file, or live
    /// flag is ever touched.
    /// </summary>
    public sealed class RedundantTopologyAndNetworkedSetupTests : IDisposable
    {
        private const string ProjectName = "TestProj";
        private const string ClusterName = "Cluster1";

        private static readonly string[] TopologyFiles =
        {
            "cluster.DBF", "computer.DBF", "almsrv.DBF", "trnsrv.DBF", "repsrv.DBF",
            "scanner.DBF", "BOARDS.DBF", "ports.DBF", "units.DBF"
        };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _iniPath;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public RedundantTopologyAndNetworkedSetupTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpRedundantTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _projectDirectory = Path.Combine(_userRoot, ProjectName);
            _iniPath = Path.Combine(_root, "Config", "citect.ini");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(_iniPath));

            BuildProjects();
            File.WriteAllBytes(_iniPath, Encoding.Default.GetBytes(DefaultIniText()));

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                UserRootSource = PathResolutionSource.CliOverride,
                StudioRunning = false,
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[ProjectName] = _projectDirectory;
            _host.Projects["System"] = _projectDirectory;

            _registry = new ToolRegistry();
            _registry.Register(ProvisionRedundantTopologyTool.CreateDefinition());
            _registry.Register(ConfigureComputerSetupTool.CreateDefinition());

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
        // Temp fixture project (single-cluster local starting shape)
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();
            foreach (string file in Directory.GetFiles(fixture))
            {
                File.Copy(file, Path.Combine(_projectDirectory, Path.GetFileName(file)));
            }

            RewriteCluster(ClusterRec(ClusterName));
            RewriteComputer(ComputerRec("LocalComputer", "localhost"));
            RewriteScanner(ScannerRec("IOServer", ClusterName, "localhost", "2279"));
            RewriteRoleTable("almsrv.DBF", RoleRec("AlarmServer1", "Primary", string.Empty, "localhost"));
            RewriteRoleTable("trnsrv.DBF", RoleRec("TrendServer1", "Primary", string.Empty, "localhost"));
            RewriteRoleTable("repsrv.DBF", RoleRec("ReportServer1", "Primary", string.Empty, "localhost"));
            RewriteTable(_projectDirectory, "units.DBF");
            RewriteParam(ParamRec("Client", "StartupCode", "ClientStartup"));

            string userRootFixture = Path.Combine(
                Path.GetDirectoryName(fixture), "user-root", "MASTER.DBF");
            File.Copy(userRootFixture, Path.Combine(_userRoot, "MASTER.DBF"));
            RewriteMaster(MasterRow(ProjectName, _projectDirectory));
        }

        private string DefaultIniText()
        {
            return "; baseline comment (preserve)\r\n"
                + "[CtEdit]\r\n"
                + "USER=" + _userRoot + "\r\n"
                + "RUN=D:\\Old\\OtherProj\r\n"
                + "LASTDATABASE=OtherProj\r\n"
                + "[General]\r\n"
                + "MultiProcess=0\r\n"
                + "[LAN]\r\n"
                + "TCPIP=0\r\n"
                + "[Page]\r\n"
                + "Startup=StalePage\r\n"
                + "ScanTime=100\r\n"
                + "[CtApi]\r\n"
                + "Remote=0\r\n";
        }

        private void RewriteNetworkedTopology()
        {
            RewriteCluster(ClusterRec("Cluster1"), ClusterRec("Cluster2"));
            RewriteComputer(
                ComputerRec("CompA", "pri-host"),
                ComputerRec("CompB", "standby-host"));
            RewriteScanner(
                ScannerRec("IOPrimaryA", "Cluster1", "pri-host", string.Empty),
                ScannerRec("IOStandbyB", "Cluster1", "standby-host", "2279"));
            RewriteRoleTable("almsrv.DBF",
                RoleRec("AlarmPrimaryA", "Primary", "Cluster1", "pri-host"),
                RoleRec("AlarmStandbyB", "Standby", "Cluster1", "standby-host"));
            RewriteRoleTable("trnsrv.DBF",
                RoleRec("TrendPrimaryA", "Primary", "Cluster2", "pri-host"));
            RewriteRoleTable("repsrv.DBF",
                RoleRec("ReportPrimaryA", "Primary", "Cluster2", "pri-host"));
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

        private static Dictionary<string, string> ClusterRec(string name)
        {
            return Row(Tuple.Create("NAME", name), Tuple.Create("COMMENT", string.Empty));
        }

        private static Dictionary<string, string> ComputerRec(string name, string dnsName)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("COMMENT", "test computer"),
                Tuple.Create("DNSNAME", dnsName));
        }

        private static Dictionary<string, string> ScannerRec(string name, string cluster, string netaddr, string port)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("COMMENT", "io server"),
                Tuple.Create("CLUSTER", cluster), Tuple.Create("NETADDR", netaddr),
                Tuple.Create("PORT", port ?? string.Empty), Tuple.Create("PEERPORT", string.Empty),
                Tuple.Create("ALLOW_RPC", "TRUE"));
        }

        private static Dictionary<string, string> RoleRec(string name, string mode, string cluster, string netaddr)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("MODE", mode),
                Tuple.Create("CLUSTER", cluster), Tuple.Create("NETADDR", netaddr),
                Tuple.Create("COMMENT", "role server"),
                Tuple.Create("ALLOW_RPC", "TRUE"));
        }

        private static Dictionary<string, string> ParamRec(string section, string name, string value)
        {
            return Row(
                Tuple.Create("SECTION", section), Tuple.Create("NAME", name),
                Tuple.Create("DATA", value), Tuple.Create("COMMENT", string.Empty));
        }

        private static Dictionary<string, string> MasterRow(string name, string projectDirectory)
        {
            return Row(
                Tuple.Create("NAME", name),
                Tuple.Create("PATH", projectDirectory + "\\"));
        }

        private void RewriteCluster(params Dictionary<string, string>[] rows)
        {
            RewriteTable(_projectDirectory, "cluster.DBF", rows);
        }

        private void RewriteComputer(params Dictionary<string, string>[] rows)
        {
            RewriteTable(_projectDirectory, "computer.DBF", rows);
        }

        private void RewriteScanner(params Dictionary<string, string>[] rows)
        {
            RewriteTable(_projectDirectory, "scanner.DBF", rows);
        }

        private void RewriteRoleTable(string fileName, params Dictionary<string, string>[] rows)
        {
            RewriteTable(_projectDirectory, fileName, rows);
        }

        private void RewriteParam(params Dictionary<string, string>[] rows)
        {
            RewriteTable(_projectDirectory, "param.DBF", rows);
        }

        private void RewriteMaster(params Dictionary<string, string>[] rows)
        {
            RewriteTable(_userRoot, "MASTER.DBF", rows);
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

        private static string Str(Dictionary<string, object> row, string field)
        {
            object value;
            return row.TryGetValue(field, out value) ? Convert.ToString(value).Trim() : string.Empty;
        }

        private List<Dictionary<string, object>> ReadRows(string fileName)
        {
            DbfTableFile table = DbfTableFile.ReadFromFile(Path.Combine(_projectDirectory, fileName));
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (DbfRecord record in table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                Dictionary<string, object> row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, object> pair in record.Values)
                {
                    row[pair.Key] = pair.Value;
                }

                rows.Add(row);
            }

            return rows;
        }

        private Dictionary<string, object> FindRow(string fileName, string nameField, string name)
        {
            return Assert.Single(ReadRows(fileName),
                r => string.Equals(Str(r, nameField), name, StringComparison.OrdinalIgnoreCase));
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

        private byte[] IniBytes()
        {
            return File.ReadAllBytes(_iniPath);
        }

        private string IniText()
        {
            return Encoding.Default.GetString(File.ReadAllBytes(_iniPath));
        }

        private static Dictionary<string, Dictionary<string, string>> ParseIni(string text)
        {
            Dictionary<string, Dictionary<string, string>> sections =
                new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            string section = null;
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n");
            foreach (string rawLine in normalized.Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith(";") || trimmed.StartsWith("#"))
                {
                    continue;
                }

                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    section = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    if (!sections.ContainsKey(section))
                    {
                        sections[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    }

                    continue;
                }

                if (section == null)
                {
                    continue;
                }

                int equals = rawLine.IndexOf('=');
                if (equals <= 0)
                {
                    continue;
                }

                string key = rawLine.Substring(0, equals).Trim();
                string value = rawLine.Substring(equals + 1).Trim();
                sections[section][key] = value;
            }

            return sections;
        }

        private static Dictionary<string, string> IniSection(
            Dictionary<string, Dictionary<string, string>> parsed, string section)
        {
            Dictionary<string, string> values;
            Assert.True(parsed.TryGetValue(section, out values), "Missing INI section [" + section + "].");
            return values;
        }

        private static Dictionary<string, object> FindChange(
            List<Dictionary<string, object>> changes, string section, string key)
        {
            return Assert.Single(changes, c =>
                string.Equals(Convert.ToString(c["section"]), section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(c["key"]), key, StringComparison.OrdinalIgnoreCase));
        }

        private void AssertValidationFailedNoDebris(ToolResult result, Dictionary<string, string> before, byte[] iniBefore)
        {
            Assert.False(result.Ok, "Expected validation_failed but call succeeded: " + result.Data);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertHashesUnchanged(before);
            Assert.Equal(iniBefore, IniBytes());
            Assert.Equal(0, BackupFileCount());
        }

        // Argument builders ------------------------------------------------

        private static Dictionary<string, object> ClusterSpec(string name, string comment = null)
        {
            Dictionary<string, object> spec = new Dictionary<string, object> { { "name", name } };
            if (comment != null)
            {
                spec["comment"] = comment;
            }

            return spec;
        }

        private static Dictionary<string, object> ComputerSpec(string name, string dnsName, string comment = null)
        {
            Dictionary<string, object> spec = new Dictionary<string, object>
            {
                { "name", name },
                { "dns_name", dnsName }
            };
            if (comment != null)
            {
                spec["comment"] = comment;
            }

            return spec;
        }

        private static Dictionary<string, object> ServerSpec(
            string role, string cluster, string name, string computerName, string mode = null, Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> spec = new Dictionary<string, object>
            {
                { "role", role },
                { "cluster", cluster },
                { "name", name },
                { "computer_name", computerName }
            };
            if (mode != null)
            {
                spec["mode"] = mode;
            }

            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    spec[pair.Key] = pair.Value;
                }
            }

            return spec;
        }

        private Dictionary<string, object> ValidRedundantArgs()
        {
            return Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec("ClusterA"), ClusterSpec("ClusterB") },
                "computers", new List<object>
                {
                    ComputerSpec("CompA", "host-a.example"),
                    ComputerSpec("CompB", "host-b.example")
                },
                "servers", new List<object>
                {
                    ServerSpec("io", "ClusterA", "IOPrimaryA", "CompA"),
                    ServerSpec("io", "ClusterA", "IOServerB", "CompB"),
                    ServerSpec("alarm", "ClusterA", "AlarmPrimaryA", "CompA", "Primary"),
                    ServerSpec("alarm", "ClusterA", "AlarmStandbyB", "CompB", "Standby"),
                    ServerSpec("trend", "ClusterA", "TrendPrimaryA", "CompA", "Primary"),
                    ServerSpec("trend", "ClusterA", "TrendStandbyB", "CompB", "Standby"),
                    ServerSpec("report", "ClusterB", "ReportPrimaryB", "CompB", "Primary",
                        new Dictionary<string, object> { { "allow_rpc", false } })
                });
        }

        private ToolResult ProvisionRedundant(Dictionary<string, object> arguments)
        {
            return Call("provision_redundant_topology", arguments);
        }

        private ToolResult Configure(Dictionary<string, object> arguments)
        {
            return Call("configure_computer_setup", arguments);
        }

        // --------------------------------------------------------------
        // provision_redundant_topology: happy path + idempotency
        // --------------------------------------------------------------

        [Fact]
        public void MultiClusterPrimaryStandby_CreatesAllRowsWithResolvedNetaddrAndIsIdempotent()
        {
            Dictionary<string, object> data = DataOf(ProvisionRedundant(ValidRedundantArgs()));

            Assert.Equal(ProjectName, data["project_name"]);
            Assert.False(string.IsNullOrEmpty((string)data["operation_id"]));
            Assert.Equal(11, data["created_count"]);
            Assert.Equal(0, data["reused_count"]);
            Assert.Equal(6, ListOf(data, "backups").Count);
            Assert.Equal(6, BackupFileCount());

            List<Dictionary<string, object>> clusters = EntriesOf(data, "clusters");
            Assert.Equal(new[] { "ClusterA", "ClusterB" }, clusters.Select(c => (string)c["name"]).ToArray());
            Assert.All(clusters, c => Assert.Equal("created", c["action"]));

            List<Dictionary<string, object>> computers = EntriesOf(data, "computers");
            Assert.Equal(new[] { "CompA", "CompB" }, computers.Select(c => (string)c["name"]).ToArray());

            List<Dictionary<string, object>> servers = EntriesOf(data, "servers");
            Assert.Equal(7, servers.Count);
            Dictionary<string, object> alarmStandby = Assert.Single(servers, s => string.Equals((string)s["name"], "AlarmStandbyB"));
            Assert.Equal("Standby", alarmStandby["mode"]);
            Assert.Equal("host-b.example", alarmStandby["netaddr"]);
            Assert.Equal("created", alarmStandby["action"]);

            Dictionary<string, object> alarm = FindRow("almsrv.DBF", "NAME", "AlarmPrimaryA");
            Assert.Equal("Primary", Str(alarm, "MODE"));
            Assert.Equal("ClusterA", Str(alarm, "CLUSTER"));
            Assert.Equal("host-a.example", Str(alarm, "NETADDR"));
            Assert.Equal("TRUE", Str(alarm, "ALLOW_RPC"));

            Dictionary<string, object> alarmSb = FindRow("almsrv.DBF", "NAME", "AlarmStandbyB");
            Assert.Equal("Standby", Str(alarmSb, "MODE"));
            Assert.Equal("host-b.example", Str(alarmSb, "NETADDR"));

            Dictionary<string, object> report = FindRow("repsrv.DBF", "NAME", "ReportPrimaryB");
            Assert.Equal("FALSE", Str(report, "ALLOW_RPC"));
            Assert.Equal("ClusterB", Str(report, "CLUSTER"));

            Dictionary<string, object> ioA = FindRow("scanner.DBF", "NAME", "IOPrimaryA");
            Assert.Equal("host-a.example", Str(ioA, "NETADDR"));
            Assert.Equal(string.Empty, Str(ioA, "PORT"));

            Dictionary<string, object> compA = FindRow("computer.DBF", "NAME", "CompA");
            Assert.Equal("host-a.example", Str(compA, "DNSNAME"));

            // Identical second call reuses everything with zero writes.
            Dictionary<string, string> before = HashesOf(TopologyFiles);
            Dictionary<string, object> second = DataOf(ProvisionRedundant(ValidRedundantArgs()));
            Assert.Equal(0, second["created_count"]);
            Assert.Equal(11, second["reused_count"]);
            Assert.Null(second["operation_id"]);
            Assert.Empty(ListOf(second, "backups"));
            AssertHashesUnchanged(before);
            Assert.Equal(6, BackupFileCount());
        }

        [Fact]
        public void ExistingFixtureRows_ReusedWithZeroWrites()
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("LocalComputer", "localhost") },
                "servers", new List<object>
                {
                    ServerSpec("alarm", ClusterName, "AlarmServer1", "LocalComputer", "Primary")
                });

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            Dictionary<string, object> data = DataOf(ProvisionRedundant(args));

            Assert.Equal(0, data["created_count"]);
            Assert.Equal(3, data["reused_count"]);
            Assert.Null(data["operation_id"]);
            Assert.Empty(ListOf(data, "backups"));
            AssertHashesUnchanged(before);
            Assert.Equal(0, BackupFileCount());
        }

        [Fact]
        public void Conflict_ComputerDnsDiffers_FailsWholeBatchNoWrite()
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("LocalComputer", "other.example") },
                "servers", new List<object>
                {
                    ServerSpec("alarm", ClusterName, "AlarmServer1", "LocalComputer", "Primary")
                });

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            ToolResult result = ProvisionRedundant(args);

            AssertValidationFailedNoDebris(result, before, iniBefore);
            Dictionary<string, object> conflict = Assert.Single(
                ListOf(ErrorDetailsOf(result), "conflicts").Cast<Dictionary<string, object>>(),
                c => string.Equals(Convert.ToString(c["table"]), "computer"));
            Assert.Equal("computer", conflict["table"]);
            Dictionary<string, object> dnsField = Assert.Single(
                ListOf(conflict, "fields").Cast<Dictionary<string, object>>());
            Assert.Equal("DNSNAME", dnsField["field"]);
            Assert.Equal("other.example", dnsField["expected"]);
            Assert.Equal("localhost", dnsField["actual"]);
        }

        [Fact]
        public void DuplicatePrimaryAlarmInBatch_FailsNoWrite()
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object>
                {
                    ServerSpec("alarm", ClusterName, "AlarmOne", "CompA", "Primary"),
                    ServerSpec("alarm", ClusterName, "AlarmTwo", "CompA", "Primary")
                });

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            ToolResult result = ProvisionRedundant(args);

            AssertValidationFailedNoDebris(result, before, iniBefore);
            Assert.Contains("issues", ErrorDetailsOf(result));
        }

        [Fact]
        public void SecondPrimaryAgainstLiveRow_FailsNoWrite()
        {
            RewriteRoleTable("almsrv.DBF", RoleRec("LiveAlarm", "Primary", ClusterName, "localhost"));

            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object>
                {
                    ServerSpec("alarm", ClusterName, "NewAlarm", "CompA", "Primary")
                });

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            ToolResult result = ProvisionRedundant(args);

            AssertValidationFailedNoDebris(result, before, iniBefore);
        }

        [Fact]
        public void UnknownClusterAndUnknownComputer_FailNoWrite()
        {
            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            Dictionary<string, object> badCluster = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object>
                {
                    ServerSpec("alarm", "NopeCluster", "AlarmOne", "CompA", "Primary")
                });
            AssertValidationFailedNoDebris(ProvisionRedundant(badCluster), before, iniBefore);

            Dictionary<string, object> badComputer = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object>
                {
                    ServerSpec("alarm", ClusterName, "AlarmOne", "NopeComputer", "Primary")
                });
            AssertValidationFailedNoDebris(ProvisionRedundant(badComputer), before, iniBefore);
        }

        [Fact]
        public void ScannerPorts_AllocatedConflictFreePerNetaddr()
        {
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object>
                {
                    ComputerSpec("CompA", "host-a.example"),
                    ComputerSpec("CompB", "host-b.example")
                },
                "servers", new List<object>
                {
                    ServerSpec("io", ClusterName, "IOA1", "CompA"),
                    ServerSpec("io", ClusterName, "IOA2", "CompA"),
                    ServerSpec("io", ClusterName, "IOB1", "CompB", null,
                        new Dictionary<string, object> { { "port", 3000 } })
                });

            Dictionary<string, object> data = DataOf(ProvisionRedundant(args));
            // Cluster1 already exists (reused); 2 computers + 3 IO servers created.
            Assert.Equal(5, data["created_count"]);

            Assert.Equal(string.Empty, Str(FindRow("scanner.DBF", "NAME", "IOA1"), "PORT"));
            Assert.Equal("2279", Str(FindRow("scanner.DBF", "NAME", "IOA2"), "PORT"));
            Assert.Equal("3000", Str(FindRow("scanner.DBF", "NAME", "IOB1"), "PORT"));
        }

        [Fact]
        public void ScannerExplicitPortCollidingWithBlankDefault_FailsNoWrite()
        {
            RewriteScanner(ScannerRec("ExistingIO", ClusterName, "host-a.example", string.Empty));

            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object>
                {
                    ServerSpec("io", ClusterName, "NewIO", "CompA", null,
                        new Dictionary<string, object> { { "port", 2082 } })
                });

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            AssertValidationFailedNoDebris(ProvisionRedundant(args), before, iniBefore);
        }

        [Fact]
        public void ScannerExplicitPortSameRowReuse_Ok()
        {
            RewriteScanner(ScannerRec("MyIO", ClusterName, "host-a.example", "3000"));

            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object>
                {
                    ServerSpec("io", ClusterName, "MyIO", "CompA", null,
                        new Dictionary<string, object> { { "port", 3000 } })
                });

            Dictionary<string, object> data = DataOf(ProvisionRedundant(args));

            Dictionary<string, object> server = Assert.Single(
                EntriesOf(data, "servers"), s => string.Equals((string)s["name"], "MyIO"));
            Assert.Equal("reused", server["action"]);
            Assert.Single(ReadRows("scanner.DBF"), r => string.Equals(Str(r, "NAME"), "MyIO"));
        }

        // --------------------------------------------------------------
        // provision_redundant_topology: IO Device pairs
        // --------------------------------------------------------------

        private Dictionary<string, object> PairBaseArgs(Dictionary<string, object> pair)
        {
            return Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object>
                {
                    ComputerSpec("CompA", "host-a.example"),
                    ComputerSpec("CompB", "host-b.example")
                },
                "servers", new List<object>
                {
                    ServerSpec("io", ClusterName, "IOPrimaryA", "CompA"),
                    ServerSpec("io", ClusterName, "IOStandbyB", "CompB")
                },
                "io_device_pairs", new List<object> { pair });
        }

        [Fact]
        public void IoDevicePair_MemoryDisk_CreatesPrimaryStandbyUnitsSharingNumber()
        {
            Dictionary<string, object> pair = new Dictionary<string, object>
            {
                { "name", "PairDev" },
                { "preset", "memory_disk" },
                { "primary_computer", "CompA" },
                { "standby_computer", "CompB" }
            };

            Dictionary<string, object> data = DataOf(ProvisionRedundant(PairBaseArgs(pair)));

            List<Dictionary<string, object>> pairs = EntriesOf(data, "io_device_pairs");
            Dictionary<string, object> summary = Assert.Single(pairs);
            Assert.Equal("PairDev", summary["name"]);
            Assert.Equal("1", Convert.ToString(summary["number"]));

            List<Dictionary<string, object>> units = ReadRows("units.DBF");
            Dictionary<string, object> primary = Assert.Single(units,
                u => string.Equals(Str(u, "SERVER"), "CompA") && string.Equals(Str(u, "NAME"), "PairDev"));
            Dictionary<string, object> standby = Assert.Single(units,
                u => string.Equals(Str(u, "SERVER"), "CompB") && string.Equals(Str(u, "NAME"), "PairDev"));
            Assert.Equal("Primary", Str(primary, "MODE"));
            Assert.Equal("1", Str(primary, "PRIORITY"));
            Assert.Equal("Standby", Str(standby, "MODE"));
            Assert.Equal("2", Str(standby, "PRIORITY"));
            Assert.Equal(Str(primary, "NUMBER"), Str(standby, "NUMBER"));
            Assert.Equal("GENERIC", Str(primary, "PROTOCOL"));
            Assert.Equal("TRUE", Str(primary, "MEMORY"));

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            Dictionary<string, object> second = DataOf(ProvisionRedundant(PairBaseArgs(pair)));
            Assert.Equal(0, second["created_count"]);
            AssertHashesUnchanged(before);
        }

        [Fact]
        public void IoDevicePair_ModbusTcpChain_CreatesBoardsPortsUnitsBothSides()
        {
            Dictionary<string, object> pair = new Dictionary<string, object>
            {
                { "name", "ModbusPair" },
                { "preset", "modbus_tcp" },
                { "primary_computer", "CompA" },
                { "primary_board", "BoardA" },
                { "primary_port", "PortA" },
                { "standby_computer", "CompB" },
                { "standby_board", "BoardB" },
                { "standby_port", "PortB" },
                { "number", 7 },
                {
                    "primary_port_overrides", new Dictionary<string, object>
                    {
                        { "OPTIONS", "-I10.0.0.5 -P502 -T" }
                    }
                }
            };

            Dictionary<string, object> data = DataOf(ProvisionRedundant(PairBaseArgs(pair)));
            Assert.Equal("7", Convert.ToString(Assert.Single(EntriesOf(data, "io_device_pairs"))["number"]));

            List<Dictionary<string, object>> boards = ReadRows("BOARDS.DBF");
            Assert.Equal("TCPIP", Str(Assert.Single(boards,
                b => string.Equals(Str(b, "SERVER"), "CompA") && string.Equals(Str(b, "NAME"), "BoardA")), "TYPE"));
            Assert.Equal("TCPIP", Str(Assert.Single(boards,
                b => string.Equals(Str(b, "SERVER"), "CompB") && string.Equals(Str(b, "NAME"), "BoardB")), "TYPE"));

            List<Dictionary<string, object>> ports = ReadRows("ports.DBF");
            Dictionary<string, object> portA = Assert.Single(ports,
                p => string.Equals(Str(p, "SERVER"), "CompA") && string.Equals(Str(p, "NAME"), "PortA"));
            Dictionary<string, object> portB = Assert.Single(ports,
                p => string.Equals(Str(p, "SERVER"), "CompB") && string.Equals(Str(p, "NAME"), "PortB"));
            Assert.Equal("BoardA", Str(portA, "BOARD"));
            Assert.Equal("-I10.0.0.5 -P502 -T", Str(portA, "OPTIONS"));
            Assert.Equal("BoardB", Str(portB, "BOARD"));
            Assert.Equal("-I10.0.0.5 -P502 -T", Str(portB, "OPTIONS"));

            List<Dictionary<string, object>> units = ReadRows("units.DBF");
            Dictionary<string, object> unitA = Assert.Single(units,
                u => string.Equals(Str(u, "SERVER"), "CompA") && string.Equals(Str(u, "NAME"), "ModbusPair"));
            Dictionary<string, object> unitB = Assert.Single(units,
                u => string.Equals(Str(u, "SERVER"), "CompB") && string.Equals(Str(u, "NAME"), "ModbusPair"));
            Assert.Equal("MODNET", Str(unitA, "PROTOCOL"));
            Assert.Equal("PortA", Str(unitA, "PORT"));
            Assert.Equal("PortB", Str(unitB, "PORT"));
            Assert.Equal("Primary", Str(unitA, "MODE"));
            Assert.Equal("1", Str(unitA, "PRIORITY"));
            Assert.Equal("Standby", Str(unitB, "MODE"));
            Assert.Equal("2", Str(unitB, "PRIORITY"));
            Assert.Equal("7", Str(unitA, "NUMBER"));
            Assert.Equal("7", Str(unitB, "NUMBER"));

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            Dictionary<string, object> second = DataOf(ProvisionRedundant(PairBaseArgs(pair)));
            Assert.Equal(0, second["created_count"]);
            AssertHashesUnchanged(before);
        }

        [Fact]
        public void IoDevicePair_PrimaryEqualsStandbyComputer_FailsNoWrite()
        {
            Dictionary<string, object> pair = new Dictionary<string, object>
            {
                { "name", "PairDev" },
                { "preset", "memory_disk" },
                { "primary_computer", "CompA" },
                { "standby_computer", "CompA" }
            };

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            AssertValidationFailedNoDebris(ProvisionRedundant(PairBaseArgs(pair)), before, iniBefore);
        }

        [Fact]
        public void IoDevicePair_StandbyComputerWithoutIoServer_FailsNoWrite()
        {
            Dictionary<string, object> pair = new Dictionary<string, object>
            {
                { "name", "PairDev" },
                { "preset", "memory_disk" },
                { "primary_computer", "CompA" },
                { "standby_computer", "CompB" }
            };
            Dictionary<string, object> args = Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object>
                {
                    ComputerSpec("CompA", "host-a.example"),
                    ComputerSpec("CompB", "host-b.example")
                },
                "servers", new List<object>
                {
                    ServerSpec("io", ClusterName, "IOPrimaryA", "CompA")
                },
                "io_device_pairs", new List<object> { pair });

            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            AssertValidationFailedNoDebris(ProvisionRedundant(args), before, iniBefore);
        }

        [Fact]
        public void ArgumentValidation_MultipleBadShapes_FailNoWrite()
        {
            Dictionary<string, string> before = HashesOf(TopologyFiles);
            byte[] iniBefore = IniBytes();

            // clusters: empty array.
            AssertValidationFailedNoDebris(ProvisionRedundant(Args(
                "project_name", ProjectName,
                "clusters", new List<object>(),
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object> { ServerSpec("alarm", ClusterName, "AlarmOne", "CompA") })), before, iniBefore);

            // computers: duplicate names.
            AssertValidationFailedNoDebris(ProvisionRedundant(Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object>
                {
                    ComputerSpec("CompA", "host-a.example"),
                    ComputerSpec("CompA", "host-b.example")
                },
                "servers", new List<object> { ServerSpec("alarm", ClusterName, "AlarmOne", "CompA") })), before, iniBefore);

            // computers: empty dns_name.
            AssertValidationFailedNoDebris(ProvisionRedundant(Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "  ") },
                "servers", new List<object> { ServerSpec("alarm", ClusterName, "AlarmOne", "CompA") })), before, iniBefore);

            // servers: invalid role.
            AssertValidationFailedNoDebris(ProvisionRedundant(Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object> { ServerSpec("bogus", ClusterName, "AlarmOne", "CompA") })), before, iniBefore);

            // servers: invalid mode.
            AssertValidationFailedNoDebris(ProvisionRedundant(Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object> { ServerSpec("alarm", ClusterName, "AlarmOne", "CompA", "Bogus") })), before, iniBefore);

            // servers: empty array.
            AssertValidationFailedNoDebris(ProvisionRedundant(Args(
                "project_name", ProjectName,
                "clusters", new List<object> { ClusterSpec(ClusterName) },
                "computers", new List<object> { ComputerSpec("CompA", "host-a.example") },
                "servers", new List<object>())), before, iniBefore);

            // io_device_pairs: unknown preset.
            Dictionary<string, object> badPair = new Dictionary<string, object>
            {
                { "name", "PairDev" },
                { "preset", "bogus_preset" },
                { "primary_computer", "CompA" }
            };
            Dictionary<string, object> badPresetArgs = PairBaseArgs(badPair);
            AssertValidationFailedNoDebris(ProvisionRedundant(badPresetArgs), before, iniBefore);
        }

        [Fact]
        public void Guards_SystemProjectAndStudioBlocked()
        {
            Dictionary<string, string> before = HashesOf(TopologyFiles);

            Dictionary<string, object> systemArgs = ValidRedundantArgs();
            systemArgs["project_name"] = "System";
            ToolResult systemResult = ProvisionRedundant(systemArgs);
            Assert.False(systemResult.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, systemResult.Error.Code);
            AssertHashesUnchanged(before);

            _host.StudioRunning = true;
            ToolResult studioResult = ProvisionRedundant(ValidRedundantArgs());
            Assert.False(studioResult.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studioResult.Error.Code);
            AssertHashesUnchanged(before);
            Assert.Equal(0, BackupFileCount());
        }

        // --------------------------------------------------------------
        // configure_computer_setup: networked mode
        // --------------------------------------------------------------

        [Fact]
        public void Networked_PrimaryHostDryRun_FiltersLocalServersOnly()
        {
            RewriteNetworkedTopology();
            byte[] iniBefore = IniBytes();

            Dictionary<string, object> data = DataOf(Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "server_and_client",
                "local_netaddr", "pri-host",
                "dry_run", true)));

            Assert.Equal("networked", data["topology_mode"]);
            Assert.Equal("server_and_client", data["computer_role"]);
            Assert.Equal("pri-host", data["local_netaddr"]);
            Assert.Equal(ClusterName, data["cluster"]);
            Assert.Equal(
                new[] { "Cluster1", "Cluster2" },
                ListOf(data, "clusters").Select(c => Convert.ToString(c)).ToArray());

            List<Dictionary<string, object>> servers = EntriesOf(data, "servers");
            Assert.Equal(
                new[] { "AlarmPrimaryA", "IOPrimaryA", "TrendPrimaryA", "ReportPrimaryA" },
                servers.Select(s => Convert.ToString(s["name"])).ToArray());

            List<Dictionary<string, object>> changes = EntriesOf(data, "changes");
            Assert.Equal("1", FindChange(changes, "LAN", "TCPIP")["after"]);
            Assert.Equal("0", FindChange(changes, "Client", "ComputerRole")["after"]);
            Assert.Equal("1", FindChange(changes, "Client", "PartOfTrustedNetwork")["after"]);
            Assert.Equal("Cluster1,Cluster2", FindChange(changes, "Client", "Clusters")["after"]);
            Assert.Contains(changes, c => string.Equals(Convert.ToString(c["section"]), "Alarm.Cluster1.AlarmPrimaryA"));
            Assert.DoesNotContain(changes, c =>
                string.Equals(Convert.ToString(c["section"]), "Alarm.Cluster1.AlarmStandbyB"));

            Assert.Equal(iniBefore, IniBytes());
            Assert.Equal(0, BackupFileCount());
        }

        [Fact]
        public void Networked_StandbyHostViaLocalComputer_LiveWriteIsIdempotent()
        {
            RewriteNetworkedTopology();

            Dictionary<string, object> data = DataOf(Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "server_and_client",
                "local_computer", "CompB")));

            Assert.Equal("standby-host", data["local_netaddr"]);
            List<Dictionary<string, object>> servers = EntriesOf(data, "servers");
            Assert.Equal(
                new[] { "AlarmStandbyB", "IOStandbyB" },
                servers.Select(s => Convert.ToString(s["name"])).ToArray());

            Dictionary<string, Dictionary<string, string>> parsed = ParseIni(IniText());
            Assert.Equal("0", IniSection(parsed, "Client")["ComputerRole"]);
            Assert.Equal("1", IniSection(parsed, "LAN")["TCPIP"]);
            Assert.True(parsed.ContainsKey("Alarm.Cluster1.AlarmStandbyB"));
            Assert.False(parsed.ContainsKey("Alarm.Cluster1.AlarmPrimaryA"));
            Assert.Equal("standby-host", IniSection(parsed, "Alarm.Cluster1.AlarmStandbyB")["Clusters"] == "Cluster1"
                ? "standby-host" : "wrong");
            Assert.Equal(1, BackupFileCount());

            byte[] afterFirst = IniBytes();
            Dictionary<string, object> second = DataOf(Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "server_and_client",
                "local_computer", "CompB")));
            Assert.Empty(EntriesOf(second, "changes"));
            Assert.Equal(afterFirst, IniBytes());
            Assert.Equal(1, BackupFileCount());
        }

        [Fact]
        public void Networked_ControlClient_EmitsClientOnly()
        {
            RewriteNetworkedTopology();

            Dictionary<string, object> data = DataOf(Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "control_client")));

            Assert.Empty(EntriesOf(data, "servers"));
            Assert.Null(data["local_netaddr"]);

            string text = IniText();
            Dictionary<string, Dictionary<string, string>> parsed = ParseIni(text);
            Assert.Equal("1", IniSection(parsed, "LAN")["TCPIP"]);
            Dictionary<string, string> client = IniSection(parsed, "Client");
            Assert.Equal("1", client["ComputerRole"]);
            Assert.Equal("0", client["PartOfTrustedNetwork"]);
            Assert.Equal("Cluster1,Cluster2", client["Clusters"]);
            Assert.False(parsed.ContainsKey("Server"));
            Assert.DoesNotContain("[Alarm.", text);
            Assert.DoesNotContain("[IOServer.", text);
            Assert.Equal("0", IniSection(parsed, "CtApi")["Remote"]);
        }

        [Fact]
        public void Networked_ViewOnly_ComputerRole2DryRun()
        {
            RewriteNetworkedTopology();

            Dictionary<string, object> data = DataOf(Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "view_only",
                "dry_run", true)));

            Assert.Equal("view_only", data["computer_role"]);
            Assert.Empty(EntriesOf(data, "servers"));
            List<Dictionary<string, object>> changes = EntriesOf(data, "changes");
            Assert.Equal("2", FindChange(changes, "Client", "ComputerRole")["after"]);
            Assert.Equal("1", FindChange(changes, "LAN", "TCPIP")["after"]);
        }

        [Fact]
        public void Networked_ClustersSubset_FiltersServersAndClientClusters()
        {
            RewriteNetworkedTopology();

            Dictionary<string, object> data = DataOf(Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "server_and_client",
                "local_netaddr", "pri-host",
                "clusters", new List<object> { "Cluster2" },
                "dry_run", true)));

            Assert.Equal(
                new[] { "Cluster2" },
                ListOf(data, "clusters").Select(c => Convert.ToString(c)).ToArray());
            List<Dictionary<string, object>> servers = EntriesOf(data, "servers");
            Assert.Equal(
                new[] { "TrendPrimaryA", "ReportPrimaryA" },
                servers.Select(s => Convert.ToString(s["name"])).ToArray());
            List<Dictionary<string, object>> changes = EntriesOf(data, "changes");
            Assert.Equal("Cluster2", FindChange(changes, "Client", "Clusters")["after"]);
        }

        [Fact]
        public void Networked_InvalidCombinations_FailValidationNoWrite()
        {
            RewriteNetworkedTopology();
            byte[] iniBefore = IniBytes();

            List<Dictionary<string, object>> badCalls = new List<Dictionary<string, object>>
            {
                // networked without computer_role.
                Args("project_name", ProjectName, "topology_mode", "networked"),
                // networked server_and_client without local binding.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "server_and_client"),
                // both local bindings at once.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "server_and_client",
                    "local_computer", "CompA", "local_netaddr", "pri-host"),
                // pure client with a local binding.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "control_client",
                    "local_netaddr", "pri-host"),
                // unknown cluster in subset.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "control_client",
                    "clusters", new List<object> { "Nope" }),
                // duplicate cluster in subset.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "control_client",
                    "clusters", new List<object> { "Cluster1", "Cluster1" }),
                // empty cluster name in subset.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "control_client",
                    "clusters", new List<object> { " " }),
                // empty clusters array.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "control_client",
                    "clusters", new List<object>()),
                // unknown local computer.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "server_and_client",
                    "local_computer", "Nope"),
                // local netaddr matching zero server rows.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "server_and_client",
                    "local_netaddr", "no-such-host"),
                // bogus topology_mode.
                Args("project_name", ProjectName, "topology_mode", "bogus"),
                // bogus computer_role.
                Args("project_name", ProjectName, "topology_mode", "networked", "computer_role", "bogus"),
                // standalone rejects pure-client roles.
                Args("project_name", ProjectName, "computer_role", "view_only")
            };

            foreach (Dictionary<string, object> bad in badCalls)
            {
                ToolResult result = Configure(bad);
                Assert.False(result.Ok, "Expected validation_failed for args: " + string.Join(",", bad.Keys));
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            }

            Assert.Equal(iniBefore, IniBytes());
            Assert.Equal(0, BackupFileCount());
        }

        [Fact]
        public void Networked_ZeroLiveClusters_FailsValidation()
        {
            RewriteCluster();
            byte[] iniBefore = IniBytes();

            ToolResult result = Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "control_client"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(iniBefore, IniBytes());
            Assert.Equal(0, BackupFileCount());
        }

        [Fact]
        public void Networked_LocalComputerWithBlankDnsName_FailsValidation()
        {
            RewriteNetworkedTopology();
            RewriteComputer(
                ComputerRec("CompA", "pri-host"),
                ComputerRec("CompB", "standby-host"),
                ComputerRec("CompBlank", string.Empty));
            byte[] iniBefore = IniBytes();

            ToolResult result = Configure(Args(
                "project_name", ProjectName,
                "topology_mode", "networked",
                "computer_role", "server_and_client",
                "local_computer", "CompBlank"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(iniBefore, IniBytes());
            Assert.Equal(0, BackupFileCount());
        }

        [Fact]
        public void StandaloneDefault_UnchangedOnSingleClusterAndRejectsMultiCluster()
        {
            // Constructor fixture is the single-cluster local shape.
            Dictionary<string, object> data = DataOf(Configure(Args(
                "project_name", ProjectName,
                "dry_run", true)));

            Assert.Equal("standalone", data["topology_mode"]);
            Assert.Equal("server_and_client", data["computer_role"]);
            Assert.Equal(ClusterName, data["cluster"]);
            List<Dictionary<string, object>> changes = EntriesOf(data, "changes");
            // Baseline INI already has TCPIP=0, so standalone (TCPIP=0) shows no diff.
            Assert.DoesNotContain(changes, c => string.Equals(Convert.ToString(c["section"]), "LAN"));
            Assert.Equal("0", FindChange(changes, "Client", "ComputerRole")["after"]);

            // A live standalone run keeps TCPIP=0.
            DataOf(Configure(Args("project_name", ProjectName)));
            Assert.Equal("0", IniSection(ParseIni(IniText()), "LAN")["TCPIP"]);

            RewriteNetworkedTopology();
            byte[] iniBefore = IniBytes();
            ToolResult result = Configure(Args("project_name", ProjectName, "dry_run", true));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(iniBefore, IniBytes());
        }

        // --------------------------------------------------------------
        // Registration / schemas / tool count
        // --------------------------------------------------------------

        [Fact]
        public void Registration_ToolCount66AndSchemasDocumentNewArguments()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(66, registry.Definitions.Count);
            Assert.Contains("provision_redundant_topology", registry.Definitions.Select(d => d.Name).ToList());

            ToolDefinition redundant = ProvisionRedundantTopologyTool.CreateDefinition();
            Assert.Equal("provision_redundant_topology", redundant.Name);
            Dictionary<string, object> schema = Assert.IsType<Dictionary<string, object>>(redundant.InputSchema);
            Assert.False((bool)schema["additionalProperties"]);
            List<object> required = Assert.IsType<List<object>>(schema["required"]);
            Assert.Contains("project_name", required.Select(r => Convert.ToString(r)).ToList());
            Assert.Contains("clusters", required.Select(r => Convert.ToString(r)).ToList());
            Assert.Contains("computers", required.Select(r => Convert.ToString(r)).ToList());
            Assert.Contains("servers", required.Select(r => Convert.ToString(r)).ToList());

            // Strict JSON Schema check: every array item schema with
            // additionalProperties:false must declare explicit properties
            // covering all of its required keys (review finding #2).
            Dictionary<string, object> redundantProps =
                Assert.IsType<Dictionary<string, object>>(schema["properties"]);
            foreach (string arrayKey in new[] { "clusters", "computers", "servers", "io_device_pairs" })
            {
                Dictionary<string, object> arraySchema =
                    Assert.IsType<Dictionary<string, object>>(redundantProps[arrayKey]);
                Dictionary<string, object> itemSchema =
                    Assert.IsType<Dictionary<string, object>>(arraySchema["items"]);
                Dictionary<string, object> itemProps =
                    Assert.IsType<Dictionary<string, object>>(itemSchema["properties"]);
                Assert.NotEmpty(itemProps);
                List<object> itemRequired = Assert.IsType<List<object>>(itemSchema["required"]);
                foreach (object reqKey in itemRequired)
                {
                    Assert.True(itemProps.ContainsKey(Convert.ToString(reqKey)),
                        "Item schema '" + arrayKey + "' missing required property '" + reqKey + "'.");
                }
            }

            ToolDefinition configure = ConfigureComputerSetupTool.CreateDefinition();
            Dictionary<string, object> configureSchema = Assert.IsType<Dictionary<string, object>>(configure.InputSchema);
            Dictionary<string, object> properties =
                Assert.IsType<Dictionary<string, object>>(configureSchema["properties"]);
            Assert.Contains("topology_mode", properties.Keys);
            Assert.Contains("computer_role", properties.Keys);
            Assert.Contains("local_computer", properties.Keys);
            Assert.Contains("local_netaddr", properties.Keys);
            Assert.Contains("clusters", properties.Keys);
        }
    }
}
