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
    /// End-to-end tests for the V2 alarm tools (<c>list_alarm_categories</c>,
    /// <c>upsert_alarm_categories</c>, <c>list_alarms</c>,
    /// <c>bulk_upsert_alarms</c>, <c>delete_alarms</c>) through the dispatch
    /// boundary against temp copies of the captured minimal-project fixture
    /// (full Example digalm/anaalm/advalm/category tables), with a
    /// Main -&gt; Include chain. All three subtypes are writable (#21:
    /// analog/advanced writes landed on the #20 digital pipeline). The real
    /// install is never written to; every mutation happens on temp copies.
    /// </summary>
    public sealed class AlarmToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public AlarmToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpAlarmTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildSmallProjects();

            // Stale index placeholders: successful writes must remove them.
            File.WriteAllBytes(ProjectFile(MainProject, "digalm.NDX"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(ProjectFile(MainProject, "category.NDX"), new byte[] { 1, 2, 3 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);

            _registry = new ToolRegistry();
            _registry.Register(ListAlarmCategoriesTool.CreateDefinition());
            _registry.Register(UpsertAlarmCategoriesTool.CreateDefinition());
            _registry.Register(ListAlarmsTool.CreateDefinition());
            _registry.Register(BulkUpsertAlarmsTool.CreateDefinition());
            _registry.Register(DeleteAlarmsTool.CreateDefinition());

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
        // Small fixture projects (captured headers, crafted live rows)
        // --------------------------------------------------------------

        private void BuildSmallProjects()
        {
            string fixture = LocateFixtureDirectory();

            // MainProj: captured Cluster1, small crafted equip/variable/
            // category/digalm/anaalm/advalm tables, includes IncludeProj.
            string mainDir = ProjectDir(MainProject);
            CopyCapturedTables(mainDir, fixture);
            RewriteTable(mainDir, "equip.DBF",
                Row(Tuple.Create("NAME", "Plant.Area"), Tuple.Create("CLUSTER", "Cluster1")),
                Row(Tuple.Create("NAME", "Plant.Bottler.Filler"), Tuple.Create("CLUSTER", "Cluster1")));
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"),
                VarRow("Tank_Level", "REAL", "CICODE", "", "", "", "Level", "Tank level"),
                VarRow("Tag_A", "INT", "DISK_PLC", "I1", "Cluster1", "", "", ""),
                // Backslash-qualified shipped-style Variable Tag name (#21 plain-token cases).
                VarRow("Line1\\MMXU1\\TotW", "REAL", "CICODE", "", "", "", "", "qualified power"));
            RewriteTable(mainDir, "category.DBF",
                Row(Tuple.Create("CATEGORY", "1"), Tuple.Create("PRIORITY", "5"),
                    Tuple.Create("LOGDEVICE", "AlarmDisk"), Tuple.Create("DSPFMT", "{TAG} fmt"),
                    Tuple.Create("SUMDSPFMT", "{TAG} sum"), Tuple.Create("SUMDEVICE", "SummaryDisk"),
                    Tuple.Create("COMMENT", "Alarm Category 1"), Tuple.Create("ACKON_COL", "AckOn1"),
                    Tuple.Create("LOG_ON", "TRUE"), Tuple.Create("SHOW_ALM", "TRUE")),
                Row(Tuple.Create("CATEGORY", "2"), Tuple.Create("LOGDEVICE", "AlarmDisk"),
                    Tuple.Create("COMMENT", "Alarm Category 2")),
                Row(Tuple.Create("CATEGORY", "MAINC_AT"), Tuple.Create("COMMENT", "Main only category")));
            RewriteTable(mainDir, "digalm.DBF",
                DigRow("DigMain1", "Main Digital One", "FAULT", "Pump01_Run", "", "1", "Cluster1",
                    "Plant.Bottler.Filler", "Fault", "", "", "main digital one"),
                DigRow("DupAlarm", "Dup Display", "", "Pump01_Run", "", "1", "Cluster1",
                    "", "", "", "", "main dup"),
                DigRow("ClashAlarm", "Clash Digital", "", "Tank_Level", "", "1", "Cluster1",
                    "", "", "", "", "digital clash"),
                DigRow("DeleteMeAlarm", "Delete Me", "", "Tag_A", "", "2", "Cluster1",
                    "", "", "", "", "delete me"));
            RewriteTable(mainDir, "anaalm.DBF",
                AnaRow("AnaMain1", "Main Analog", "Tank_Level", "1", "Cluster1",
                    "Plant.Area", "Level", "main analog"),
                AnaRow("ClashAlarm", "Clash Analog", "Tank_Level", "1", "Cluster1",
                    "", "", "analog clash"));
            RewriteTable(mainDir, "advalm.DBF",
                Row(Tuple.Create("TAG", "AdvMain1"), Tuple.Create("NAME", "Main Advanced"),
                    Tuple.Create("DESC", ""), Tuple.Create("EXPR", "SPCAlarms(\"Feed_SPC\", XFreak)"),
                    Tuple.Create("CATEGORY", ""), Tuple.Create("CLUSTER", "Cluster1"),
                    Tuple.Create("COMMENT", "main advanced")));
            WriteIncludeDbf(mainDir, IncludeProject);

            // IncludeProj: chain-only references (IncludeCluster / INC_CAT /
            // IncEquip.Area / IncTag live ONLY here), no outgoing includes.
            string includeDir = ProjectDir(IncludeProject);
            CopyCapturedTables(includeDir, fixture);
            RewriteTable(includeDir, "cluster.DBF",
                Row(Tuple.Create("NAME", "IncludeCluster")));
            RewriteTable(includeDir, "equip.DBF",
                Row(Tuple.Create("NAME", "IncEquip.Area"), Tuple.Create("CLUSTER", "IncludeCluster"),
                    Tuple.Create("COMMENT", "include equipment")));
            RewriteTable(includeDir, "variable.DBF",
                VarRow("IncTag", "DIGITAL", "IncDevice", "D9", "IncludeCluster", "IncEquip.Area", "", "include tag"),
                VarRow("Pump01_Run", "DIGITAL", "IncDevice", "D10", "IncludeCluster", "IncEquip.Area", "", "include pump"));
            RewriteTable(includeDir, "category.DBF",
                Row(Tuple.Create("CATEGORY", "1"), Tuple.Create("LOGDEVICE", "IncDisk"),
                    Tuple.Create("COMMENT", "Include category 1")),
                Row(Tuple.Create("CATEGORY", "INC_CAT"), Tuple.Create("LOGDEVICE", "IncDisk"),
                    Tuple.Create("COMMENT", "Include only category")),
                Row(Tuple.Create("CATEGORY", "3"), Tuple.Create("LOGDEVICE", "IncDisk"),
                    Tuple.Create("COMMENT", "Include category 3")));
            RewriteTable(includeDir, "digalm.DBF",
                DigRow("DupAlarm", "Dup Display Include", "", "IncTag", "", "INC_CAT", "IncludeCluster",
                    "IncEquip.Area", "", "", "", "include dup"),
                DigRow("IncludeOnlyAlarm", "Include Only", "", "IncTag", "", "INC_CAT", "IncludeCluster",
                    "IncEquip.Area", "", "", "", "include only"));
            RewriteTable(includeDir, "anaalm.DBF",
                AnaRow("IncAnalogAlarm", "Include Analog", "IncTag", "INC_CAT", "IncludeCluster",
                    "IncEquip.Area", "", "include analog"));
            RewriteTable(includeDir, "advalm.DBF");
            WriteIncludeDbf(includeDir);
        }

        private static void CopyCapturedTables(string projectDirectory, string fixtureDirectory)
        {
            Directory.CreateDirectory(projectDirectory);
            foreach (string fileName in new[]
            {
                "cluster.DBF", "equip.DBF", "variable.DBF", "digalm.DBF",
                "anaalm.DBF", "advalm.DBF", "category.DBF"
            })
            {
                File.Copy(Path.Combine(fixtureDirectory, fileName), Path.Combine(projectDirectory, fileName));
            }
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
            string name, string type, string unit, string address, string cluster,
            string equip, string item, string comment)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("TYPE", type), Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", address), Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item), Tuple.Create("COMMENT", comment));
        }

        private static Dictionary<string, string> DigRow(
            string tag, string name, string desc, string varA, string varB, string category,
            string cluster, string equip, string item, string area, string delay, string comment)
        {
            return Row(
                Tuple.Create("TAG", tag), Tuple.Create("NAME", name), Tuple.Create("DESC", desc),
                Tuple.Create("VAR_A", varA), Tuple.Create("VAR_B", varB), Tuple.Create("CATEGORY", category),
                Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip), Tuple.Create("ITEM", item),
                Tuple.Create("AREA", area), Tuple.Create("DELAY", delay), Tuple.Create("COMMENT", comment));
        }

        private static Dictionary<string, string> AnaRow(
            string tag, string name, string var, string category, string cluster,
            string equip, string item, string comment)
        {
            return Row(
                Tuple.Create("TAG", tag), Tuple.Create("NAME", name), Tuple.Create("VAR", var),
                Tuple.Create("CATEGORY", category), Tuple.Create("CLUSTER", cluster),
                Tuple.Create("EQUIP", equip), Tuple.Create("ITEM", item), Tuple.Create("COMMENT", comment));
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

        private byte[] MainDigalmBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "digalm.DBF"));
        }

        private byte[] MainCategoryBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "category.DBF"));
        }

        private byte[] MainAnaalmBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "anaalm.DBF"));
        }

        private byte[] MainAdvalmBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "advalm.DBF"));
        }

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

        private static List<Dictionary<string, object>> IssuesOf(Dictionary<string, object> details)
        {
            List<Dictionary<string, object>> issues = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(details["issues"]))
            {
                issues.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return issues;
        }

        private static List<Dictionary<string, object>> RowsOf(Dictionary<string, object> data, string key)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data[key]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static List<string> NamesOf(List<Dictionary<string, object>> rows)
        {
            return rows.Select(r => Convert.ToString(r["name"])).ToList();
        }

        private Dictionary<string, object> FindAlarm(string name, string type = null)
        {
            List<Dictionary<string, object>> rows = ListAlarms(Args("name_pattern", name));
            return Assert.Single(rows, r =>
                string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase)
                && (type == null || string.Equals(Convert.ToString(r["type"]), type, StringComparison.OrdinalIgnoreCase)));
        }

        private ToolResult ListAlarmsResult(Dictionary<string, object> extra = null, string projectName = MainProject)
        {
            Dictionary<string, object> args = Args("project_name", projectName);
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("list_alarms", args);
        }

        private List<Dictionary<string, object>> ListAlarms(Dictionary<string, object> extra = null)
        {
            return RowsOf(DataOf(ListAlarmsResult(extra)), "alarms");
        }

        private ToolResult ListCategoriesResult(Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> args = Args("project_name", MainProject);
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("list_alarm_categories", args);
        }

        private List<Dictionary<string, object>> ListCategories(Dictionary<string, object> extra = null)
        {
            return RowsOf(DataOf(ListCategoriesResult(extra)), "categories");
        }

        private static Dictionary<string, object> DomainAlarm(params object[] nameValues)
        {
            return Args(nameValues);
        }

        private static Dictionary<string, object> ValidDigital(string name)
        {
            return DomainAlarm(
                "name", name, "type", "digital", "display_name", "Display " + name,
                "var_a", "Pump01_Run", "category", "1", "cluster", "Cluster1",
                "equipment", "Plant.Bottler.Filler", "item", "Fault", "comment", "valid");
        }

        private static Dictionary<string, object> ValidAnalog(string name)
        {
            return DomainAlarm(
                "name", name, "type", "analog", "display_name", "Display " + name,
                "var", "Tank_Level", "setpoint", 50.5, "high_high", "95", "high", "80",
                "low", "15", "low_low", 1, "deviation", "0", "rate", "", "deadband", "2",
                "format", "#.##EU", "hh_delay", "00:00:10", "h_delay", 5,
                "l_delay", "", "ll_delay", "", "dev_delay", "",
                "category", "1", "cluster", "Cluster1", "equipment", "Plant.Area",
                "item", "Level", "area", "Area1", "comment", "valid analog", "sequence", "10");
        }

        private static Dictionary<string, object> ValidAdvanced(string name)
        {
            return DomainAlarm(
                "name", name, "type", "advanced", "display_name", "Display " + name,
                "description", "advanced desc", "expr", "SPCAlarms(\"Feed_SPC\", XFreak)",
                "category", "1", "cluster", "Cluster1", "equipment", "Plant.Area",
                "item", "Level", "area", "", "comment", "valid advanced",
                "sequence", "10", "delay", 3);
        }

        private ToolResult Bulk(params Dictionary<string, object>[] alarms)
        {
            return BulkFor(MainProject, alarms);
        }

        private ToolResult BulkFor(string projectName, params Dictionary<string, object>[] alarms)
        {
            List<object> alarmList = alarms.Select(a => (object)a).ToList();
            return Call("bulk_upsert_alarms", Args("project_name", projectName, "alarms", alarmList));
        }

        private ToolResult UpsertCategories(params Dictionary<string, object>[] categories)
        {
            return UpsertCategoriesFor(MainProject, categories);
        }

        private ToolResult UpsertCategoriesFor(string projectName, params Dictionary<string, object>[] categories)
        {
            List<object> categoryList = categories.Select(c => (object)c).ToList();
            return Call("upsert_alarm_categories", Args("project_name", projectName, "categories", categoryList));
        }

        private ToolResult Delete(params string[] names)
        {
            List<object> nameList = names.Select(n => (object)n).ToList();
            return Call("delete_alarms", Args("project_name", MainProject, "names", nameList));
        }

        private byte[] _expectedDigalm;
        private byte[] _expectedCategory;
        private byte[] _expectedAnaalm;
        private byte[] _expectedAdvalm;

        private byte[] SnapshotDigalm()
        {
            _expectedDigalm = MainDigalmBytes();
            return _expectedDigalm;
        }

        private byte[] SnapshotCategory()
        {
            _expectedCategory = MainCategoryBytes();
            return _expectedCategory;
        }

        private byte[] SnapshotAnaalm()
        {
            _expectedAnaalm = MainAnaalmBytes();
            return _expectedAnaalm;
        }

        private byte[] SnapshotAdvalm()
        {
            _expectedAdvalm = MainAdvalmBytes();
            return _expectedAdvalm;
        }

        private void SnapshotAllAlarmTables()
        {
            SnapshotDigalm();
            SnapshotAnaalm();
            SnapshotAdvalm();
        }

        private void AssertAllAlarmBytesUnchanged()
        {
            Assert.Equal(_expectedDigalm, MainDigalmBytes());
            Assert.Equal(_expectedAnaalm, MainAnaalmBytes());
            Assert.Equal(_expectedAdvalm, MainAdvalmBytes());
        }

        private void AssertAnaalmFails(ToolResult result, ToolErrorCode expectedCode, Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            Assert.Equal(_expectedAnaalm, MainAnaalmBytes());
            if (checkDetails != null)
            {
                checkDetails(ErrorDetailsOf(result));
            }
        }

        private void AssertAdvalmFails(ToolResult result, ToolErrorCode expectedCode, Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            Assert.Equal(_expectedAdvalm, MainAdvalmBytes());
            if (checkDetails != null)
            {
                checkDetails(ErrorDetailsOf(result));
            }
        }

        private void AssertDigalmFails(ToolResult result, ToolErrorCode expectedCode, Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            Assert.Equal(_expectedDigalm, MainDigalmBytes());
            if (checkDetails != null)
            {
                checkDetails(ErrorDetailsOf(result));
            }
        }

        private void AssertCategoryFails(ToolResult result, ToolErrorCode expectedCode, Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            Assert.Equal(_expectedCategory, MainCategoryBytes());
            if (checkDetails != null)
            {
                checkDetails(ErrorDetailsOf(result));
            }
        }

        private static List<Dictionary<string, object>> DuplicatesOf(Dictionary<string, object> details)
        {
            return Assert.IsType<List<object>>(details["duplicates"])
                .Cast<Dictionary<string, object>>().ToList();
        }

        // --------------------------------------------------------------
        // Fixture capture evidence
        // --------------------------------------------------------------

        [Fact]
        public void Fixture_FullAlarmTables_CapturedCountsIdentityAndWidths()
        {
            string fixture = LocateFixtureDirectory();

            DbfTableFile digalm = DbfTableFile.ReadFromFile(Path.Combine(fixture, "digalm.DBF"));
            List<DbfRecord> liveDig = digalm.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(75, liveDig.Count);
            Assert.Equal(75, liveDig.Select(r => Convert.ToString(r.Values["TAG"]).Trim().ToUpperInvariant()).Distinct().Count());
            Assert.Equal(63, liveDig.Select(r => Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()).Distinct().Count());
            Assert.Equal(79, digalm.FindField("TAG").Width);
            Assert.Equal(79, digalm.FindField("NAME").Width);
            Assert.Equal(254, digalm.FindField("VAR_A").Width);
            Assert.Equal(254, digalm.FindField("VAR_B").Width);
            Assert.Equal(16, digalm.FindField("CATEGORY").Width);
            Assert.Equal(16, digalm.FindField("CLUSTER").Width);
            Assert.Equal(16, digalm.FindField("DELAY").Width);
            Assert.Equal(254, digalm.FindField("EQUIP").Width);
            Assert.Equal(63, digalm.FindField("ITEM").Width);

            DbfTableFile anaalm = DbfTableFile.ReadFromFile(Path.Combine(fixture, "anaalm.DBF"));
            List<DbfRecord> liveAna = anaalm.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(56, liveAna.Count);
            Assert.Equal(56, liveAna.Select(r => Convert.ToString(r.Values["TAG"]).Trim().ToUpperInvariant()).Distinct().Count());
            Assert.Equal(79, anaalm.FindField("TAG").Width);
            Assert.Equal(254, anaalm.FindField("VAR").Width);
            Assert.Equal(254, anaalm.FindField("SETPOINT").Width);
            Assert.Equal(11, anaalm.FindField("HIGHHIGH").Width);
            Assert.Equal(11, anaalm.FindField("HIGH").Width);
            Assert.Equal(10, anaalm.FindField("DEVIATION").Width);
            Assert.Equal(11, anaalm.FindField("FORMAT").Width);
            Assert.Equal(16, anaalm.FindField("HHDELAY").Width);
            Assert.Equal(16, anaalm.FindField("SEQUENCE").Width);
            Assert.Equal(254, anaalm.FindField("EQUIP").Width);

            DbfTableFile advalm = DbfTableFile.ReadFromFile(Path.Combine(fixture, "advalm.DBF"));
            List<DbfRecord> liveAdv = advalm.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(38, liveAdv.Count);
            Assert.Equal(38, liveAdv.Select(r => Convert.ToString(r.Values["TAG"]).Trim().ToUpperInvariant()).Distinct().Count());
            Assert.Equal(79, advalm.FindField("TAG").Width);
            Assert.Equal(254, advalm.FindField("DESC").Width);
            Assert.Equal(254, advalm.FindField("EXPR").Width);
            Assert.Equal(16, advalm.FindField("SEQUENCE").Width);
            Assert.Equal(16, advalm.FindField("DELAY").Width);
            Assert.Null(advalm.FindField("VAR"));

            HashSet<string> allTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DbfRecord record in liveDig.Concat(liveAna).Concat(liveAdv))
            {
                Assert.True(allTags.Add(Convert.ToString(record.Values["TAG"]).Trim()),
                    "Cross-table TAG duplicate in captured fixtures: " + record.Values["TAG"]);
            }

            DbfTableFile category = DbfTableFile.ReadFromFile(Path.Combine(fixture, "category.DBF"));
            List<DbfRecord> liveCat = category.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(6, liveCat.Count);
            Assert.Equal(
                new HashSet<string> { "255", "0", "1", "2", "3", "4" },
                new HashSet<string>(liveCat.Select(r => Convert.ToString(r.Values["CATEGORY"]).Trim())));
            Assert.Equal(16, category.FindField("CATEGORY").Width);
            Assert.Equal(16, category.FindField("LOGDEVICE").Width);
            Assert.Equal(254, category.FindField("DSPFMT").Width);
            Assert.Equal(254, category.FindField("SUMDSPFMT").Width);
            Assert.Equal(48, category.FindField("COMMENT").Width);
            Assert.Equal(16, category.FindField("PRIORITY").Width);
        }

        [Fact]
        public void Tools_AreRegisteredWithExpectedNames()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("list_alarm_categories", names);
            Assert.Contains("upsert_alarm_categories", names);
            Assert.Contains("list_alarms", names);
            Assert.Contains("bulk_upsert_alarms", names);
            Assert.Contains("delete_alarms", names);
        }

        // --------------------------------------------------------------
        // list_alarm_categories
        // --------------------------------------------------------------

        [Fact]
        public void ListCategories_ChainOrderSourceAnnotationAndDuplicateFlag()
        {
            Dictionary<string, object> data = DataOf(ListCategoriesResult());
            List<Dictionary<string, object>> rows = RowsOf(data, "categories");
            Assert.Equal(6, data["total_count"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(data["chain_projects"]));
            Assert.Equal(new[] { "1", "2", "MAINC_AT", "1", "3", "INC_CAT" }, NamesOf(rows));
            Assert.All(rows.Take(3), r => Assert.Equal(MainProject, r["source_project"]));
            Assert.All(rows.Skip(3), r => Assert.Equal(IncludeProject, r["source_project"]));

            List<Dictionary<string, object>> ones = rows.Where(r => Convert.ToString(r["name"]) == "1").ToList();
            Assert.Equal(2, ones.Count);
            Assert.All(ones, r => Assert.True((bool)r["duplicate_in_chain"]));
            Assert.All(rows.Where(r => Convert.ToString(r["name"]) != "1"),
                r => Assert.False((bool)r["duplicate_in_chain"]));

            Dictionary<string, object> main1 = ones[0];
            Assert.Equal("5", main1["priority"]);
            Assert.Equal("AlarmDisk", main1["log_device"]);
            Assert.Equal("{TAG} fmt", main1["display_format"]);
            Assert.Equal("{TAG} sum", main1["summary_display_format"]);
            Assert.Equal("SummaryDisk", main1["summary_device"]);
            Assert.Equal("AckOn1", main1["ack_on_color"]);
            Assert.Equal("TRUE", main1["log_on"]);
            Assert.Equal("TRUE", main1["show_alarm"]);
        }

        [Fact]
        public void ListCategories_VerbatimFixtureRow_ReturnsDomainShapedRow()
        {
            File.Copy(
                Path.Combine(LocateFixtureDirectory(), "category.DBF"),
                ProjectFile(MainProject, "category.DBF"),
                true);

            List<Dictionary<string, object>> rows = ListCategories();
            Assert.Equal(9, rows.Count); // 6 fixture rows in Main + 3 crafted in Include
            Dictionary<string, object> row = Assert.Single(rows,
                r => Convert.ToString(r["name"]) == "1" && Convert.ToString(r["source_project"]) == MainProject);
            Assert.Equal("Alarm Category 1", row["comment"]);
            Assert.Equal("AlarmDisk", row["log_device"]);
            Assert.Equal("AlmAckOn_Set1", row["ack_on_color"]);
            Assert.Equal("AlmUnAckOff_Set1", row["unack_off_color"]);
            Assert.Equal("AlmDisabled_Set1", row["disabled_color"]);
            Assert.Equal("SummaryDisk", row["summary_device"]);
            Assert.Contains("{TAG,16}", Convert.ToString(row["display_format"]));
            Assert.Equal(MainProject, row["source_project"]);
        }

        [Fact]
        public void ListCategories_PaginationAndNegativeLimit()
        {
            Dictionary<string, object> first = DataOf(ListCategoriesResult(Args("limit", 2, "offset", 0)));
            Assert.Equal(6, first["total_count"]);
            Assert.True((bool)first["truncated"]);
            Assert.Equal(new[] { "1", "2" }, NamesOf(RowsOf(first, "categories")));

            Dictionary<string, object> last = DataOf(ListCategoriesResult(Args("limit", 2, "offset", 5)));
            Assert.False((bool)last["truncated"]);
            Assert.Equal(new[] { "INC_CAT" }, NamesOf(RowsOf(last, "categories")));

            ToolResult negative = ListCategoriesResult(Args("limit", -1));
            Assert.False(negative.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, negative.Error.Code);
        }

        // --------------------------------------------------------------
        // upsert_alarm_categories
        // --------------------------------------------------------------

        [Fact]
        public void UpsertCategories_CreatePatchAndClear_PersistedAndRelisted()
        {
            byte[] before = SnapshotCategory();
            Assert.True(File.Exists(ProjectFile(MainProject, "category.NDX")));

            ToolResult result = UpsertCategories(
                DomainAlarm(
                    "name", "NEWCAT", "priority", 10, "log_device", "AlarmDisk",
                    "display_format", "{TAG} new", "comment", "brand new cat",
                    "ack_on_color", "NewAckOn", "log_on", true, "show_alarm", "TRUE"),
                DomainAlarm("name", "1", "comment", "patched cat 1", "summary_device", ""));

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "NEWCAT" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Equal(new object[] { "1" }, Assert.IsType<List<object>>(data["updated"]));
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "category.NDX")));

            List<Dictionary<string, object>> rows = ListCategories();
            Dictionary<string, object> created = Assert.Single(rows, r => Convert.ToString(r["name"]) == "NEWCAT");
            Assert.Equal("10", created["priority"]);
            Assert.Equal("AlarmDisk", created["log_device"]);
            Assert.Equal("{TAG} new", created["display_format"]);
            Assert.Equal("brand new cat", created["comment"]);
            Assert.Equal("NewAckOn", created["ack_on_color"]);
            Assert.Equal("TRUE", created["log_on"]);
            Assert.Equal(MainProject, created["source_project"]);

            Dictionary<string, object> main1 = Assert.Single(rows,
                r => Convert.ToString(r["name"]) == "1" && Convert.ToString(r["source_project"]) == MainProject);
            Assert.Equal("patched cat 1", main1["comment"]);
            Assert.Equal(string.Empty, main1["summary_device"]); // explicit clear
            Assert.Equal("AlarmDisk", main1["log_device"]); // omitted keeps existing
            Assert.Equal("5", main1["priority"]); // omitted keeps existing

            Dictionary<string, object> include1 = Assert.Single(rows,
                r => Convert.ToString(r["name"]) == "1" && Convert.ToString(r["source_project"]) == IncludeProject);
            Assert.Equal("Include category 1", include1["comment"]); // Include row untouched
        }

        [Fact]
        public void UpsertCategories_UnknownField_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotCategory();
            Dictionary<string, object> bad = DomainAlarm("name", "BadCatX", "bogus_field", "x");
            ToolResult result = UpsertCategories(DomainAlarm("name", "GoodCatX", "comment", "good"), bad);
            AssertCategoryFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "bogus_field");
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["message"]).Contains("log_device"));
            });
            Assert.DoesNotContain(ListCategories(), r => Convert.ToString(r["name"]) == "GoodCatX");
        }

        [Fact]
        public void UpsertCategories_BatchDuplicate_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotCategory();
            ToolResult result = UpsertCategories(
                DomainAlarm("name", "DupCatBatch"),
                DomainAlarm("name", "dupcatbatch"));
            AssertCategoryFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details));
                Assert.Equal("batch_duplicate", entry["kind"]);
                Assert.Equal(new object[] { 0, 1 }, Assert.IsType<List<object>>(entry["row_indexes"]));
            });
        }

        [Fact]
        public void UpsertCategories_IncludeOnlyDuplicate_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotCategory();
            ToolResult result = UpsertCategories(
                DomainAlarm("name", "GoodBeforeIncDup"),
                DomainAlarm("name", "INC_CAT"));
            AssertCategoryFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "include_duplicate");
                Assert.Equal(new object[] { IncludeProject }, Assert.IsType<List<object>>(entry["source_projects"]));
            });
        }

        [Fact]
        public void UpsertCategories_OverflowName_FailsWholeBatchWithFieldOverflowAndBytesUnchanged()
        {
            SnapshotCategory();
            ToolResult result = UpsertCategories(
                DomainAlarm("name", "GoodCatY"),
                DomainAlarm("name", new string('C', 17))); // CATEGORY width is 16
            AssertCategoryFails(result, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "name");
                Assert.Equal("CATEGORY", issue["dbf_field"]);
                Assert.Equal(16, issue["width"]);
                Assert.Equal(17, issue["byte_length"]);
                Assert.Equal(1, issue["row_index"]);
            });
        }

        // --------------------------------------------------------------
        // list_alarms
        // --------------------------------------------------------------

        [Fact]
        public void ListAlarms_ChainOrderSourceAnnotationAndDuplicateFlags()
        {
            Dictionary<string, object> data = DataOf(ListAlarmsResult());
            List<Dictionary<string, object>> rows = RowsOf(data, "alarms");
            Assert.Equal(10, data["total_count"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(data["chain_projects"]));
            Assert.Equal(
                new[]
                {
                    "AdvMain1", "AnaMain1", "ClashAlarm", "ClashAlarm", "DeleteMeAlarm",
                    "DigMain1", "DupAlarm", "DupAlarm", "IncAnalogAlarm", "IncludeOnlyAlarm"
                },
                NamesOf(rows));
            Assert.All(rows.Take(7), r => Assert.Equal(MainProject, r["source_project"]));
            Assert.All(rows.Skip(7), r => Assert.Equal(IncludeProject, r["source_project"]));
            Assert.Equal("advanced", rows[0]["type"]);
            Assert.Equal("analog", rows[1]["type"]);
            Assert.Equal("digital", rows[2]["type"]);
            Assert.Equal("analog", rows[3]["type"]);

            // DupAlarm: same TAG live in two Projects. ClashAlarm: same TAG
            // live on digital + analog rows in the same Project.
            List<Dictionary<string, object>> dups = rows
                .Where(r => string.Equals(Convert.ToString(r["name"]), "DupAlarm", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(2, dups.Count);
            Assert.All(dups, r => Assert.True((bool)r["duplicate_in_chain"]));
            List<Dictionary<string, object>> clashes = rows
                .Where(r => string.Equals(Convert.ToString(r["name"]), "ClashAlarm", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(2, clashes.Count);
            Assert.All(clashes, r => Assert.True((bool)r["duplicate_in_chain"]));
            Assert.All(rows.Where(r =>
                !string.Equals(Convert.ToString(r["name"]), "DupAlarm", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Convert.ToString(r["name"]), "ClashAlarm", StringComparison.OrdinalIgnoreCase)),
                r => Assert.False((bool)r["duplicate_in_chain"]));
        }

        [Fact]
        public void ListAlarms_CommonShapeWithSubtypeFieldsPerRow()
        {
            Dictionary<string, object> analog = FindAlarm("AnaMain1", "analog");
            Assert.Equal("Main Analog", analog["display_name"]);
            Assert.Equal("1", analog["category"]);
            Assert.Equal("Cluster1", analog["cluster"]);
            Assert.Equal(MainProject, analog["source_project"]);
            Assert.Equal("Plant.Area", analog["equipment"]);
            Assert.Equal("Tank_Level", analog["var"]);
            Assert.Equal(string.Empty, analog["setpoint"]);
            Assert.Equal(string.Empty, analog["high_high"]);
            Assert.Equal(string.Empty, analog["high"]);
            Assert.Equal(string.Empty, analog["low"]);
            Assert.Equal(string.Empty, analog["low_low"]);
            Assert.Equal(string.Empty, analog["deviation"]);
            Assert.Equal(string.Empty, analog["rate"]);
            Assert.Equal(string.Empty, analog["deadband"]);
            Assert.Equal(string.Empty, analog["format"]);
            Assert.Equal(string.Empty, analog["hh_delay"]);
            Assert.Equal(string.Empty, analog["h_delay"]);
            Assert.Equal(string.Empty, analog["l_delay"]);
            Assert.Equal(string.Empty, analog["ll_delay"]);
            Assert.Equal(string.Empty, analog["dev_delay"]);
            Assert.Equal(string.Empty, analog["sequence"]);
            Assert.False(analog.ContainsKey("var_a"));
            Assert.False(analog.ContainsKey("var_b"));
            Assert.False(analog.ContainsKey("delay"));
            Assert.False(analog.ContainsKey("description"));
            Assert.False(analog.ContainsKey("expr"));

            Dictionary<string, object> advanced = FindAlarm("AdvMain1", "advanced");
            Assert.Equal("Main Advanced", advanced["display_name"]);
            Assert.Equal(string.Empty, advanced["category"]);
            Assert.Equal(MainProject, advanced["source_project"]);
            Assert.Equal(string.Empty, advanced["description"]);
            Assert.Equal("SPCAlarms(\"Feed_SPC\", XFreak)", advanced["expr"]);
            Assert.Equal(string.Empty, advanced["sequence"]);
            Assert.Equal(string.Empty, advanced["delay"]);
            Assert.False(advanced.ContainsKey("var_a"));
            Assert.False(advanced.ContainsKey("var"));

            Dictionary<string, object> digital = FindAlarm("DigMain1", "digital");
            Assert.Equal("Main Digital One", digital["display_name"]);
            Assert.Equal("Pump01_Run", digital["var_a"]);
            Assert.Equal(string.Empty, digital["var_b"]);
            Assert.Equal(string.Empty, digital["delay"]);
            Assert.Equal("FAULT", digital["description"]);
            Assert.Equal("Fault", digital["item"]);
        }

        [Fact]
        public void ListAlarms_Filters_TypeCategoryClusterEquipmentNamePattern()
        {
            Assert.Equal(
                new[] { "ClashAlarm", "DeleteMeAlarm", "DigMain1", "DupAlarm", "DupAlarm", "IncludeOnlyAlarm" },
                NamesOf(ListAlarms(Args("type", "DIGITAL"))));
            Assert.Equal(
                new[] { "AnaMain1", "ClashAlarm", "IncAnalogAlarm" },
                NamesOf(ListAlarms(Args("type", "analog"))));
            Assert.Equal(
                new[] { "AdvMain1" },
                NamesOf(ListAlarms(Args("type", "Advanced"))));

            Assert.Equal(
                new[] { "DupAlarm", "IncAnalogAlarm", "IncludeOnlyAlarm" },
                NamesOf(ListAlarms(Args("category", "inc_cat"))));
            Assert.Equal(7, ListAlarms(Args("cluster", "cluster1")).Count);
            Assert.Equal(
                new[] { "DupAlarm", "IncAnalogAlarm", "IncludeOnlyAlarm" },
                NamesOf(ListAlarms(Args("equipment", "incequip.area"))));
            Assert.Equal(
                new[] { "DigMain1" },
                NamesOf(ListAlarms(Args("equipment", "plant.bottler.filler"))));

            // No wildcard: substring; with wildcards: anchored whole-name.
            Assert.Equal(2, ListAlarms(Args("name_pattern", "dup")).Count);
            Assert.Equal(2, ListAlarms(Args("name_pattern", "Clash*")).Count);
            Assert.Equal(
                new[] { "ClashAlarm", "ClashAlarm" },
                NamesOf(ListAlarms(Args("type", "digital", "name_pattern", "Clash*")).Skip(0).Take(1).ToList()
                    .Concat(ListAlarms(Args("type", "analog", "name_pattern", "Clash*"))).ToList()));
        }

        [Fact]
        public void ListAlarms_InvalidTypeFilter_FailsValidation()
        {
            ToolResult result = ListAlarmsResult(Args("type", "bogus"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(result)), i => Convert.ToString(i["field"]) == "type");
        }

        [Fact]
        public void ListAlarms_Pagination_TotalTruncatedAndLimitClamp()
        {
            Dictionary<string, object> first = DataOf(ListAlarmsResult(Args("limit", 3, "offset", 0)));
            Assert.Equal(10, first["total_count"]);
            Assert.True((bool)first["truncated"]);
            Assert.Equal(new[] { "AdvMain1", "AnaMain1", "ClashAlarm" }, NamesOf(RowsOf(first, "alarms")));

            Dictionary<string, object> last = DataOf(ListAlarmsResult(Args("limit", 3, "offset", 8)));
            Assert.False((bool)last["truncated"]);
            Assert.Equal(new[] { "IncAnalogAlarm", "IncludeOnlyAlarm" }, NamesOf(RowsOf(last, "alarms")));

            Dictionary<string, object> clamped = DataOf(ListAlarmsResult(Args("limit", 99999)));
            Assert.Equal(5000, clamped["limit"]);
            Assert.Equal(10, RowsOf(clamped, "alarms").Count);

            ToolResult negative = ListAlarmsResult(Args("offset", -1));
            Assert.False(negative.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, negative.Error.Code);
        }

        [Fact]
        public void ListAlarms_VerbatimFixtureDigalmRows_ListWithCommonShape()
        {
            File.Copy(
                Path.Combine(LocateFixtureDirectory(), "digalm.DBF"),
                ProjectFile(MainProject, "digalm.DBF"),
                true);

            List<Dictionary<string, object>> rows = ListAlarms(Args("type", "digital", "limit", 5000));
            // 75 captured fixture rows in Main + 2 crafted include rows.
            Assert.Equal(77, rows.Count);
            Dictionary<string, object> row = Assert.Single(rows,
                r => Convert.ToString(r["name"]) == "Mixer_Agitator_MAN");
            Assert.Equal("Mixer Agitator", row["display_name"]);
            Assert.Equal("Mixer_Agitator_MAN", row["var_a"]);
            Assert.Equal("_CAT_EVENT", row["category"]);
            Assert.Equal(MainProject, row["source_project"]);
        }

        // --------------------------------------------------------------
        // bulk_upsert_alarms: success paths (digital; analog/advanced in the #21 block below)
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_CreatePatchClearAndOwnPlusIncludePatch_PersistedAndRelisted()
        {
            byte[] before = SnapshotDigalm();
            Assert.True(File.Exists(ProjectFile(MainProject, "digalm.NDX")));

            ToolResult result = Bulk(
                DomainAlarm(
                    "name", "NewDigAlarm", "type", "digital",
                    "display_name", "Main Digital One", // duplicate display name: allowed
                    "description", "DESCNEW", "var_a", "Pump01_Run", "var_b", "IncTag",
                    "category", "INC_CAT", "cluster", "IncludeCluster",
                    "equipment", "IncEquip.Area", "item", "Fault", "area", "Area1",
                    "delay", 5, "comment", "brand new"),
                DomainAlarm("name", "DigMain1", "comment", "patched main", "item", ""),
                DomainAlarm("name", "DupAlarm", "comment", "patched main dup"));

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "NewDigAlarm" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Equal(new object[] { "DigMain1", "DupAlarm" }, Assert.IsType<List<object>>(data["updated"]));
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "digalm.NDX")));

            string backupDir = Path.Combine(_backupsDirectory, MainProject);
            Assert.Single(Directory.GetFiles(backupDir, "digalm.DBF.*.bak"));

            Dictionary<string, object> created = FindAlarm("NewDigAlarm", "digital");
            Assert.Equal("Main Digital One", created["display_name"]);
            Assert.Equal("DESCNEW", created["description"]);
            Assert.Equal("Pump01_Run", created["var_a"]);
            Assert.Equal("IncTag", created["var_b"]); // resolves via Include variable.DBF
            Assert.Equal("INC_CAT", created["category"]); // resolves via Include category.DBF
            Assert.Equal("IncludeCluster", created["cluster"]); // resolves via Include cluster.DBF
            Assert.Equal("IncEquip.Area", created["equipment"]); // resolves via Include equip.DBF
            Assert.Equal("Area1", created["area"]);
            Assert.Equal("5", created["delay"]);
            Assert.Equal(MainProject, created["source_project"]);

            Dictionary<string, object> patched = FindAlarm("DigMain1", "digital");
            Assert.Equal("patched main", patched["comment"]);
            Assert.Equal(string.Empty, patched["item"]); // explicit clear
            Assert.Equal("Pump01_Run", patched["var_a"]); // omitted keeps existing

            List<Dictionary<string, object>> dups = ListAlarms(Args("name_pattern", "DupAlarm"));
            Assert.Equal(2, dups.Count);
            Assert.Equal(MainProject, dups[0]["source_project"]);
            Assert.Equal("patched main dup", dups[0]["comment"]);
            Assert.Equal(IncludeProject, dups[1]["source_project"]);
            Assert.Equal("include dup", dups[1]["comment"]); // Include row untouched
        }

        [Fact]
        public void Bulk_ExpressionVarReferences_PassWithNonBlockingWarnings()
        {
            SnapshotDigalm();
            Dictionary<string, object> alarm = ValidDigital("ExprAlarm");
            alarm["var_a"] = "Tank_Level * 2 + 1";
            // #21 refinement: a bare dotted token is now a PLAIN token and is
            // strictly checked (see Bulk_DigitalPlainTokenDottedMissing_Fails);
            // operators/spaces keep a value expression-shaped (warning only).
            alarm["var_b"] = "Plant.Bottler.Filler.Fault * 2";
            ToolResult result = Bulk(alarm);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "ExprAlarm" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Contains(result.Warnings, w => w.StartsWith("unresolved_reference", StringComparison.Ordinal) && w.Contains("'var_a'"));
            Assert.Contains(result.Warnings, w => w.StartsWith("unresolved_reference", StringComparison.Ordinal) && w.Contains("'var_b'"));

            Dictionary<string, object> row = FindAlarm("ExprAlarm", "digital");
            Assert.Equal("Tank_Level * 2 + 1", row["var_a"]);
            Assert.Equal("Plant.Bottler.Filler.Fault * 2", row["var_b"]);
        }

        [Fact]
        public void Bulk_ResurrectAfterLogicalDelete_TakesCreatePath()
        {
            DataOf(Delete("DeleteMeAlarm"));
            ToolResult result = Bulk(DomainAlarm(
                "name", "DeleteMeAlarm", "type", "digital", "display_name", "Resurrected",
                "var_a", "Tag_A", "category", "1", "cluster", "Cluster1", "comment", "resurrected"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "DeleteMeAlarm" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Empty(Assert.IsType<List<object>>(data["updated"]).Cast<object>().ToList());

            List<Dictionary<string, object>> rows = ListAlarms(
                Args("name_pattern", "DeleteMeAlarm", "include_deleted", true, "type", "digital"));
            Assert.Equal(2, rows.Count);
            Assert.True((bool)rows[0]["deleted"]);
            Assert.False((bool)rows[1]["deleted"]);
            Assert.Equal("resurrected", rows[1]["comment"]);
        }

        [Fact]
        public void Bulk_Write_RequestsVendorIndexRebuildForDigalmAndCategory()
        {
            FakeProjectIndexRebuilder rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            DataOf(Bulk(ValidDigital("RebuildAlarm")));
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "digalm.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "TAG");

            DataOf(Bulk(ValidAnalog("RebuildAnalogAlarm")));
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "anaalm.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "TAG");

            DataOf(Bulk(ValidAdvanced("RebuildAdvancedAlarm")));
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "advalm.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "TAG");

            DataOf(UpsertCategories(DomainAlarm("name", "REBUILDCAT", "comment", "rebuild cat")));
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "category.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "CATEGORY");
        }

        // --------------------------------------------------------------
        // bulk_upsert_alarms: validation matrix (fail-all, bytes unchanged)
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_MissingCluster_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            Dictionary<string, object> bad = ValidDigital("BadClusterAlarm");
            bad["cluster"] = "NoSuchCluster";
            ToolResult result = Bulk(ValidDigital("GoodBeforeBadCluster"), bad);
            AssertDigalmFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "cluster");
                Assert.Equal("cluster", issue["referenced_table"]);
                Assert.Equal(1, issue["row_index"]);
            });
            Assert.Empty(ListAlarms(Args("name_pattern", "GoodBeforeBadCluster")));
        }

        [Fact]
        public void Bulk_MissingCategory_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            Dictionary<string, object> bad = ValidDigital("BadCategoryAlarm");
            bad["category"] = "NO_CAT";
            ToolResult result = Bulk(ValidDigital("GoodBeforeBadCategory"), bad);
            AssertDigalmFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "category");
                Assert.Equal("alarm_category", issue["referenced_table"]);
                Dictionary<string, object> key = Assert.IsType<Dictionary<string, object>>(issue["referenced_key"]);
                Assert.Equal("NO_CAT", key["CATEGORY"]);
            });
            Assert.Empty(ListAlarms(Args("name_pattern", "GoodBeforeBadCategory")));
        }

        [Fact]
        public void Bulk_MissingEquipment_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            Dictionary<string, object> bad = ValidDigital("BadEquipAlarm");
            bad["equipment"] = "NoSuch.Equip";
            ToolResult result = Bulk(ValidDigital("GoodBeforeBadEquip"), bad);
            AssertDigalmFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "equipment");
                Assert.Equal("equipment", issue["referenced_table"]);
            });
        }

        [Fact]
        public void Bulk_PlainVarAUnresolved_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            Dictionary<string, object> bad = ValidDigital("BadVarAAlarm");
            bad["var_a"] = "NoSuchTagXYZ";
            ToolResult result = Bulk(ValidDigital("GoodBeforeBadVarA"), bad);
            AssertDigalmFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "var_a");
                Assert.Equal("variable_tags", issue["referenced_table"]);
                Assert.Contains("NoSuchTagXYZ", Convert.ToString(issue["message"]));
            });
            Assert.Empty(ListAlarms(Args("name_pattern", "GoodBeforeBadVarA")));
        }

        [Fact]
        public void Bulk_PlainVarBUnresolved_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            Dictionary<string, object> bad = ValidDigital("BadVarBAlarm");
            bad["var_b"] = "MissingTagABC";
            ToolResult result = Bulk(bad);
            AssertDigalmFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "var_b");
                Assert.Equal("variable_tags", issue["referenced_table"]);
            });
        }

        [Fact]
        public void Bulk_BatchDuplicateName_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            ToolResult result = Bulk(ValidDigital("DupBatchAlarm"), ValidDigital("dupbatchalarm"));
            AssertDigalmFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details));
                Assert.Equal("batch_duplicate", entry["kind"]);
                Assert.Equal(new object[] { 0, 1 }, Assert.IsType<List<object>>(entry["row_indexes"]));
            });
        }

        [Fact]
        public void Bulk_IncludeOnlyDuplicateDigital_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            ToolResult result = Bulk(ValidDigital("GoodBeforeIncDup"), ValidDigital("IncludeOnlyAlarm"));
            AssertDigalmFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "include_duplicate");
                Assert.Equal(new object[] { IncludeProject }, Assert.IsType<List<object>>(entry["source_projects"]));
                Assert.Contains("digital", Assert.IsType<List<object>>(entry["subtypes"]).Select(Convert.ToString).ToList());
            });
            Assert.Empty(ListAlarms(Args("name_pattern", "GoodBeforeIncDup")));
        }

        [Fact]
        public void Bulk_IncludeOnlyDuplicateAnalog_FailsAsDuplicate()
        {
            SnapshotDigalm();
            ToolResult result = Bulk(ValidDigital("IncAnalogAlarm"));
            AssertDigalmFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "include_duplicate");
                Assert.Equal(new object[] { IncludeProject }, Assert.IsType<List<object>>(entry["source_projects"]));
                Assert.Contains("analog", Assert.IsType<List<object>>(entry["subtypes"]).Select(Convert.ToString).ToList());
            });
        }

        [Fact]
        public void Bulk_CrossSubtypeOwnAnalogAndAdvanced_FailAsDuplicate()
        {
            SnapshotDigalm();
            ToolResult analogClash = Bulk(ValidDigital("AnaMain1"));
            AssertDigalmFails(analogClash, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "cross_subtype_duplicate");
                Assert.Contains("analog", Assert.IsType<List<object>>(entry["subtypes"]).Select(Convert.ToString).ToList());
            });

            SnapshotDigalm();
            ToolResult advancedClash = Bulk(ValidDigital("AdvMain1"));
            AssertDigalmFails(advancedClash, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "cross_subtype_duplicate");
                Assert.Contains("advanced", Assert.IsType<List<object>>(entry["subtypes"]).Select(Convert.ToString).ToList());
            });

            // Own digital row exists too, but the own analog row with the
            // same TAG still makes the project-wide identity ambiguous.
            SnapshotDigalm();
            ToolResult bothClash = Bulk(DomainAlarm("name", "ClashAlarm", "comment", "patch attempt"));
            AssertDigalmFails(bothClash, ToolErrorCode.Duplicate, details =>
            {
                Assert.Contains(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "cross_subtype_duplicate");
            });
        }

        [Fact]
        public void Bulk_InvalidTypeValue_FailsValidationWithClearIssue()
        {
            // #21: 'analog' is now a valid type, so a digital-shaped record
            // typed analog fails on its subtype-foreign fields instead.
            SnapshotAllAlarmTables();
            Dictionary<string, object> analog = ValidDigital("TypedAnalogAlarm");
            analog["type"] = "analog";
            ToolResult result = Bulk(analog);
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(IssuesOf(ErrorDetailsOf(result)),
                i => Convert.ToString(i["field"]) == "var_a"
                    && Convert.ToString(i["message"]).Contains("analog"));

            SnapshotDigalm();
            Dictionary<string, object> bogus = ValidDigital("TypedBogusAlarm");
            bogus["type"] = "bogus";
            ToolResult bogusResult = Bulk(bogus);
            AssertDigalmFails(bogusResult, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "type");
                Assert.Contains("not a valid alarm type", Convert.ToString(issue["message"]));
                Assert.Contains("digital, analog, advanced", Convert.ToString(issue["message"]));
            });

            SnapshotDigalm();
            Dictionary<string, object> numericType = ValidDigital("TypedNumericAlarm");
            numericType["type"] = 7;
            ToolResult numericResult = Bulk(numericType);
            AssertDigalmFails(numericResult, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "type");
                Assert.Contains("must be a string", Convert.ToString(issue["message"]));
            });
        }

        [Fact]
        public void Bulk_UnknownField_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotDigalm();
            Dictionary<string, object> bad = ValidDigital("UnknownFieldAlarm");
            bad["expr"] = "SPCAlarms(...)"; // advanced field: not in the digital domain shape
            ToolResult result = Bulk(ValidDigital("GoodBeforeUnknown"), bad);
            AssertDigalmFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "expr");
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["message"]).Contains("var_a"));
            });
        }

        [Fact]
        public void Bulk_OverflowNameAndDisplayName_FailWithFieldOverflowAndBytesUnchanged()
        {
            SnapshotDigalm();
            ToolResult nameOverflow = Bulk(ValidDigital(new string('N', 80))); // TAG width is 79
            AssertDigalmFails(nameOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "name");
                Assert.Equal("TAG", issue["dbf_field"]);
                Assert.Equal(79, issue["width"]);
                Assert.Equal(80, issue["byte_length"]);
            });

            SnapshotDigalm();
            Dictionary<string, object> badDisplay = ValidDigital("OverflowDisplayAlarm");
            badDisplay["display_name"] = new string('D', 80); // NAME width is 79
            ToolResult displayOverflow = Bulk(badDisplay);
            AssertDigalmFails(displayOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "display_name");
                Assert.Equal("NAME", issue["dbf_field"]);
                Assert.Equal(79, issue["width"]);
            });
        }

        // --------------------------------------------------------------
        // delete_alarms (all subtypes)
        // --------------------------------------------------------------

        [Fact]
        public void Delete_Success_LogicalAllOrNothingWithBackupAndStaleIndexRemoval()
        {
            byte[] before = SnapshotDigalm();
            ToolResult result = Delete("deletemealarm", "DIGMAIN1");
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "DeleteMeAlarm", "DigMain1" }, Assert.IsType<List<object>>(data["deleted"]));
            Assert.Equal(2, data["deleted_count"]);
            string operationId = (string)data["operation_id"];
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "digalm.NDX")));

            Assert.Empty(ListAlarms(Args("name_pattern", "DigMain1")));
            List<Dictionary<string, object>> withDeleted = ListAlarms(
                Args("name_pattern", "DeleteMeAlarm", "include_deleted", true, "type", "digital"));
            Assert.True((bool)Assert.Single(withDeleted)["deleted"]);

            // Other subtypes' rows are untouched.
            Assert.Single(ListAlarms(Args("name_pattern", "ClashAlarm", "type", "analog")));
            Assert.Single(ListAlarms(Args("name_pattern", "ClashAlarm", "type", "digital")));
        }

        [Fact]
        public void Delete_MissingName_FailsWholeBatchAndDeletesNothing()
        {
            SnapshotDigalm();
            ToolResult result = Delete("DigMain1", "NoSuchAlarm");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "NoSuchAlarm" }, Assert.IsType<List<object>>(details["missing_names"]));
            Assert.Equal(_expectedDigalm, MainDigalmBytes());
            Assert.Single(ListAlarms(Args("name_pattern", "DigMain1", "type", "digital")));
        }

        [Fact]
        public void Delete_AnalogAndAdvancedNames_SucceedAcrossSubtypes()
        {
            // #21: analog/advanced names are deletable (the #20
            // analog_or_advanced_names not_found detail is gone).
            SnapshotAnaalm();
            SnapshotAdvalm();
            byte[] anaBefore = _expectedAnaalm;
            byte[] advBefore = _expectedAdvalm;
            ToolResult result = Delete("AnaMain1", "AdvMain1");
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "AnaMain1", "AdvMain1" }, Assert.IsType<List<object>>(data["deleted"]));
            Assert.Equal(2, data["deleted_count"]);
            List<string> backups = Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList();
            Assert.Equal(2, backups.Count);
            Assert.Contains(backups, b => File.Exists(b) && File.ReadAllBytes(b).SequenceEqual(anaBefore));
            Assert.Contains(backups, b => File.Exists(b) && File.ReadAllBytes(b).SequenceEqual(advBefore));
            Assert.Empty(ListAlarms(Args("name_pattern", "AnaMain1", "type", "analog")));
            Assert.Empty(ListAlarms(Args("name_pattern", "AdvMain1", "type", "advanced")));
            List<Dictionary<string, object>> withDeleted = ListAlarms(
                Args("name_pattern", "AnaMain1", "include_deleted", true, "type", "analog"));
            Assert.True((bool)Assert.Single(withDeleted)["deleted"]);
        }

        [Fact]
        public void Delete_DuplicateInput_FailsValidationAndDeletesNothing()
        {
            SnapshotDigalm();
            ToolResult result = Delete("DigMain1", "digmain1");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Contains(DuplicatesOf(details),
                d => string.Equals(Convert.ToString(d["name"]), "DigMain1", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(_expectedDigalm, MainDigalmBytes());
        }

        [Fact]
        public void Delete_IncludeOnlyName_IsMissingInOwnProject()
        {
            SnapshotDigalm();
            ToolResult result = Delete("IncludeOnlyAlarm");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "IncludeOnlyAlarm" }, Assert.IsType<List<object>>(details["missing_names"]));
            Assert.False(details.ContainsKey("analog_or_advanced_names"));
            Assert.Equal(_expectedDigalm, MainDigalmBytes());
        }

        // --------------------------------------------------------------
        // Write guards: system -> studio -> runtime -> lock
        // --------------------------------------------------------------

        [Fact]
        public void BulkWriteGuards_StudioRuntimeSystemAndLock_BlocksWithBytesUnchanged()
        {
            byte[] before = SnapshotDigalm();

            _host.StudioRunning = true;
            ToolResult studio = Bulk(ValidDigital("StudioBlockedAlarm"));
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            Assert.Equal(before, MainDigalmBytes());
            Assert.True(ListAlarmsResult().Ok); // reads still work
            _host.StudioRunning = false;

            _host.RuntimeRunning = true;
            ToolResult runtime = Bulk(ValidDigital("RuntimeBlockedAlarm"));
            Assert.False(runtime.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, runtime.Error.Code);
            Assert.Equal("runtime_running", ErrorDetailsOf(runtime)["reason"]);
            Assert.Equal(before, MainDigalmBytes());
            Assert.True(ListAlarmsResult().Ok);
            _host.RuntimeRunning = false;

            ToolResult system = BulkFor("System", ValidDigital("SystemBlockedAlarm"));
            Assert.False(system.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, system.Error.Code);
            ToolResult suffixed = BulkFor("Custom_Include", ValidDigital("SystemBlockedAlarm"));
            Assert.False(suffixed.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, suffixed.Error.Code);
            Assert.Equal(before, MainDigalmBytes());

            string lockPath = Path.Combine(_locksDirectory, MainProject + ".lock");
            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=424242" + Environment.NewLine
                    + "timestamp=2026-12-12T10:00:00.0000000Z" + Environment.NewLine
                    + "project=" + MainProject + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult locked = Bulk(ValidDigital("LockBlockedAlarm"));
                Assert.False(locked.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, locked.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(locked);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Equal(424242, details["owner_pid"]);
                Assert.Equal(before, MainDigalmBytes());
            }

            // After release, the same write succeeds.
            Dictionary<string, object> data = DataOf(Bulk(ValidDigital("AfterGuardAlarm")));
            Assert.Equal(new object[] { "AfterGuardAlarm" }, Assert.IsType<List<object>>(data["created"]));
        }

        [Fact]
        public void CategoryWriteGuards_StudioAndRuntime_BlockWithBytesUnchanged()
        {
            byte[] before = SnapshotCategory();

            _host.StudioRunning = true;
            ToolResult studio = UpsertCategories(DomainAlarm("name", "StudioBlockedCat"));
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            Assert.Equal(before, MainCategoryBytes());
            _host.StudioRunning = false;

            _host.RuntimeRunning = true;
            ToolResult runtime = UpsertCategories(DomainAlarm("name", "RuntimeBlockedCat"));
            Assert.False(runtime.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, runtime.Error.Code);
            Assert.Equal(before, MainCategoryBytes());
            _host.RuntimeRunning = false;

            ToolResult system = UpsertCategoriesFor("System", DomainAlarm("name", "SystemBlockedCat"));
            Assert.False(system.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, system.Error.Code);
            Assert.Equal(before, MainCategoryBytes());
        }

        [Fact]
        public void DeleteWriteGuards_RuntimeBlocksWithBytesUnchanged()
        {
            SnapshotDigalm();
            _host.RuntimeRunning = true;
            ToolResult result = Delete("DigMain1");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal(_expectedDigalm, MainDigalmBytes());
            _host.RuntimeRunning = false;
        }

        // --------------------------------------------------------------
        // #21: analog & advanced alarms
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_AnalogCreatePatchClearAndDeleteResurrect_PersistedVerifiedViaList()
        {
            byte[] before = SnapshotAnaalm();
            File.WriteAllBytes(ProjectFile(MainProject, "anaalm.NDX"), new byte[] { 1, 2, 3 });

            ToolResult result = Bulk(
                ValidAnalog("NewAnalogAlarm"),
                DomainAlarm("name", "AnaMain1", "type", "analog", "comment", "patched analog", "high_high", "99", "low", ""));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "NewAnalogAlarm" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Equal(new object[] { "AnaMain1" }, Assert.IsType<List<object>>(data["updated"]));
            string operationId = (string)data["operation_id"];
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.Contains("anaalm", Path.GetFileName(backupPath), StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(ProjectFile(MainProject, "anaalm.NDX")));

            Dictionary<string, object> created = FindAlarm("NewAnalogAlarm", "analog");
            Assert.Equal("Display NewAnalogAlarm", created["display_name"]);
            Assert.Equal("Tank_Level", created["var"]);
            Assert.Equal("50.5", created["setpoint"]);
            Assert.Equal("95", created["high_high"]);
            Assert.Equal("80", created["high"]);
            Assert.Equal("15", created["low"]);
            Assert.Equal("1", created["low_low"]);
            Assert.Equal("0", created["deviation"]);
            Assert.Equal(string.Empty, created["rate"]);
            Assert.Equal("2", created["deadband"]);
            Assert.Equal("#.##EU", created["format"]);
            Assert.Equal("00:00:10", created["hh_delay"]);
            Assert.Equal("5", created["h_delay"]);
            Assert.Equal(string.Empty, created["l_delay"]);
            Assert.Equal("10", created["sequence"]);
            Assert.Equal("Plant.Area", created["equipment"]);
            Assert.Equal(MainProject, created["source_project"]);

            Dictionary<string, object> patched = FindAlarm("AnaMain1", "analog");
            Assert.Equal("patched analog", patched["comment"]);
            Assert.Equal("99", patched["high_high"]);
            Assert.Equal("Tank_Level", patched["var"]); // omitted keeps existing
            Assert.Equal("Plant.Area", patched["equipment"]); // omitted keeps existing

            // Explicit clear on patch.
            DataOf(Bulk(DomainAlarm("name", "NewAnalogAlarm", "type", "analog", "format", "", "hh_delay", "")));
            Dictionary<string, object> cleared = FindAlarm("NewAnalogAlarm", "analog");
            Assert.Equal(string.Empty, cleared["format"]);
            Assert.Equal(string.Empty, cleared["hh_delay"]);
            Assert.Equal("50.5", cleared["setpoint"]); // omitted keeps existing

            // Logical delete, then resurrect takes the create path.
            DataOf(Delete("NewAnalogAlarm"));
            Assert.Empty(ListAlarms(Args("name_pattern", "NewAnalogAlarm", "type", "analog")));
            ToolResult resurrect = Bulk(ValidAnalog("NewAnalogAlarm"));
            Assert.Equal(new object[] { "NewAnalogAlarm" }, Assert.IsType<List<object>>(DataOf(resurrect)["created"]));
            Assert.Equal("valid analog", FindAlarm("NewAnalogAlarm", "analog")["comment"]);
        }

        [Fact]
        public void Bulk_AnalogNonNumericThresholdAndDelay_FailWholeBatchBytesUnchanged()
        {
            SnapshotAllAlarmTables();
            Dictionary<string, object> bad = ValidAnalog("BadThresholdAlarm");
            bad["high"] = "eighty";
            ToolResult result = Bulk(ValidAnalog("GoodAnalogBeforeBad"), bad);
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Dictionary<string, object> issue = Assert.Single(IssuesOf(ErrorDetailsOf(result)),
                i => Convert.ToString(i["field"]) == "high");
            Assert.Equal("HIGH", issue["dbf_field"]);
            Assert.Equal(1, issue["row_index"]);
            Assert.Empty(ListAlarms(Args("name_pattern", "GoodAnalogBeforeBad", "type", "analog")));

            SnapshotAllAlarmTables();
            Dictionary<string, object> badDelay = ValidAnalog("BadDelayAlarm");
            badDelay["hh_delay"] = "soon";
            ToolResult delayResult = Bulk(badDelay);
            Assert.False(delayResult.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, delayResult.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(IssuesOf(ErrorDetailsOf(delayResult)),
                i => Convert.ToString(i["field"]) == "hh_delay");

            // Threshold ordering is NOT enforced.
            Dictionary<string, object> inverted = ValidAnalog("InvertedThresholdAlarm");
            inverted["low"] = "90";
            inverted["high"] = "10";
            DataOf(Bulk(inverted));
            Dictionary<string, object> row = FindAlarm("InvertedThresholdAlarm", "analog");
            Assert.Equal("90", row["low"]);
            Assert.Equal("10", row["high"]);
        }

        [Fact]
        public void Bulk_AnalogVarPlainTokenCases_ResolveFailAndWarn()
        {
            // Backslash-qualified shipped-style name resolves.
            SnapshotAnaalm();
            Dictionary<string, object> qualified = ValidAnalog("QualifiedVarAlarm");
            qualified["var"] = "Line1\\MMXU1\\TotW";
            DataOf(Bulk(qualified));
            Assert.Equal("Line1\\MMXU1\\TotW", FindAlarm("QualifiedVarAlarm", "analog")["var"]);

            // One optional leading backslash is ignored for resolution.
            Dictionary<string, object> leading = ValidAnalog("LeadingSlashVarAlarm");
            leading["var"] = "\\Tank_Level";
            DataOf(Bulk(leading));
            Assert.Equal("\\Tank_Level", FindAlarm("LeadingSlashVarAlarm", "analog")["var"]);

            // Missing plain name fails the whole batch.
            SnapshotAnaalm();
            Dictionary<string, object> missing = ValidAnalog("MissingVarAlarm");
            missing["var"] = "NoSuchTagXYZ";
            ToolResult missingResult = Bulk(ValidAnalog("GoodBeforeMissingVar"), missing);
            AssertAnaalmFails(missingResult, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "var");
                Assert.Equal("variable_tags", issue["referenced_table"]);
                Assert.Contains("NoSuchTagXYZ", Convert.ToString(issue["message"]));
            });
            Assert.Empty(ListAlarms(Args("name_pattern", "GoodBeforeMissingVar", "type", "analog")));

            // Expression-shaped var warns and passes.
            Dictionary<string, object> expr = ValidAnalog("ExprVarAlarm");
            expr["var"] = "Tank_Level * 2";
            ToolResult exprResult = Bulk(expr);
            DataOf(exprResult);
            Assert.Contains(exprResult.Warnings,
                w => w.StartsWith("unresolved_reference", StringComparison.Ordinal) && w.Contains("'var'"));
            Assert.Equal("Tank_Level * 2", FindAlarm("ExprVarAlarm", "analog")["var"]);
        }

        [Fact]
        public void Bulk_DigitalPlainTokenDottedAndQualifiedCases()
        {
            // #21 widening: a bare dotted token is plain and strictly checked
            // (under #20 it was warning-only expression-shaped).
            SnapshotDigalm();
            Dictionary<string, object> dotted = ValidDigital("DottedVarAlarm");
            dotted["var_b"] = "Plant.Bottler.Filler.Fault";
            ToolResult dottedResult = Bulk(dotted);
            AssertDigalmFails(dottedResult, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "var_b");
                Assert.Equal("variable_tags", issue["referenced_table"]);
            });

            // Backslash-qualified and leading-backslash plain tokens resolve.
            Dictionary<string, object> qualified = ValidDigital("QualifiedDigitalAlarm");
            qualified["var_a"] = "Line1\\MMXU1\\TotW";
            qualified["var_b"] = "\\Tank_Level";
            DataOf(Bulk(qualified));
            Dictionary<string, object> row = FindAlarm("QualifiedDigitalAlarm", "digital");
            Assert.Equal("Line1\\MMXU1\\TotW", row["var_a"]);
            Assert.Equal("\\Tank_Level", row["var_b"]);
        }

        [Fact]
        public void Bulk_AdvancedCreatePatchAndClear_PersistedVerifiedViaList()
        {
            byte[] before = SnapshotAdvalm();
            File.WriteAllBytes(ProjectFile(MainProject, "advalm.NDX"), new byte[] { 1, 2, 3 });

            ToolResult result = Bulk(
                ValidAdvanced("NewAdvancedAlarm"),
                DomainAlarm("name", "AdvMain1", "type", "advanced", "description", "patched adv desc", "comment", "patched adv"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "NewAdvancedAlarm" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Equal(new object[] { "AdvMain1" }, Assert.IsType<List<object>>(data["updated"]));
            string operationId = (string)data["operation_id"];
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "advalm.NDX")));

            // Function-shaped expr passes with a non-blocking warning.
            Assert.Contains(result.Warnings,
                w => w.StartsWith("unresolved_reference", StringComparison.Ordinal) && w.Contains("'expr'"));

            Dictionary<string, object> created = FindAlarm("NewAdvancedAlarm", "advanced");
            Assert.Equal("advanced desc", created["description"]);
            Assert.Equal("SPCAlarms(\"Feed_SPC\", XFreak)", created["expr"]);
            Assert.Equal("10", created["sequence"]);
            Assert.Equal("3", created["delay"]);
            Assert.Equal("Plant.Area", created["equipment"]);
            Assert.Equal(MainProject, created["source_project"]);

            Dictionary<string, object> patched = FindAlarm("AdvMain1", "advanced");
            Assert.Equal("patched adv desc", patched["description"]);
            Assert.Equal("patched adv", patched["comment"]);
            Assert.Equal("SPCAlarms(\"Feed_SPC\", XFreak)", patched["expr"]); // omitted keeps existing

            DataOf(Bulk(DomainAlarm("name", "NewAdvancedAlarm", "type", "advanced", "description", "", "delay", "")));
            Dictionary<string, object> cleared = FindAlarm("NewAdvancedAlarm", "advanced");
            Assert.Equal(string.Empty, cleared["description"]);
            Assert.Equal(string.Empty, cleared["delay"]);
            Assert.Equal("SPCAlarms(\"Feed_SPC\", XFreak)", cleared["expr"]); // omitted keeps existing
        }

        [Fact]
        public void Bulk_AdvancedExprPlainTokenCases()
        {
            SnapshotAdvalm();
            Dictionary<string, object> missing = ValidAdvanced("MissingExprAlarm");
            missing["expr"] = "NoSuchTagXYZ";
            ToolResult missingResult = Bulk(missing);
            AssertAdvalmFails(missingResult, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "expr");
                Assert.Equal("variable_tags", issue["referenced_table"]);
                Assert.Contains("NoSuchTagXYZ", Convert.ToString(issue["message"]));
            });

            SnapshotAdvalm();
            Dictionary<string, object> dotted = ValidAdvanced("DottedExprAlarm");
            dotted["expr"] = "Plant.Bottler.Filler.Fault";
            ToolResult dottedResult = Bulk(dotted);
            AssertAdvalmFails(dottedResult, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "expr");
            });

            // Plain identifier that resolves passes without an expr warning.
            Dictionary<string, object> plain = ValidAdvanced("PlainExprAlarm");
            plain["expr"] = "Tank_Level";
            ToolResult plainResult = Bulk(plain);
            DataOf(plainResult);
            List<string> warnings = plainResult.Warnings != null
                ? plainResult.Warnings.ToList()
                : new List<string>();
            Assert.DoesNotContain(warnings,
                w => w.StartsWith("unresolved_reference", StringComparison.Ordinal) && w.Contains("'expr'"));
            Assert.Equal("Tank_Level", FindAlarm("PlainExprAlarm", "advanced")["expr"]);
        }

        [Fact]
        public void Bulk_CrossSubtypeDuplicates_AnalogAdvancedDirectionsFail()
        {
            // Digital exists -> analog create fails.
            SnapshotAllAlarmTables();
            ToolResult analogVsDigital = Bulk(ValidAnalog("DigMain1"));
            Assert.False(analogVsDigital.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, analogVsDigital.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(DuplicatesOf(ErrorDetailsOf(analogVsDigital)),
                d => Convert.ToString(d["kind"]) == "cross_subtype_duplicate"
                    && Assert.IsType<List<object>>(d["subtypes"]).Select(Convert.ToString).Contains("digital"));

            // Analog exists -> advanced create fails.
            SnapshotAllAlarmTables();
            ToolResult advancedVsAnalog = Bulk(ValidAdvanced("AnaMain1"));
            Assert.False(advancedVsAnalog.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, advancedVsAnalog.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(DuplicatesOf(ErrorDetailsOf(advancedVsAnalog)),
                d => Convert.ToString(d["kind"]) == "cross_subtype_duplicate"
                    && Assert.IsType<List<object>>(d["subtypes"]).Select(Convert.ToString).Contains("analog"));

            // Advanced exists -> analog create fails.
            SnapshotAllAlarmTables();
            ToolResult analogVsAdvanced = Bulk(ValidAnalog("AdvMain1"));
            Assert.False(analogVsAdvanced.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, analogVsAdvanced.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(DuplicatesOf(ErrorDetailsOf(analogVsAdvanced)),
                d => Convert.ToString(d["kind"]) == "cross_subtype_duplicate"
                    && Assert.IsType<List<object>>(d["subtypes"]).Select(Convert.ToString).Contains("advanced"));

            // Include-only analog TAG -> advanced create fails as include duplicate.
            SnapshotAllAlarmTables();
            ToolResult advancedVsInclude = Bulk(ValidAdvanced("IncAnalogAlarm"));
            Assert.False(advancedVsInclude.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, advancedVsInclude.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(DuplicatesOf(ErrorDetailsOf(advancedVsInclude)),
                d => Convert.ToString(d["kind"]) == "include_duplicate"
                    && Assert.IsType<List<object>>(d["subtypes"]).Select(Convert.ToString).Contains("analog"));

            // Patch-shaped analog record naming a digital-only TAG also fails.
            SnapshotAllAlarmTables();
            ToolResult patchVsDigital = Bulk(DomainAlarm("name", "DigMain1", "type", "analog", "comment", "patch attempt"));
            Assert.False(patchVsDigital.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, patchVsDigital.Error.Code);
            AssertAllAlarmBytesUnchanged();
        }

        [Fact]
        public void Bulk_SubtypeForeignFields_RejectedPerRow()
        {
            SnapshotAllAlarmTables();
            Dictionary<string, object> digital = ValidDigital("ForeignDigitalAlarm");
            digital["high"] = "5";
            ToolResult digitalResult = Bulk(digital);
            Assert.False(digitalResult.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, digitalResult.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(IssuesOf(ErrorDetailsOf(digitalResult)),
                i => Convert.ToString(i["field"]) == "high");

            SnapshotAllAlarmTables();
            Dictionary<string, object> analog = ValidAnalog("ForeignAnalogAlarm");
            analog["var_a"] = "Tank_Level";
            ToolResult analogResult = Bulk(analog);
            Assert.False(analogResult.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, analogResult.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(IssuesOf(ErrorDetailsOf(analogResult)),
                i => Convert.ToString(i["field"]) == "var_a");

            SnapshotAllAlarmTables();
            Dictionary<string, object> advanced = ValidAdvanced("ForeignAdvancedAlarm");
            advanced["var"] = "Tank_Level";
            ToolResult advancedResult = Bulk(advanced);
            Assert.False(advancedResult.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, advancedResult.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(IssuesOf(ErrorDetailsOf(advancedResult)),
                i => Convert.ToString(i["field"]) == "var");

            SnapshotAllAlarmTables();
            Dictionary<string, object> analogDesc = ValidAnalog("ForeignAnalogAlarm2");
            analogDesc["description"] = "anaalm has no DESC";
            ToolResult descResult = Bulk(analogDesc);
            Assert.False(descResult.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, descResult.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Assert.Contains(IssuesOf(ErrorDetailsOf(descResult)),
                i => Convert.ToString(i["field"]) == "description");
        }

        [Fact]
        public void Bulk_AnalogAndAdvancedMissingReferences_FailValidation()
        {
            SnapshotAnaalm();
            Dictionary<string, object> badCategory = ValidAnalog("BadAnalogCategoryAlarm");
            badCategory["category"] = "NO_CAT";
            ToolResult categoryResult = Bulk(badCategory);
            AssertAnaalmFails(categoryResult, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "category");
                Assert.Equal("alarm_category", issue["referenced_table"]);
            });

            SnapshotAdvalm();
            Dictionary<string, object> badCluster = ValidAdvanced("BadAdvancedClusterAlarm");
            badCluster["cluster"] = "NoSuchCluster";
            ToolResult clusterResult = Bulk(badCluster);
            AssertAdvalmFails(clusterResult, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "cluster");
                Assert.Equal("cluster", issue["referenced_table"]);
            });

            SnapshotAdvalm();
            Dictionary<string, object> badEquipment = ValidAdvanced("BadAdvancedEquipAlarm");
            badEquipment["equipment"] = "NoSuch.Equip";
            ToolResult equipmentResult = Bulk(badEquipment);
            AssertAdvalmFails(equipmentResult, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "equipment");
            });
        }

        [Fact]
        public void Bulk_MixedSubtypesSingleBatch_BackupsPerTableAndStaleIndexesRemoved()
        {
            SnapshotAllAlarmTables();
            byte[] digBefore = _expectedDigalm;
            byte[] anaBefore = _expectedAnaalm;
            byte[] advBefore = _expectedAdvalm;
            File.WriteAllBytes(ProjectFile(MainProject, "anaalm.NDX"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(ProjectFile(MainProject, "advalm.NDX"), new byte[] { 1, 2, 3 });
            FakeProjectIndexRebuilder rebuilder = new FakeProjectIndexRebuilder { CreateIndexFiles = false };
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Bulk(
                ValidDigital("MixedDigitalAlarm"),
                ValidAnalog("MixedAnalogAlarm"),
                ValidAdvanced("MixedAdvancedAlarm"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(
                new object[] { "MixedDigitalAlarm", "MixedAnalogAlarm", "MixedAdvancedAlarm" },
                Assert.IsType<List<object>>(data["created"]));
            Assert.Equal(
                new object[] { "digital_alarm", "analog_alarm", "advanced_alarm" },
                Assert.IsType<List<object>>(data["tables"]));
            string operationId = (string)data["operation_id"];
            List<string> backups = Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList();
            Assert.Equal(3, backups.Count);
            Assert.All(backups, b => Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(b)));
            Assert.Contains(backups, b => File.ReadAllBytes(b).SequenceEqual(digBefore));
            Assert.Contains(backups, b => File.ReadAllBytes(b).SequenceEqual(anaBefore));
            Assert.Contains(backups, b => File.ReadAllBytes(b).SequenceEqual(advBefore));
            Assert.False(File.Exists(ProjectFile(MainProject, "digalm.NDX")));
            Assert.False(File.Exists(ProjectFile(MainProject, "anaalm.NDX")));
            Assert.False(File.Exists(ProjectFile(MainProject, "advalm.NDX")));
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "anaalm.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "TAG");
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "advalm.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "TAG");

            Assert.Equal("digital", FindAlarm("MixedDigitalAlarm", "digital")["type"]);
            Assert.Equal("analog", FindAlarm("MixedAnalogAlarm", "analog")["type"]);
            Assert.Equal("advanced", FindAlarm("MixedAdvancedAlarm", "advanced")["type"]);
        }

        [Fact]
        public void Delete_AcrossAllSubtypes_SuccessPerTableBackups()
        {
            SnapshotAllAlarmTables();
            byte[] digBefore = _expectedDigalm;
            byte[] anaBefore = _expectedAnaalm;
            byte[] advBefore = _expectedAdvalm;
            File.WriteAllBytes(ProjectFile(MainProject, "anaalm.NDX"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(ProjectFile(MainProject, "advalm.NDX"), new byte[] { 1, 2, 3 });

            ToolResult result = Delete("DigMain1", "AnaMain1", "AdvMain1");
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "DigMain1", "AnaMain1", "AdvMain1" }, Assert.IsType<List<object>>(data["deleted"]));
            Assert.Equal(3, data["deleted_count"]);
            string operationId = (string)data["operation_id"];
            List<string> backups = Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList();
            Assert.Equal(3, backups.Count);
            Assert.All(backups, b => Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(b)));
            Assert.Contains(backups, b => File.ReadAllBytes(b).SequenceEqual(digBefore));
            Assert.Contains(backups, b => File.ReadAllBytes(b).SequenceEqual(anaBefore));
            Assert.Contains(backups, b => File.ReadAllBytes(b).SequenceEqual(advBefore));
            Assert.False(File.Exists(ProjectFile(MainProject, "anaalm.NDX")));
            Assert.False(File.Exists(ProjectFile(MainProject, "advalm.NDX")));
            Assert.Empty(ListAlarms(Args("name_pattern", "DigMain1", "type", "digital")));
            Assert.Empty(ListAlarms(Args("name_pattern", "AnaMain1", "type", "analog")));
            Assert.Empty(ListAlarms(Args("name_pattern", "AdvMain1", "type", "advanced")));
        }

        [Fact]
        public void Delete_CrossSubtypeAmbiguousOwnDuplicate_FailsWholeBatch()
        {
            SnapshotAllAlarmTables();
            ToolResult result = Delete("DigMain1", "ClashAlarm");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, result.Error.Code);
            AssertAllAlarmBytesUnchanged();
            Dictionary<string, object> entry = Assert.Single(DuplicatesOf(ErrorDetailsOf(result)));
            Assert.Equal("cross_subtype_duplicate", entry["kind"]);
            List<string> wires = Assert.IsType<List<object>>(entry["subtypes"]).Select(Convert.ToString).ToList();
            Assert.Contains("digital", wires);
            Assert.Contains("analog", wires);
            Assert.Single(ListAlarms(Args("name_pattern", "DigMain1", "type", "digital")));
        }

        [Fact]
        public void Delete_MissingAnalogName_FailsWholeBatchAndDeletesNothing()
        {
            SnapshotAllAlarmTables();
            ToolResult result = Delete("AnaMain1", "NoSuchAlarm");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "NoSuchAlarm" }, Assert.IsType<List<object>>(details["missing_names"]));
            Assert.False(details.ContainsKey("analog_or_advanced_names"));
            AssertAllAlarmBytesUnchanged();
            Assert.Single(ListAlarms(Args("name_pattern", "AnaMain1", "type", "analog")));
        }

        [Fact]
        public void ListAlarms_VerbatimFixtureAnalogAdvancedRows_ListSubtypeFields()
        {
            File.Copy(
                Path.Combine(LocateFixtureDirectory(), "anaalm.DBF"),
                ProjectFile(MainProject, "anaalm.DBF"),
                true);
            File.Copy(
                Path.Combine(LocateFixtureDirectory(), "advalm.DBF"),
                ProjectFile(MainProject, "advalm.DBF"),
                true);

            // 56 captured analog rows in Main + 1 crafted include analog row.
            Assert.Equal(57, ListAlarms(Args("type", "analog", "limit", 5000)).Count);
            // 38 captured advanced rows in Main + 0 crafted include rows.
            Assert.Equal(38, ListAlarms(Args("type", "advanced", "limit", 5000)).Count);

            Dictionary<string, object> temp = FindAlarm("Temp", "analog");
            Assert.Equal("Temperature", temp["var"]);
            Assert.Equal("95", temp["high_high"]);
            Assert.Equal("75", temp["high"]);
            Assert.Equal("25", temp["low"]);
            Assert.Equal("5", temp["low_low"]);
            Assert.Equal("#.##EU", temp["format"]);
            Assert.Equal(MainProject, temp["source_project"]);

            Dictionary<string, object> spc = FindAlarm("Feed_SPC_1", "advanced");
            Assert.Equal("SPCAlarms(\"Feed_SPC\", XFreak)", spc["expr"]);
            Assert.Equal("@(X freak value)", spc["description"]);
            Assert.Equal(MainProject, spc["source_project"]);
        }

        [Fact]
        public void BulkAndDeleteAnalogWriteGuards_RuntimeBlocksWithBytesUnchanged()
        {
            SnapshotAnaalm();
            _host.RuntimeRunning = true;

            ToolResult bulk = Bulk(ValidAnalog("RuntimeBlockedAnalogAlarm"));
            Assert.False(bulk.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, bulk.Error.Code);
            Assert.Equal("runtime_running", ErrorDetailsOf(bulk)["reason"]);
            Assert.Equal(_expectedAnaalm, MainAnaalmBytes());

            ToolResult delete = Delete("AnaMain1");
            Assert.False(delete.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, delete.Error.Code);
            Assert.Equal(_expectedAnaalm, MainAnaalmBytes());
            Assert.True(ListAlarmsResult().Ok); // reads still work
            _host.RuntimeRunning = false;

            Dictionary<string, object> data = DataOf(Bulk(ValidAnalog("AfterRuntimeAnalogAlarm")));
            Assert.Equal(new object[] { "AfterRuntimeAnalogAlarm" }, Assert.IsType<List<object>>(data["created"]));
        }
    }
}
