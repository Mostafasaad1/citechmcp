using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using CitechMcp.Server;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>import_io_list</c> (Issue #71, V4.0 Canonical
    /// PLC I/O Map Bulk Import) through the dispatch boundary against temp
    /// copies of the captured minimal-project fixture. Strictly offline:
    /// fake host environment, temp directories only, no Citect processes.
    /// </summary>
    public sealed class IoListImportTests : IDisposable
    {
        private const string MainProject = "MainProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public IoListImportTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpIoListImportTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildProject();

            foreach (string stem in new[] { "variable", "digalm", "anaalm", "Trend" })
            {
                File.WriteAllBytes(ProjectFile(MainProject, stem + ".NDX"), new byte[] { 1, 2, 3 });
            }

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);

            _registry = new ToolRegistry();
            _registry.Register(ImportIoListTool.CreateDefinition());
            _registry.Register(QueryVariableTagsTool.CreateDefinition());
            _registry.Register(ListAlarmsTool.CreateDefinition());
            _registry.Register(ListTrendsTool.CreateDefinition());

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
        // Fixture project
        // --------------------------------------------------------------

        private void BuildProject()
        {
            string fixture = LocateFixtureDirectory();
            string dir = ProjectDir(MainProject);
            Directory.CreateDirectory(dir);
            foreach (string fileName in new[]
            {
                "cluster.DBF", "units.DBF", "equip.DBF", "variable.DBF",
                "digalm.DBF", "anaalm.DBF", "advalm.DBF", "category.DBF", "Trend.dbf"
            })
            {
                File.Copy(Path.Combine(fixture, fileName), Path.Combine(dir, fileName));
            }

            // Single cluster in the project (drives cluster defaulting).
            RewriteTable(dir, "cluster.DBF",
                Row(Tuple.Create("NAME", "Cluster1"), Tuple.Create("COMMENT", "only cluster")));

            RewriteTable(dir, "category.DBF",
                Row(Tuple.Create("CATEGORY", "1"), Tuple.Create("COMMENT", "cat one")),
                Row(Tuple.Create("CATEGORY", "2"), Tuple.Create("COMMENT", "cat two")));

            RewriteTable(dir, "variable.DBF",
                VarRow("ExistingTag", "INT", "DISK_PLC", "I1", "Cluster1", "", "", "existing comment",
                    Tuple.Create("ENG_UNITS", "old")),
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"));

            RewriteTable(dir, "digalm.DBF",
                Row(Tuple.Create("TAG", "ExistingTag"), Tuple.Create("NAME", "ExistingTag"),
                    Tuple.Create("DESC", "existing alarm"), Tuple.Create("VAR_A", "ExistingTag"),
                    Tuple.Create("CATEGORY", "1"), Tuple.Create("CLUSTER", "Cluster1"),
                    Tuple.Create("COMMENT", "existing alarm comment")));

            RewriteTable(dir, "anaalm.DBF");

            RewriteTable(dir, "Trend.dbf",
                Row(Tuple.Create("NAME", "ExistingTag"), Tuple.Create("EXPR", "ExistingTag"),
                    Tuple.Create("CLUSTER", "Cluster1"), Tuple.Create("SAMPLEPER", "00:00:05"),
                    Tuple.Create("PERIOD", "24:00:00"), Tuple.Create("TYPE", "TRN_PERIODIC"),
                    Tuple.Create("COMMENT", "existing trend")));
            RewriteTable(dir, "advalm.DBF");

            WriteIncludeDbf(dir);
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

        private static Dictionary<string, string> VarRow(
            string name, string type, string unit, string addr, string cluster,
            string equip, string item, string comment,
            params Tuple<string, string>[] extra)
        {
            List<Tuple<string, string>> fields = new List<Tuple<string, string>>
            {
                Tuple.Create("NAME", name),
                Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", addr),
                Tuple.Create("CLUSTER", cluster),
                Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item),
                Tuple.Create("COMMENT", comment)
            };
            fields.AddRange(extra);
            return Row(fields.ToArray());
        }

        private static void RewriteTable(string projectDirectory, string fileName, params Dictionary<string, string>[] rows)
        {
            string path = Path.Combine(projectDirectory, fileName);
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

        private void WriteIncludeDbf(string projectDirectory)
        {
            Directory.CreateDirectory(projectDirectory);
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

        private string ProjectDir(string projectName)
        {
            return Path.Combine(_userRoot, projectName);
        }

        private string ProjectFile(string projectName, params string[] parts)
        {
            string path = ProjectDir(projectName);
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private byte[] BytesOf(string fileName)
        {
            return File.ReadAllBytes(ProjectFile(MainProject, fileName));
        }

        private Dictionary<string, byte[]> SnapshotAll()
        {
            Dictionary<string, byte[]> map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in new[] { "variable.DBF", "digalm.DBF", "anaalm.DBF", "Trend.dbf" })
            {
                map[f] = BytesOf(f);
            }

            return map;
        }

        private void AssertAllUnchanged(Dictionary<string, byte[]> before)
        {
            foreach (KeyValuePair<string, byte[]> pair in before)
            {
                Assert.Equal(pair.Value, BytesOf(pair.Key));
            }
        }

        private ToolResult Call(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("import_io_list", arguments, _context);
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
            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Code + ": " + result.Error.Message + " " + DescribeDetails(result));
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static string DescribeDetails(ToolResult result)
        {
            if (result == null || result.Error == null || result.Error.Details == null)
            {
                return string.Empty;
            }

            return Newtonsoft.Json.JsonConvert.SerializeObject(result.Error.Details);
        }

        private static Dictionary<string, object> ErrorDetailsOf(ToolResult result)
        {
            Assert.False(result.Ok, "Expected failure but call succeeded.");
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static Dictionary<string, object> IoRow(params object[] nameValues)
        {
            return Args(nameValues);
        }

        private static Dictionary<string, object> ValidRow(string name)
        {
            return IoRow(
                "name", name, "type", "INT", "unit", "DISK_PLC",
                "addr", "I900", "cluster", "Cluster1", "comment", "imported " + name);
        }

        private List<Dictionary<string, object>> QueryTags(string pattern)
        {
            ToolResult result = _registry.Dispatch(
                "query_variable_tags",
                Args("project_name", MainProject, "name_pattern", pattern),
                _context);
            Dictionary<string, object> data = DataOf(result);
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["tags"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private Dictionary<string, object> FindTag(string name)
        {
            return Assert.Single(QueryTags(name),
                r => string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private List<Dictionary<string, object>> ListAlarms(string pattern)
        {
            ToolResult result = _registry.Dispatch(
                "list_alarms",
                Args("project_name", MainProject, "name_pattern", pattern),
                _context);
            Dictionary<string, object> data = DataOf(result);
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["alarms"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private List<Dictionary<string, object>> ListTrends(string pattern)
        {
            ToolResult result = _registry.Dispatch(
                "list_trends",
                Args("project_name", MainProject, "name_pattern", pattern),
                _context);
            Dictionary<string, object> data = DataOf(result);
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["trends"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static int IntOf(Dictionary<string, object> data, string key)
        {
            return Convert.ToInt32(data[key]);
        }

        private List<string> BackupPaths()
        {
            List<string> all = new List<string>();
            string backupDir = Path.Combine(_backupsDirectory, MainProject);
            if (Directory.Exists(backupDir))
            {
                all.AddRange(Directory.GetFiles(backupDir, "*.bak"));
            }

            return all;
        }

        // --------------------------------------------------------------
        // JSON inline success: tag + digital alarm + trend, multi-table backup
        // --------------------------------------------------------------

        [Fact]
        public void JsonInline_CreateTagDigitalAlarmAndTrend_BackupAndNdxInvalidation()
        {
            Dictionary<string, byte[]> before = SnapshotAll();

            Dictionary<string, object> row = IoRow(
                "name", "Motor01_Run", "type", "DIGITAL", "unit", "DISK_PLC",
                "addr", "D100", "comment", "Motor run",
                "alarm", IoRow("kind", "digital", "desc", "Motor fault", "category", "1"),
                "trend", IoRow("enabled", true, "sample_period", "00:00:05", "history_period", "24:00:00", "type", "TRN_PERIODIC"));

            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { row }));

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["dry_run"]);
            Assert.Equal(1, IntOf(data, "rows_parsed"));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal(0, IntOf(data, "tags_updated_count"));
            Assert.Equal(0, IntOf(data, "tags_skipped_count"));
            Assert.Equal(1, IntOf(data, "alarms_created_count"));
            Assert.Equal(1, IntOf(data, "trends_created_count"));
            Assert.False(string.IsNullOrEmpty(Convert.ToString(data["backup_id"])));
            Assert.False(string.IsNullOrEmpty(Convert.ToString(data["operation_id"])));
            List<object> backups = Assert.IsType<List<object>>(data["backups"]);
            Assert.Equal(3, backups.Count);
            foreach (object backup in backups)
            {
                Assert.True(File.Exists((string)backup), "backup missing: " + backup);
                Assert.Contains(Convert.ToString(data["operation_id"]).Substring(0, 8), Path.GetFileName((string)backup));
            }

            // Multi-table snapshot contents equal the pre-import bytes.
            Assert.Contains(backups.Select(b => (string)b), p => File.ReadAllBytes(p).SequenceEqual(before["variable.DBF"]));
            Assert.Contains(backups.Select(b => (string)b), p => File.ReadAllBytes(p).SequenceEqual(before["digalm.DBF"]));
            Assert.Contains(backups.Select(b => (string)b), p => File.ReadAllBytes(p).SequenceEqual(before["Trend.dbf"]));

            Assert.False(File.Exists(ProjectFile(MainProject, "variable.NDX")));
            Assert.False(File.Exists(ProjectFile(MainProject, "digalm.NDX")));
            Assert.False(File.Exists(ProjectFile(MainProject, "Trend.NDX")));
            Assert.True(File.Exists(ProjectFile(MainProject, "anaalm.NDX"))); // untouched table keeps its index

            Dictionary<string, object> tag = FindTag("Motor01_Run");
            Assert.Equal("DIGITAL", tag["type"]);
            Assert.Equal("DISK_PLC", tag["io_device"]);
            Assert.Equal("D100", tag["address"]);
            Assert.Equal("Cluster1", tag["cluster"]); // single-cluster default
            Assert.Equal("Motor run", tag["comment"]);

            Dictionary<string, object> alarm = Assert.Single(ListAlarms("Motor01_Run"));
            Assert.Equal("digital", alarm["type"]);
            Assert.Equal("Motor01_Run", alarm["var_a"]);
            Assert.Equal("Motor fault", alarm["description"]);
            Assert.Equal("1", alarm["category"]);

            Dictionary<string, object> trend = Assert.Single(ListTrends("Motor01_Run"));
            Assert.Equal("Motor01_Run", trend["expr"]);
            Assert.Equal("00:00:05", trend["sample_period"]);
            Assert.Equal("24:00:00", trend["period"]);
        }

        [Fact]
        public void JsonInline_AnalogAlarmThresholdsAndUintType_Stored()
        {
            Dictionary<string, object> row = IoRow(
                "name", "Tank01_Level", "type", "UINT", "unit", "DISK_PLC",
                "addr", "I200", "raw_zero", "0", "raw_full", "100",
                "eng_zero", "0", "eng_full", "10", "eng_units", "m",
                "format", "##.#", "deadband", "0.1",
                "alarm", IoRow(
                    "kind", "analog", "name", "Tank01_HiHi", "desc", "Tank high high",
                    "category", "2", "low_low", "0", "low", "1", "high", "8", "high_high", "9",
                    "deadband", "0.2"));

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { row })));

            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal(1, IntOf(data, "alarms_created_count"));

            Dictionary<string, object> tag = FindTag("Tank01_Level");
            Assert.Equal("UINT", tag["type"]);
            Assert.Equal("m", tag["eng_units"]);

            Dictionary<string, object> alarm = Assert.Single(ListAlarms("Tank01_HiHi"));
            Assert.Equal("analog", alarm["type"]);
            Assert.Equal("Tank01_Level", alarm["var"]);
            Assert.Equal("9", alarm["high_high"]);
            Assert.Equal("8", alarm["high"]);
            Assert.Equal("1", alarm["low"]);
            Assert.Equal("0", alarm["low_low"]);
            Assert.Equal("Tank high high", alarm["display_name"]);
            Assert.Equal("2", alarm["category"]);
        }

        [Fact]
        public void JsonInline_AliasFieldsIoDeviceAddressEquipment_Accepted()
        {
            Dictionary<string, object> row = IoRow(
                "name", "AliasTag", "type", "REAL", "io_device", "DISK_PLC",
                "address", "I300", "equipment", "Plant.Bottler.Filler", "item", "RealPower");
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { row })));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Dictionary<string, object> tag = FindTag("AliasTag");
            Assert.Equal("Plant.Bottler.Filler", tag["equipment"]);
            Assert.Equal("RealPower", tag["item"]);
        }

        // --------------------------------------------------------------
        // CSV inline
        // --------------------------------------------------------------

        [Fact]
        public void CsvInline_QuotedCommasEscapedQuotesFlatAlarmAndTrend()
        {
            string csv =
                "Name,TYPE,Unit,Addr,Cluster,Comment,eng_units,alarm_kind,alarm_desc,alarm_category,alarm_high,alarm_high_high,alarm_low,trend_enabled,trend_name,trend_sample_period,trend_history_period,trend_type\r\n"
                + "CsvTag01,REAL,DISK_PLC,I400,Cluster1,\"Pump, \"\"main\"\" level\",mm,analog,\"High level, urgent\",2,90,100,10,true,CsvTrend01,00:00:10,24:00:00,TRN_PERIODIC\r\n"
                + "\r\n"
                + "CsvTag02,DIGITAL,DISK_PLC,D400,Cluster1,Plain,,digital,Plain fault,1,,,,false,,,,\r\n";

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "csv_content", csv)));

            Assert.Equal(2, IntOf(data, "rows_parsed"));
            Assert.Equal(2, IntOf(data, "tags_created_count"));
            Assert.Equal(2, IntOf(data, "alarms_created_count"));
            Assert.Equal(1, IntOf(data, "trends_created_count"));

            Dictionary<string, object> tag = FindTag("CsvTag01");
            Assert.Equal("Pump, \"main\" level", tag["comment"]);

            Dictionary<string, object> alarm = Assert.Single(ListAlarms("CsvTag01"));
            Assert.Equal("analog", alarm["type"]);
            Assert.Equal("High level, urgent", alarm["display_name"]);
            Assert.Equal("90", alarm["high"]);
            Assert.Equal("100", alarm["high_high"]);
            Assert.Equal("10", alarm["low"]);

            Dictionary<string, object> trend = Assert.Single(ListTrends("CsvTrend01"));
            Assert.Equal("CsvTag01", trend["expr"]);
            Assert.Equal("00:00:10", trend["sample_period"]);

            Assert.Single(ListAlarms("CsvTag02"));
            Assert.Empty(ListTrends("CsvTag02"));
        }

        [Fact]
        public void CsvInline_UnterminatedQuote_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            string csv = "name,type,unit,addr,comment\nBadCsv,INT,DISK_PLC,I1,\"never closed\n";
            ToolResult result = Call(Args("project_name", MainProject, "csv_content", csv));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        // --------------------------------------------------------------
        // File path modes
        // --------------------------------------------------------------

        [Fact]
        public void FilePath_CsvFile_Imports()
        {
            string path = Path.Combine(_root, "io-list.csv");
            File.WriteAllText(path,
                "name,type,unit,addr,cluster,comment\nFileCsvTag,INT,DISK_PLC,I500,Cluster1,file csv\n");
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "file_path", path)));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal("file csv", FindTag("FileCsvTag")["comment"]);
        }

        [Fact]
        public void FilePath_JsonArrayFile_Imports()
        {
            string path = Path.Combine(_root, "io-list.json");
            File.WriteAllText(path,
                "[{\"name\":\"FileJsonTag\",\"type\":\"INT\",\"unit\":\"DISK_PLC\",\"addr\":\"I501\",\"cluster\":\"Cluster1\",\"comment\":\"file json\"}]");
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "file_path", path)));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal("file json", FindTag("FileJsonTag")["comment"]);
        }

        [Fact]
        public void FilePath_JsonRowsObjectFile_Imports()
        {
            string path = Path.Combine(_root, "io-list-rows.json");
            File.WriteAllText(path,
                "{\"rows\":[{\"name\":\"FileJsonRowsTag\",\"type\":\"INT\",\"unit\":\"DISK_PLC\",\"addr\":\"I502\",\"cluster\":\"Cluster1\"}]}");
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "file_path", path)));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Single(QueryTags("FileJsonRowsTag"));
        }

        [Fact]
        public void FilePath_Missing_NotFound()
        {
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "file_path", Path.Combine(_root, "no-such-list.csv")));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        [Fact]
        public void FilePath_UnsupportedExtension_ValidationFailed()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            string path = Path.Combine(_root, "io-list.txt");
            File.WriteAllText(path, "name,type\nX,INT\n");
            ToolResult result = Call(Args("project_name", MainProject, "file_path", path));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void FilePath_MalformedJson_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            string path = Path.Combine(_root, "broken.json");
            File.WriteAllText(path, "{ not json");
            ToolResult result = Call(Args("project_name", MainProject, "file_path", path));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        // --------------------------------------------------------------
        // Input mode selection
        // --------------------------------------------------------------

        [Fact]
        public void InputMode_NoneProvided_ValidationFailed()
        {
            ToolResult result = Call(Args("project_name", MainProject));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
        }

        [Fact]
        public void InputMode_MultipleProvided_ValidationFailed()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { ValidRow("ModeTag") },
                "csv_content", "name,type,unit,addr\nModeTag2,INT,DISK_PLC,I1\n"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void EmptyRows_ValidationFailed()
        {
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object>()));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
        }

        // --------------------------------------------------------------
        // dry_run
        // --------------------------------------------------------------

        [Fact]
        public void DryRun_WithStudioAndRuntimeRunning_ZeroWritesCountsAndPlannedChanges()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            int backupsBefore = BackupPaths().Count;
            _host.StudioRunning = true;
            _host.RuntimeRunning = true;
            try
            {
                Dictionary<string, object> newRow = IoRow(
                    "name", "DryTag", "type", "INT", "unit", "DISK_PLC", "addr", "I600",
                    "alarm", IoRow("kind", "digital", "category", "1"),
                    "trend", IoRow("enabled", true));
                Dictionary<string, object> existingRow = IoRow(
                    "name", "ExistingTag", "type", "INT", "unit", "DISK_PLC", "addr", "I1",
                    "comment", "would update",
                    "alarm", IoRow("kind", "digital", "desc", "would update alarm"),
                    "trend", IoRow("enabled", true));

                ToolResult result = Call(Args(
                    "project_name", MainProject,
                    "dry_run", true,
                    "rows", new List<object> { newRow, existingRow }));

                Dictionary<string, object> data = DataOf(result);
                Assert.Equal(true, data["dry_run"]);
                Assert.Equal(2, IntOf(data, "rows_parsed"));
                Assert.Equal(1, IntOf(data, "tags_to_create"));
                Assert.Equal(1, IntOf(data, "tags_to_update"));
                Assert.Equal(0, IntOf(data, "tags_to_skip"));
                Assert.Equal(1, IntOf(data, "alarms_to_create"));
                Assert.Equal(1, IntOf(data, "alarms_to_update"));
                Assert.Equal(0, IntOf(data, "alarms_to_skip"));
                Assert.Equal(1, IntOf(data, "trends_to_create"));
                Assert.Equal(1, IntOf(data, "trends_to_update"));
                Assert.Equal(0, IntOf(data, "trends_to_skip"));
                List<object> planned = Assert.IsType<List<object>>(data["planned_changes"]);
                Assert.Equal(6, planned.Count);
                Assert.Contains(planned.Cast<Dictionary<string, object>>().ToList(),
                    p => Convert.ToString(p["entity"]) == "tag" && Convert.ToString(p["action"]) == "create");
                Assert.Contains(planned.Cast<Dictionary<string, object>>().ToList(),
                    p => Convert.ToString(p["entity"]) == "alarm" && Convert.ToString(p["action"]) == "update");
                Assert.IsType<List<object>>(data["warnings"]);

                AssertAllUnchanged(before);
                Assert.Equal(backupsBefore, BackupPaths().Count);
                Assert.Empty(QueryTags("DryTag"));
                Assert.Equal("existing comment", FindTag("ExistingTag")["comment"]);
            }
            finally
            {
                _host.StudioRunning = false;
                _host.RuntimeRunning = false;
            }
        }

        [Fact]
        public void DryRun_SkipPolicy_CountsSkips()
        {
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "dry_run", true,
                "conflict_policy", "skip",
                "rows", new List<object>
                {
                    IoRow("name", "ExistingTag", "type", "INT", "unit", "DISK_PLC", "addr", "I1",
                        "alarm", IoRow("kind", "digital")),
                    ValidRow("DrySkipNewTag")
                })));
            Assert.Equal(1, IntOf(data, "tags_to_skip"));
            Assert.Equal(1, IntOf(data, "tags_to_create"));
            Assert.Equal(1, IntOf(data, "alarms_to_skip"));
        }

        // --------------------------------------------------------------
        // conflict_policy
        // --------------------------------------------------------------

        [Fact]
        public void ConflictSkip_ExistingTagAlarmTrendSkippedNewTagCreated()
        {
            Dictionary<string, object> existing = IoRow(
                "name", "ExistingTag", "type", "REAL", "unit", "DISK_PLC", "addr", "I1",
                "comment", "must not overwrite",
                "alarm", IoRow("kind", "digital", "desc", "must not overwrite alarm"),
                "trend", IoRow("enabled", true, "comment", "must not overwrite trend"));
            Dictionary<string, object> fresh = ValidRow("SkipNewTag");

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "conflict_policy", "skip",
                "rows", new List<object> { existing, fresh })));

            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal(0, IntOf(data, "tags_updated_count"));
            Assert.Equal(1, IntOf(data, "tags_skipped_count"));
            Assert.Equal(1, IntOf(data, "alarms_skipped_count"));
            Assert.Equal(0, IntOf(data, "alarms_created_count"));
            Assert.Equal(1, IntOf(data, "trends_skipped_count"));

            Dictionary<string, object> tag = FindTag("ExistingTag");
            Assert.Equal("existing comment", tag["comment"]);
            Assert.Equal("INT", tag["type"]);
            Assert.Single(QueryTags("SkipNewTag"));
        }

        [Fact]
        public void ConflictFail_ExistingTagCollides_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            int backupsBefore = BackupPaths().Count;
            Dictionary<string, object> existing = IoRow(
                "name", "ExistingTag", "type", "INT", "unit", "DISK_PLC", "addr", "I1",
                "alarm", IoRow("kind", "digital", "desc", "collides too"));
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "conflict_policy", "fail",
                "rows", new List<object> { ValidRow("FailNewTag"), existing }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            string detailsText = Newtonsoft.Json.JsonConvert.SerializeObject(details);
            Assert.Contains("ExistingTag", detailsText);
            AssertAllUnchanged(before);
            Assert.Equal(backupsBefore, BackupPaths().Count);
            Assert.Empty(QueryTags("FailNewTag"));
        }

        [Fact]
        public void ConflictFail_NoCollisions_Succeeds()
        {
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "conflict_policy", "fail",
                "rows", new List<object> { ValidRow("FailOkTag") })));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
        }

        [Fact]
        public void ConflictUpsert_UpdatesExistingTagAlarmTrend()
        {
            Dictionary<string, object> existing = IoRow(
                "name", "ExistingTag", "type", "REAL", "unit", "DISK_PLC", "addr", "I1",
                "comment", "updated comment", "eng_units", "bar",
                "alarm", IoRow("kind", "digital", "desc", "updated alarm desc", "category", "2"),
                "trend", IoRow("enabled", true, "sample_period", "00:00:15", "comment", "updated trend"));

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "conflict_policy", "upsert",
                "rows", new List<object> { existing })));

            Assert.Equal(0, IntOf(data, "tags_created_count"));
            Assert.Equal(1, IntOf(data, "tags_updated_count"));
            Assert.Equal(1, IntOf(data, "alarms_updated_count"));
            Assert.Equal(1, IntOf(data, "trends_updated_count"));

            Dictionary<string, object> tag = FindTag("ExistingTag");
            Assert.Equal("REAL", tag["type"]);
            Assert.Equal("updated comment", tag["comment"]);
            Assert.Equal("bar", tag["eng_units"]);

            Dictionary<string, object> alarm = Assert.Single(ListAlarms("ExistingTag"));
            Assert.Equal("updated alarm desc", alarm["description"]);
            Assert.Equal("2", alarm["category"]);

            Dictionary<string, object> trend = Assert.Single(ListTrends("ExistingTag"));
            Assert.Equal("00:00:15", trend["sample_period"]);
            Assert.Equal("updated trend", trend["comment"]);
        }

        [Fact]
        public void ConflictPolicy_InvalidValue_ValidationFailed()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "conflict_policy", "merge",
                "rows", new List<object> { ValidRow("BadPolicyTag") }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        // --------------------------------------------------------------
        // All-or-nothing strict validation
        // --------------------------------------------------------------

        [Fact]
        public void AllOrNothing_BadRowTwoBadUnit_ZeroWritesAllTables()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            int backupsBefore = BackupPaths().Count;
            Dictionary<string, object> bad = ValidRow("BadUnitTag");
            bad["unit"] = "NoSuchDevice";
            bad["alarm"] = IoRow("kind", "digital", "category", "1");
            bad["trend"] = IoRow("enabled", true);

            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { ValidRow("GoodRowOne"), bad }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
            Assert.Equal(backupsBefore, BackupPaths().Count);
            Assert.Empty(QueryTags("GoodRowOne"));
        }

        [Fact]
        public void IntraBatch_DuplicateTagName_RejectedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { ValidRow("DupBatchTag"), ValidRow("dupbatchtag") }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void IntraBatch_DuplicateClusterUnitAddr_RejectedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> a = ValidRow("AddrTagA");
            Dictionary<string, object> b = ValidRow("AddrTagB");
            b["addr"] = a["addr"];
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { a, b }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
            Assert.Empty(QueryTags("AddrTagA"));
        }

        [Fact]
        public void DuplicateUnitAddrAgainstExistingTag_Rejected()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> row = ValidRow("ClashWithExisting");
            row["addr"] = "I1"; // ExistingTag already uses DISK_PLC/I1 in Cluster1
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { row }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void BadTypeMissingAddrAndBadClusterCategory_RejectedIndividually()
        {
            // Bad type.
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> badType = ValidRow("BadTypeTag");
            badType["type"] = "FLOAT";
            ToolResult r1 = Call(Args("project_name", MainProject, "rows", new List<object> { badType }));
            Assert.False(r1.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, r1.Error.Code);
            AssertAllUnchanged(before);

            // Missing addr.
            Dictionary<string, object> noAddr = ValidRow("NoAddrTag");
            noAddr.Remove("addr");
            ToolResult r2 = Call(Args("project_name", MainProject, "rows", new List<object> { noAddr }));
            Assert.False(r2.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, r2.Error.Code);
            AssertAllUnchanged(before);

            // Bad cluster.
            Dictionary<string, object> badCluster = ValidRow("BadClusterTag");
            badCluster["cluster"] = "NoSuchCluster";
            ToolResult r3 = Call(Args("project_name", MainProject, "rows", new List<object> { badCluster }));
            Assert.False(r3.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, r3.Error.Code);
            AssertAllUnchanged(before);

            // Bad alarm category.
            Dictionary<string, object> badCat = ValidRow("BadCatTag");
            badCat["alarm"] = IoRow("kind", "digital", "category", "NOPE");
            ToolResult r4 = Call(Args("project_name", MainProject, "rows", new List<object> { badCat }));
            Assert.False(r4.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, r4.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void AnalogThresholdsUnorderedAndNonNumeric_Rejected()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> unordered = ValidRow("UnorderedTag");
            unordered["alarm"] = IoRow("kind", "analog", "low", "50", "high", "10");
            ToolResult r1 = Call(Args("project_name", MainProject, "rows", new List<object> { unordered }));
            Assert.False(r1.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, r1.Error.Code);
            AssertAllUnchanged(before);

            Dictionary<string, object> nonNumeric = ValidRow("NonNumericTag");
            nonNumeric["alarm"] = IoRow("kind", "analog", "high", "abc");
            ToolResult r2 = Call(Args("project_name", MainProject, "rows", new List<object> { nonNumeric }));
            Assert.False(r2.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, r2.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void BadAlarmKind_Rejected()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> row = ValidRow("BadKindTag");
            row["alarm"] = IoRow("kind", "advanced");
            ToolResult result = Call(Args("project_name", MainProject, "rows", new List<object> { row }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        // --------------------------------------------------------------
        // Cluster defaulting
        // --------------------------------------------------------------

        [Fact]
        public void DefaultClusterArg_UsedWhenRowOmitsCluster()
        {
            Dictionary<string, object> row = IoRow(
                "name", "DefaultClusterTag", "type", "INT", "unit", "DISK_PLC", "addr", "I700");
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "default_cluster", "Cluster1",
                "rows", new List<object> { row })));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal("Cluster1", FindTag("DefaultClusterTag")["cluster"]);
        }

        [Fact]
        public void DefaultClusterArg_BadCluster_ValidationFailed()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> row = IoRow(
                "name", "BadDefaultClusterTag", "type", "INT", "unit", "DISK_PLC", "addr", "I701");
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "default_cluster", "NoSuchCluster",
                "rows", new List<object> { row }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        // --------------------------------------------------------------
        // Trend disabled / alarm absent
        // --------------------------------------------------------------

        [Fact]
        public void TrendObjectEnabledFalse_NoTrendCreated()
        {
            Dictionary<string, object> row = ValidRow("NoTrendTag");
            row["trend"] = IoRow("enabled", false, "sample_period", "00:00:05");
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { row })));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal(0, IntOf(data, "trends_created_count"));
            Assert.Equal(0, IntOf(data, "alarms_created_count"));
            Assert.Empty(ListTrends("NoTrendTag"));
        }

        // --------------------------------------------------------------
        // Guards: System / Studio / Runtime / unknown project
        // --------------------------------------------------------------

        [Fact]
        public void LiveWrite_SystemProjectRefused()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", "System",
                "rows", new List<object> { ValidRow("SystemBlockedTag") }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            AssertAllUnchanged(before);

            ToolResult suffixed = Call(Args(
                "project_name", "Custom_Include",
                "rows", new List<object> { ValidRow("SystemBlockedTag") }));
            Assert.False(suffixed.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, suffixed.Error.Code);
        }

        [Fact]
        public void LiveWrite_StudioRunningRefused_ZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            _host.StudioRunning = true;
            try
            {
                ToolResult result = Call(Args(
                    "project_name", MainProject,
                    "rows", new List<object> { ValidRow("StudioBlockedTag") }));
                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
                AssertAllUnchanged(before);
            }
            finally
            {
                _host.StudioRunning = false;
            }
        }

        [Fact]
        public void LiveWrite_RuntimeRunningRefused_ZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            _host.RuntimeRunning = true;
            try
            {
                ToolResult result = Call(Args(
                    "project_name", MainProject,
                    "rows", new List<object> { ValidRow("RuntimeBlockedTag") }));
                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
                AssertAllUnchanged(before);
            }
            finally
            {
                _host.RuntimeRunning = false;
            }
        }

        [Fact]
        public void UnknownProject_NotFound()
        {
            ToolResult result = Call(Args(
                "project_name", "NoSuchProject",
                "rows", new List<object> { ValidRow("NowhereTag") }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        // --------------------------------------------------------------
        // Schema / dispatch / composition
        // --------------------------------------------------------------

        [Fact]
        public void ToolSchema_ListsImportIoListWithExpectedPropertiesAndRequiredProject()
        {
            ToolDefinition definition = ImportIoListTool.CreateDefinition();
            Assert.Equal("import_io_list", definition.Name);
            Assert.Contains("import_io_list", definition.Description);
            Dictionary<string, object> schema = Assert.IsType<Dictionary<string, object>>(definition.InputSchema);
            Dictionary<string, object> properties =
                Assert.IsType<Dictionary<string, object>>(schema["properties"]);
            Assert.Contains("project_name", properties.Keys);
            Assert.Contains("rows", properties.Keys);
            Assert.Contains("csv_content", properties.Keys);
            Assert.Contains("file_path", properties.Keys);
            Assert.Contains("dry_run", properties.Keys);
            Assert.Contains("conflict_policy", properties.Keys);
            Assert.Contains("default_cluster", properties.Keys);
            List<object> required = Assert.IsType<List<object>>(schema["required"]);
            Assert.Contains("project_name", required.Select(r => Convert.ToString(r)).ToList());
        }

        [Fact]
        public void ProductionComposition_RegistersImportIoListWithToolCount56()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(65, registry.Definitions.Count);
            Assert.Contains(registry.Definitions, d => d.Name == "import_io_list");
        }

        [Fact]
        public void AlarmClusterAndEquipOverridesAreValidatedBeforeAnyWrite()
        {
            byte[] varBefore = File.ReadAllBytes(ProjectFile(MainProject, "variable.DBF"));
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object>
                {
                    new Dictionary<string, object>
                    {
                        { "name", "Tag_BadAlmCluster" },
                        { "type", "DIGITAL" },
                        { "unit", "ModDev1" },
                        { "addr", "00099" },
                        { "cluster", "Cluster1" },
                        {
                            "alarm", new Dictionary<string, object>
                            {
                                { "kind", "digital" },
                                { "cluster", "NoSuchCluster" },
                                { "equip", "NoSuchEquip" }
                            }
                        }
                    }
                }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(varBefore, File.ReadAllBytes(ProjectFile(MainProject, "variable.DBF")));
        }
    }
}
