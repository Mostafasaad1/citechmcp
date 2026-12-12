using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Offline end-to-end tests for <c>configure_computer_setup</c>
    /// (ticket #40, ADR-0018 as amended by the Phase-0 Spike A addendum)
    /// through the dispatch boundary against temp copies of the captured
    /// minimal-project fixture headers with crafted live Topology and
    /// <c>param.DBF</c> rows, a temp <c>MASTER.DBF</c> registry, and a temp
    /// sibling <c>Config\citect.ini</c> resolved through the production
    /// <c>--user-root</c> (CLI-override) isolation seam. The real install,
    /// real <c>citect.ini</c>, and any real Citect process are never touched.
    /// </summary>
    public sealed class ComputerSetupToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const string ClusterName = "Cluster1";

        private readonly string _root;
        private readonly string _dataRoot;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _includeProjectDirectory;
        private readonly string _iniPath;
        private readonly string _registryIniPath;
        private readonly byte[] _registryIniBytes;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public ComputerSetupToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpComputerSetupTests-" + Guid.NewGuid().ToString("N"));
            _dataRoot = Path.Combine(_root, "data");
            _userRoot = Path.Combine(_dataRoot, "User");
            _projectDirectory = Path.Combine(_userRoot, MainProject);
            _includeProjectDirectory = Path.Combine(_userRoot, IncludeProject);
            _iniPath = Path.Combine(_dataRoot, "Config", "citect.ini");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_includeProjectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(_iniPath));

            BuildProjects();

            _registryIniPath = Path.Combine(_root, "registry", "Config", "citect.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(_registryIniPath));
            _registryIniBytes = Encoding.Default.GetBytes("[CtEdit]\r\nRUN=C:\\RegistryProj\r\n");
            File.WriteAllBytes(_registryIniPath, _registryIniBytes);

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
            _host.Projects[MainProject] = _projectDirectory;
            _host.Projects[IncludeProject] = _includeProjectDirectory;

            _registry = new ToolRegistry();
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
        // Temp fixture projects (captured headers, crafted live rows)
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();

            string[] topologyFiles =
            {
                "cluster.DBF", "computer.DBF", "almsrv.DBF", "trnsrv.DBF", "repsrv.DBF", "scanner.DBF", "param.DBF"
            };
            foreach (string file in topologyFiles)
            {
                File.Copy(Path.Combine(fixture, file), Path.Combine(_projectDirectory, file));
            }

            RewriteCluster(DefaultClusterRows());
            RewriteComputer(DefaultComputerRows());
            RewriteScanner(DefaultScannerRows());
            RewriteRoleTable("almsrv.DBF", DefaultAlarmRows());
            RewriteRoleTable("trnsrv.DBF", DefaultTrendRows());
            RewriteRoleTable("repsrv.DBF", DefaultReportRows());
            RewriteParam(DefaultParamRows());
            WriteIncludeDbf(_projectDirectory);

            File.Copy(Path.Combine(fixture, "param.DBF"), Path.Combine(_includeProjectDirectory, "param.DBF"));
            RewriteTable(_includeProjectDirectory, "param.DBF",
                ParamRec("Client", "StartupCode", "InheritedClientStartup"));
            WriteIncludeDbf(_includeProjectDirectory);

            string userRootFixture = Path.Combine(
                Path.GetDirectoryName(fixture), "user-root", "MASTER.DBF");
            File.Copy(userRootFixture, Path.Combine(_userRoot, "MASTER.DBF"));
            RewriteMaster(
                MasterRow(MainProject, _projectDirectory),
                MasterRow(IncludeProject, _includeProjectDirectory));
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
                Tuple.Create("PORT", string.Empty), Tuple.Create("COMMENT", "role server"),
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

        private static Dictionary<string, string>[] DefaultClusterRows()
        {
            return new[] { ClusterRec(ClusterName) };
        }

        private static Dictionary<string, string>[] DefaultComputerRows()
        {
            // Starter-like shape (Spike A): two local computer rows are
            // legitimate and must not reject the standalone topology.
            return new[]
            {
                ComputerRec("StandaloneServer", "localhost"),
                ComputerRec("MixerServer", "localhost")
            };
        }

        private static Dictionary<string, string>[] DefaultScannerRows()
        {
            // Starter-like shape (Spike A): two local IO server rows.
            return new[]
            {
                ScannerRec("IOServer1", ClusterName, "localhost", string.Empty),
                ScannerRec("MixerServer", ClusterName, "localhost", "2279")
            };
        }

        private static Dictionary<string, string>[] DefaultAlarmRows()
        {
            return new[] { RoleRec("AlarmServer1", "Primary", ClusterName, "localhost") };
        }

        private static Dictionary<string, string>[] DefaultTrendRows()
        {
            // Blank CLUSTER on a live row is the shipped Example shape and
            // binds to the single Cluster (ADR-0018 Spike A lock 1).
            return new[] { RoleRec("TrendServer1", "Primary", string.Empty, "localhost") };
        }

        private static Dictionary<string, string>[] DefaultReportRows()
        {
            return new[] { RoleRec("ReportServer1", "Primary", ClusterName, "localhost") };
        }

        private static Dictionary<string, string>[] DefaultParamRows()
        {
            // No (Page, Startup) row: the machine-local INI value must be
            // preserved by the default run.
            return new[]
            {
                ParamRec("Client", "StartupCode", "ClientStartup"),
                ParamRec("Alarm.Cluster1.AlarmServer1", "StartupCode", "AlarmServerStartup()"),
                ParamRec("IOServer.Cluster1.IOServer1", "StartupCode", "IO1Startup")
            };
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

        private void WriteIncludeDbf(string projectDirectory, params string[] includeNames)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(
                Path.Combine(projectDirectory, "INCLUDE.DBF"),
                CraftIncludeBytes(includeNames.ToList()));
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

        private string DefaultIniText()
        {
            return "; Citect configuration (preserve this comment)\r\n"
                + "[CtEdit]\r\n"
                + "USER=" + _userRoot + "\r\n"
                + "BIN=D:\\Fake\\Bin\r\n"
                + "RUN=D:\\Old\\OtherProj\r\n"
                + "LASTDATABASE=OtherProj\r\n"
                + "[General]\r\n"
                + "MultiProcess=0\r\n"
                + "[LAN]\r\n"
                + "TCPIP=1\r\n"
                + "[Server]\r\n"
                + "SomethingElse=keepme\r\n"
                + "[CtApi]\r\n"
                + "Remote=0\r\n"
                + "[Report]\r\n"
                + "InhibitEvent=1\r\n"
                + "[Unrelated]\r\n"
                + "KeepMe=yes\r\n"
                + "[IOServer.Cluster1.OldServer]\r\n"
                + "CPU=1\r\n"
                + "StartupCode=OldStartup\r\n"
                + "Events=OldEvent\r\n"
                + "Clusters=OtherCluster\r\n"
                + "[Page]\r\n"
                + "Startup=StalePage\r\n"
                + "ScanTime=100\r\n";
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private ToolResult Call(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("configure_computer_setup", arguments, _context);
        }

        private ToolResult CallConfigure(string projectName = MainProject, bool? dryRun = null)
        {
            Dictionary<string, object> args = Args("project_name", projectName);
            if (dryRun.HasValue)
            {
                args["dry_run"] = dryRun.Value;
            }

            return Call(args);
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

        private byte[] IniBytes()
        {
            return File.Exists(_iniPath) ? File.ReadAllBytes(_iniPath) : null;
        }

        private string IniText()
        {
            return Encoding.Default.GetString(File.ReadAllBytes(_iniPath));
        }

        private void AssertIniUnchanged(byte[] before)
        {
            Assert.Equal(before, File.ReadAllBytes(_iniPath));
        }

        private int BackupCount()
        {
            string directory = Path.Combine(_backupsDirectory, MainProject);
            return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.bak").Length : 0;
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

        private static List<Dictionary<string, object>> RowsOf(Dictionary<string, object> data, string key)
        {
            return Assert.IsType<List<object>>(data[key])
                .Cast<Dictionary<string, object>>().ToList();
        }

        private static Dictionary<string, object> FindChange(
            List<Dictionary<string, object>> changes, string section, string key)
        {
            return Assert.Single(changes, c =>
                string.Equals(Convert.ToString(c["section"]), section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(c["key"]), key, StringComparison.OrdinalIgnoreCase));
        }

        private void AssertValidationFailed(ToolResult result, byte[] iniBefore)
        {
            Assert.False(result.Ok, "Expected validation_failed but call succeeded.");
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertIniUnchanged(iniBefore);
            Assert.Equal(0, BackupCount());
            Assert.Contains("issues", ErrorDetailsOf(result));
        }

        private static byte[] BomBytes(string text)
        {
            byte[] textBytes = Encoding.UTF8.GetBytes(text);
            var result = new byte[3 + textBytes.Length];
            result[0] = 0xEF;
            result[1] = 0xBB;
            result[2] = 0xBF;
            Buffer.BlockCopy(textBytes, 0, result, 3, textBytes.Length);
            return result;
        }

        // --------------------------------------------------------------
        // Registration
        // --------------------------------------------------------------

        [Fact]
        public void Tool_IsRegisteredWithExpectedName()
        {
            Assert.Contains("configure_computer_setup", _registry.Definitions.Select(d => d.Name).ToList());
            Assert.Equal("configure_computer_setup", ConfigureComputerSetupTool.CreateDefinition().Name);
        }

        // --------------------------------------------------------------
        // Live success (Spike A exact keys, preservation, backup)
        // --------------------------------------------------------------

        [Fact]
        public void LiveRun_StandaloneStarterLikeTopology_WritesSpikeAKeysPreservingUnrelatedAndBacksUp()
        {
            byte[] iniBefore = IniBytes();

            Dictionary<string, object> data = DataOf(CallConfigure());

            Assert.Equal(MainProject, data["project_name"]);
            Assert.False((bool)data["dry_run"]);
            Assert.Equal(_iniPath, data["ini_path"]);
            Assert.Equal(ClusterName, data["cluster"]);
            Assert.Null(data["startup_page_from_param"]);

            List<Dictionary<string, object>> servers = RowsOf(data, "servers");
            Assert.Equal(
                new[] { "AlarmServer1", "IOServer1", "MixerServer", "TrendServer1", "ReportServer1" },
                servers.Select(s => Convert.ToString(s["name"])).ToArray());

            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            string backupPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(iniBefore, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.Equal(1, BackupCount());

            string text = IniText();
            Dictionary<string, Dictionary<string, string>> parsed = ParseIni(text);

            Assert.Equal("1", IniSection(parsed, "General")["MultiProcess"]);
            Assert.Equal("0", IniSection(parsed, "LAN")["TCPIP"]);
            Dictionary<string, string> serverSection = IniSection(parsed, "Server");
            Assert.Equal("1", serverSection["AutoLoginMode"]);
            Assert.Equal("keepme", serverSection["SomethingElse"]);

            Dictionary<string, string> ctEdit = IniSection(parsed, "CtEdit");
            Assert.Equal(_projectDirectory, ctEdit["RUN"]);
            Assert.Equal(MainProject, ctEdit["LASTDATABASE"]);
            Assert.Equal(_projectDirectory, ctEdit["LASTDATABASEPATH"]);
            Assert.Equal(_projectDirectory, ctEdit["LASTSETUPPATH"]);
            Assert.Equal(_userRoot, ctEdit["USER"]);
            Assert.Equal(@"D:\Fake\Bin", ctEdit["BIN"]);

            Dictionary<string, string> client = IniSection(parsed, "Client");
            Assert.Equal("0", client["ComputerRole"]);
            Assert.Equal("0", client["FullLicense"]);
            Assert.Equal("1", client["PartOfTrustedNetwork"]);
            Assert.Equal(string.Empty, client["CPU"]);
            Assert.Equal("ClientStartup", client["StartupCode"]);
            Assert.Equal(string.Empty, client["Events"]);
            Assert.Equal(ClusterName, client["Clusters"]);

            Dictionary<string, string> alarm = IniSection(parsed, "Alarm.Cluster1.AlarmServer1");
            Assert.Equal(string.Empty, alarm["CPU"]);
            Assert.Equal("AlarmServerStartup()", alarm["StartupCode"]);
            Assert.Equal(string.Empty, alarm["Events"]);
            Assert.Equal(ClusterName, alarm["Clusters"]);

            Dictionary<string, string> io1 = IniSection(parsed, "IOServer.Cluster1.IOServer1");
            Assert.Equal("IO1Startup", io1["StartupCode"]);
            Assert.Equal(ClusterName, io1["Clusters"]);

            Dictionary<string, string> io2 = IniSection(parsed, "IOServer.Cluster1.MixerServer");
            Assert.Equal(string.Empty, io2["StartupCode"]);
            Assert.Equal(ClusterName, io2["Clusters"]);

            // TrendServer1 ships a blank CLUSTER row; it still binds to Cluster1.
            Dictionary<string, string> trend = IniSection(parsed, "Trend.Cluster1.TrendServer1");
            Assert.Equal(string.Empty, trend["StartupCode"]);
            Assert.Equal(ClusterName, trend["Clusters"]);

            Dictionary<string, string> report = IniSection(parsed, "Report.Cluster1.ReportServer1");
            Assert.Equal(string.Empty, report["StartupCode"]);
            Assert.Equal(ClusterName, report["Clusters"]);

            // Unrelated content preserved exactly, including the stale
            // accumulated component section the Wizard never cleans.
            Assert.Contains("; Citect configuration (preserve this comment)", text);
            Assert.Contains("[CtApi]\r\nRemote=0\r\n", text);
            Assert.Equal("yes", IniSection(parsed, "Unrelated")["KeepMe"]);
            Assert.Equal("OldStartup", IniSection(parsed, "IOServer.Cluster1.OldServer")["StartupCode"]);
            Assert.Equal("StalePage", IniSection(parsed, "Page")["Startup"]);
            Assert.Equal("100", IniSection(parsed, "Page")["ScanTime"]);

            // New component sections appended in Wizard order.
            int clientIndex = text.IndexOf("[Client]", StringComparison.Ordinal);
            int alarmIndex = text.IndexOf("[Alarm.Cluster1.AlarmServer1]", StringComparison.Ordinal);
            int io1Index = text.IndexOf("[IOServer.Cluster1.IOServer1]", StringComparison.Ordinal);
            int io2Index = text.IndexOf("[IOServer.Cluster1.MixerServer]", StringComparison.Ordinal);
            int trendIndex = text.IndexOf("[Trend.Cluster1.TrendServer1]", StringComparison.Ordinal);
            int reportIndex = text.IndexOf("[Report.Cluster1.ReportServer1]", StringComparison.Ordinal);
            Assert.True(clientIndex >= 0 && clientIndex < alarmIndex);
            Assert.True(alarmIndex < io1Index && io1Index < io2Index);
            Assert.True(io2Index < trendIndex && trendIndex < reportIndex);

            List<Dictionary<string, object>> changes = RowsOf(data, "changes");
            Assert.Equal(changes.Count, data["change_count"]);
            Assert.True(changes.Count > 0);

            Dictionary<string, object> multi = FindChange(changes, "General", "MultiProcess");
            Assert.Equal("0", multi["before"]);
            Assert.Equal("1", multi["after"]);

            Dictionary<string, object> login = FindChange(changes, "Server", "AutoLoginMode");
            Assert.Null(login["before"]);
            Assert.Equal("1", login["after"]);

            Dictionary<string, object> run = FindChange(changes, "CtEdit", "RUN");
            Assert.Equal(@"D:\Old\OtherProj", run["before"]);
            Assert.Equal(_projectDirectory, run["after"]);

            Dictionary<string, object> cpu = FindChange(changes, "Client", "CPU");
            Assert.Null(cpu["before"]);
            Assert.Equal(string.Empty, cpu["after"]);

            Assert.DoesNotContain(changes, c =>
                string.Equals(Convert.ToString(c["section"]), "Page", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void DryRun_ReturnsExactDiffWithZeroWritesAndZeroBackups()
        {
            byte[] iniBefore = IniBytes();

            Dictionary<string, object> data = DataOf(CallConfigure(dryRun: true));

            Assert.True((bool)data["dry_run"]);
            Assert.Equal(MainProject, data["project_name"]);
            Assert.Equal(_iniPath, data["ini_path"]);
            Assert.Equal(ClusterName, data["cluster"]);
            Assert.Null(data["startup_page_from_param"]);
            Assert.Equal(5, RowsOf(data, "servers").Count);
            Assert.Empty(Assert.IsType<List<object>>(data["backups"]));

            List<Dictionary<string, object>> changes = RowsOf(data, "changes");
            Assert.Equal(changes.Count, data["change_count"]);
            Assert.True(changes.Count > 0);
            Assert.Equal("0", FindChange(changes, "General", "MultiProcess")["before"]);
            Assert.Equal("ClientStartup", FindChange(changes, "Client", "StartupCode")["after"]);
            Assert.Equal(_projectDirectory, FindChange(changes, "CtEdit", "LASTSETUPPATH")["after"]);

            AssertIniUnchanged(iniBefore);
            Assert.Equal(0, BackupCount());
        }

        // --------------------------------------------------------------
        // Topology validation (fail fast, INI untouched)
        // --------------------------------------------------------------

        [Fact]
        public void LiveRun_MultiCluster_FailsValidationAndLeavesIniUntouched()
        {
            RewriteCluster(ClusterRec(ClusterName), ClusterRec("Cluster2"));
            byte[] before = IniBytes();

            AssertValidationFailed(CallConfigure(), before);
        }

        [Fact]
        public void LiveRun_ZeroClusters_FailsValidationAndLeavesIniUntouched()
        {
            RewriteCluster();
            byte[] before = IniBytes();

            AssertValidationFailed(CallConfigure(), before);
        }

        [Fact]
        public void LiveRun_StandbyServerMode_FailsValidationAndLeavesIniUntouched()
        {
            RewriteRoleTable("almsrv.DBF", RoleRec("AlarmServer1", "Standby", ClusterName, "localhost"));
            byte[] before = IniBytes();

            AssertValidationFailed(CallConfigure(), before);
        }

        [Fact]
        public void LiveRun_WrongClusterServer_FailsValidationAndLeavesIniUntouched()
        {
            RewriteRoleTable("trnsrv.DBF", RoleRec("TrendServer1", "Primary", "OtherCluster", "localhost"));
            byte[] before = IniBytes();

            AssertValidationFailed(CallConfigure(), before);
        }

        [Fact]
        public void LiveRun_RemoteNetaddr_FailsValidationAndLeavesIniUntouched()
        {
            RewriteRoleTable("repsrv.DBF", RoleRec("ReportServer1", "Primary", ClusterName, "203.0.113.10"));
            byte[] before = IniBytes();

            AssertValidationFailed(CallConfigure(), before);
        }

        [Fact]
        public void LiveRun_RemoteComputerDnsName_FailsValidationAndLeavesIniUntouched()
        {
            RewriteComputer(
                ComputerRec("StandaloneServer", "localhost"),
                ComputerRec("MixerServer", "203.0.113.10"));
            byte[] before = IniBytes();

            AssertValidationFailed(CallConfigure(), before);
        }

        // --------------------------------------------------------------
        // Guards: lockouts, system project, existence, INI resolution
        // --------------------------------------------------------------

        [Fact]
        public void LiveRun_StudioLockout_BlocksAndLeavesIniUntouched()
        {
            byte[] before = IniBytes();
            _host.StudioRunning = true;

            ToolResult result = CallConfigure();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            AssertIniUnchanged(before);
            Assert.Equal(0, BackupCount());
        }

        [Fact]
        public void LiveRun_RuntimeLockout_BlocksAndLeavesIniUntouched()
        {
            byte[] before = IniBytes();
            _host.RuntimeRunning = true;

            ToolResult result = CallConfigure();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            AssertIniUnchanged(before);
            Assert.Equal(0, BackupCount());
        }

        [Fact]
        public void LiveRun_SystemProject_BlockedAndLeavesIniUntouched()
        {
            byte[] before = IniBytes();

            ToolResult result = CallConfigure("System");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            AssertIniUnchanged(before);
            Assert.Equal(0, BackupCount());
        }

        [Fact]
        public void LiveRun_UnknownProject_NotFoundAndLeavesIniUntouched()
        {
            byte[] before = IniBytes();

            ToolResult result = CallConfigure("NoSuchProj");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            AssertIniUnchanged(before);
            Assert.Equal(0, BackupCount());
        }

        [Fact]
        public void LiveRun_ProjectAbsentFromMaster_NotFoundAndLeavesIniUntouched()
        {
            RewriteMaster(MasterRow("OtherProj", _projectDirectory));
            byte[] before = IniBytes();

            ToolResult result = CallConfigure();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            AssertIniUnchanged(before);
            Assert.Equal(0, BackupCount());
        }

        [Fact]
        public void LiveRun_CliOverrideIsolation_WritesOnlySiblingIniNeverRegistryIni()
        {
            _context.CitectIniStore = new FileCitectIniStore(_host, delegate { return _registryIniPath; });

            Dictionary<string, object> data = DataOf(CallConfigure());

            Assert.Equal(_iniPath, data["ini_path"]);
            Assert.Equal(_projectDirectory, IniSection(ParseIni(IniText()), "CtEdit")["RUN"]);
            Assert.Equal(_registryIniBytes, File.ReadAllBytes(_registryIniPath));
        }

        [Fact]
        public void LiveRun_MissingSiblingIni_FailsNotFoundAndCreatesNothing()
        {
            File.Delete(_iniPath);

            ToolResult result = CallConfigure();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.False(File.Exists(_iniPath));
            Assert.Equal(_registryIniBytes, File.ReadAllBytes(_registryIniPath));
            Assert.Equal(0, BackupCount());
        }

        // --------------------------------------------------------------
        // Encoding, [Page]Startup precedence, idempotency, chain
        // --------------------------------------------------------------

        [Fact]
        public void LiveRun_Utf8Bom_PreservedByteForByteAndBackupMatchesOriginal()
        {
            byte[] bomBytes = BomBytes(DefaultIniText());
            File.WriteAllBytes(_iniPath, bomBytes);

            Dictionary<string, object> data = DataOf(CallConfigure());

            byte[] rewritten = File.ReadAllBytes(_iniPath);
            Assert.True(rewritten.Length > 3);
            Assert.Equal(0xEF, rewritten[0]);
            Assert.Equal(0xBB, rewritten[1]);
            Assert.Equal(0xBF, rewritten[2]);

            string backupPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.Equal(bomBytes, File.ReadAllBytes(backupPath));

            string decoded = Encoding.UTF8.GetString(rewritten, 3, rewritten.Length - 3);
            Assert.Equal(_projectDirectory, IniSection(ParseIni(decoded), "CtEdit")["RUN"]);
        }

        [Fact]
        public void LiveRun_ParamDefinesPageStartup_ClearsStaleIniPageStartup()
        {
            RewriteParam(
                ParamRec("Client", "StartupCode", "ClientStartup"),
                ParamRec("Page", "Startup", "Menu"));

            Dictionary<string, object> data = DataOf(CallConfigure());

            Assert.Equal("Menu", data["startup_page_from_param"]);
            Dictionary<string, string> page = IniSection(ParseIni(IniText()), "Page");
            Assert.False(page.ContainsKey("Startup"));
            Assert.Equal("100", page["ScanTime"]);

            Dictionary<string, object> removal = FindChange(RowsOf(data, "changes"), "Page", "Startup");
            Assert.Equal("StalePage", removal["before"]);
            Assert.Null(removal["after"]);
        }

        [Fact]
        public void LiveRun_ParamDefinesPageStartup_ClearsAllDuplicatePageStartupOccurrences()
        {
            // Low #4 regression: duplicate Startup= lines in [Page]
            // (same section and a second [Page] section) are ALL
            // cleared when param.dbf defines [Page]Startup.
            RewriteParam(
                ParamRec("Client", "StartupCode", "ClientStartup"),
                ParamRec("Page", "Startup", "Menu"));

            string iniText = DefaultIniText().Replace(
                "Startup=StalePage\r\n",
                "Startup=StalePage\r\nStartup=DupInSameSection\r\nStartup=ThirdDup\r\n")
                + "[Page]\r\nStartup=SecondSectionPage\r\n";
            File.WriteAllBytes(_iniPath, Encoding.Default.GetBytes(iniText));

            Dictionary<string, object> data = DataOf(CallConfigure());

            Assert.Equal("Menu", data["startup_page_from_param"]);
            string text = IniText();
            Assert.DoesNotContain("StalePage", text);
            Assert.DoesNotContain("DupInSameSection", text);
            Assert.DoesNotContain("ThirdDup", text);
            Assert.DoesNotContain("SecondSectionPage", text);

            List<Dictionary<string, object>> removals = RowsOf(data, "changes")
                .Where(c => string.Equals(Convert.ToString(c["section"]), "Page", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Convert.ToString(c["key"]), "Startup", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(4, removals.Count);
            Assert.Equal(
                new[] { "StalePage", "DupInSameSection", "ThirdDup", "SecondSectionPage" },
                removals.Select(r => Convert.ToString(r["before"])).ToArray());
            Assert.All(removals, r => Assert.Null(r["after"]));
        }

        [Fact]
        public void LiveRun_ParamOmitsPageStartup_PreservesIniPageStartup()
        {
            // Default param rows carry no (Page, Startup) row.
            Dictionary<string, object> data = DataOf(CallConfigure());

            Assert.Null(data["startup_page_from_param"]);
            Assert.Equal("StalePage", IniSection(ParseIni(IniText()), "Page")["Startup"]);
            Assert.DoesNotContain(RowsOf(data, "changes"), c =>
                string.Equals(Convert.ToString(c["section"]), "Page", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void LiveRun_SecondRun_IdempotentNoChangesNoNewBackup()
        {
            DataOf(CallConfigure());
            byte[] afterFirst = IniBytes();
            Assert.Equal(1, BackupCount());

            Dictionary<string, object> second = DataOf(CallConfigure());

            Assert.False((bool)second["dry_run"]);
            Assert.Empty(RowsOf(second, "changes"));
            Assert.Equal(0, second["change_count"]);
            Assert.Empty(Assert.IsType<List<object>>(second["backups"]));
            Assert.Null(second["operation_id"]);
            Assert.Equal(afterFirst, IniBytes());
            Assert.Equal(1, BackupCount());
        }

        [Fact]
        public void LiveRun_StartupCodeInheritedFromIncludeChain()
        {
            WriteIncludeDbf(_projectDirectory, IncludeProject);
            RewriteParam(ParamRec("Alarm.Cluster1.AlarmServer1", "StartupCode", "AlarmServerStartup()"));

            Dictionary<string, object> data = DataOf(CallConfigure());

            Assert.Equal(
                "InheritedClientStartup",
                IniSection(ParseIni(IniText()), "Client")["StartupCode"]);
            Assert.Equal(
                "AlarmServerStartup()",
                IniSection(ParseIni(IniText()), "Alarm.Cluster1.AlarmServer1")["StartupCode"]);
        }
    }
}
