using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for the V2 trend tools (<c>list_trends</c>,
    /// <c>bulk_upsert_trends</c>, <c>delete_trends</c>) through the
    /// dispatch boundary against temp copies of the captured
    /// minimal-project fixture (full Example Trend.dbf), with a
    /// Main -&gt; Include chain. The real install is never written to;
    /// every mutation happens on temp copies.
    /// </summary>
    public sealed class TrendToolTests : IDisposable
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

        public TrendToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpTrendTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildSmallProjects();

            // Stale index placeholder: successful writes must remove it.
            File.WriteAllBytes(ProjectFile(MainProject, "Trend.NDX"), new byte[] { 1, 2, 3 });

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
            _registry.Register(ListTrendsTool.CreateDefinition());
            _registry.Register(BulkUpsertTrendsTool.CreateDefinition());
            _registry.Register(DeleteTrendsTool.CreateDefinition());
            _registry.Register(DescribeTableTool.CreateDefinition());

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
            // trend tables, includes IncludeProj.
            string mainDir = ProjectDir(MainProject);
            CopyCapturedTables(mainDir, fixture);
            RewriteTable(mainDir, "equip.DBF",
                Row(Tuple.Create("NAME", "Plant.Area"), Tuple.Create("CLUSTER", "Cluster1")),
                Row(Tuple.Create("NAME", "Plant.Bottler.Filler"), Tuple.Create("CLUSTER", "Cluster1")));
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"),
                VarRow("Tank_Level", "REAL", "CICODE", "", "", "", "Level", "Tank level"),
                VarRow("Tag_A", "INT", "DISK_PLC", "I1", "Cluster1", "", "", ""),
                // Backslash-qualified shipped-style Variable Tag name (plain-token cases).
                VarRow("Line1\\MMXU1\\TotW", "REAL", "CICODE", "", "", "", "", "qualified power"));

            Dictionary<string, string> main1 = TrendRec("TrendMain1", "Pump01_Run", "Cluster1", "Plant.Bottler.Filler", "main trend");
            main1["FORMAT"] = "###.#";
            main1["ENG_UNITS"] = "W";
            main1["FILENAME"] = "[data]:trendmain1";
            main1["ITEM"] = "RealPower";
            main1["AREA"] = "Area1";
            main1["ENG_ZERO"] = "0";
            main1["ENG_FULL"] = "100";
            main1["DEADBAND"] = "0.5";
            RewriteTable(mainDir, "Trend.dbf",
                main1,
                TrendRec("DupTrend", "Tank_Level", "Cluster1", "", "main dup"),
                TrendRec("DeleteMeTrend", "Tag_A", "Cluster1", "", "delete me"));
            WriteIncludeDbf(mainDir, IncludeProject);

            // IncludeProj: chain-only references (IncludeCluster /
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
            RewriteTable(includeDir, "Trend.dbf",
                TrendRec("DupTrend", "IncTag", "IncludeCluster", "IncEquip.Area", "include dup"),
                TrendRec("IncludeOnlyTrend", "IncTag", "IncludeCluster", "IncEquip.Area", "include only"));
            WriteIncludeDbf(includeDir);
        }

        private static void CopyCapturedTables(string projectDirectory, string fixtureDirectory)
        {
            Directory.CreateDirectory(projectDirectory);
            foreach (string fileName in new[]
            {
                "cluster.DBF", "equip.DBF", "variable.DBF", "Trend.dbf"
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

        private static Dictionary<string, string> TrendRec(
            string name, string expr, string cluster, string equip, string comment)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("EXPR", expr),
                Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip),
                Tuple.Create("COMMENT", comment), Tuple.Create("SAMPLEPER", "00:00:02"),
                Tuple.Create("PERIOD", "24:00:00"), Tuple.Create("TYPE", "TRN_PERIODIC"));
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

        private byte[] MainTrendBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "Trend.dbf"));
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

        private Dictionary<string, object> FindTrend(string name)
        {
            List<Dictionary<string, object>> rows = ListTrends(Args("name_pattern", name));
            return Assert.Single(rows, r =>
                string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private ToolResult ListTrendsResult(Dictionary<string, object> extra = null, string projectName = MainProject)
        {
            Dictionary<string, object> args = Args("project_name", projectName);
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("list_trends", args);
        }

        private List<Dictionary<string, object>> ListTrends(Dictionary<string, object> extra = null)
        {
            return RowsOf(DataOf(ListTrendsResult(extra)), "trends");
        }

        private static Dictionary<string, object> DomainTrend(params object[] nameValues)
        {
            return Args(nameValues);
        }

        private static Dictionary<string, object> ValidTrend(string name)
        {
            return DomainTrend(
                "name", name, "expr", "Pump01_Run", "trig", "",
                "sample_period", "00:00:02", "period", "24:00:00",
                "format", "###.#", "eng_units", "W", "filename", "[data]:test",
                "type", "TRN_PERIODIC", "cluster", "Cluster1",
                "equipment", "Plant.Bottler.Filler", "item", "RealPower",
                "area", "Area1", "comment", "valid trend",
                "eng_zero", 0, "eng_full", 100, "deadband", "0.5");
        }

        private ToolResult Bulk(params Dictionary<string, object>[] trends)
        {
            return BulkFor(MainProject, trends);
        }

        private ToolResult BulkFor(string projectName, params Dictionary<string, object>[] trends)
        {
            List<object> trendList = trends.Select(t => (object)t).ToList();
            return Call("bulk_upsert_trends", Args("project_name", projectName, "trends", trendList));
        }

        private ToolResult Delete(params string[] names)
        {
            List<object> nameList = names.Select(n => (object)n).ToList();
            return Call("delete_trends", Args("project_name", MainProject, "names", nameList));
        }

        private byte[] _expectedTrend;

        private byte[] SnapshotTrend()
        {
            _expectedTrend = MainTrendBytes();
            return _expectedTrend;
        }

        private void AssertTrendFails(ToolResult result, ToolErrorCode expectedCode, Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            Assert.Equal(_expectedTrend, MainTrendBytes());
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
        // Fixture capture evidence + registration
        // --------------------------------------------------------------

        [Fact]
        public void Fixture_FullTrendTable_CapturedCountsIdentityWidthsAndShapes()
        {
            string fixture = LocateFixtureDirectory();
            DbfTableFile trend = DbfTableFile.ReadFromFile(Path.Combine(fixture, "Trend.dbf"));
            List<DbfRecord> live = trend.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(298, live.Count);
            Assert.Equal(298, live.Select(r => Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()).Distinct().Count());
            Assert.Equal(79, trend.FindField("NAME").Width);
            Assert.Equal(16, trend.FindField("AREA").Width);
            Assert.Equal(254, trend.FindField("EXPR").Width);
            Assert.Equal(254, trend.FindField("TRIG").Width);
            Assert.Equal(16, trend.FindField("SAMPLEPER").Width);
            Assert.Equal(8, trend.FindField("ENG_UNITS").Width);
            Assert.Equal(11, trend.FindField("FORMAT").Width);
            Assert.Equal(253, trend.FindField("FILENAME").Width);
            Assert.Equal(32, trend.FindField("PERIOD").Width);
            Assert.Equal(32, trend.FindField("TYPE").Width);
            Assert.Equal(16, trend.FindField("CLUSTER").Width);
            Assert.Equal(16, trend.FindField("DEADBAND").Width);
            Assert.Equal(254, trend.FindField("EQUIP").Width);
            Assert.Equal(63, trend.FindField("ITEM").Width);
            Assert.Equal(11, trend.FindField("ENG_ZERO").Width);
            Assert.Equal(11, trend.FindField("ENG_FULL").Width);

            Assert.Equal(286, live.Count(r => Convert.ToString(r.Values["CLUSTER"]).Trim() == "Cluster1"));
            Assert.Equal(12, live.Count(r => Convert.ToString(r.Values["CLUSTER"]).Trim().Length == 0));
            Assert.Equal(284, live.Count(r => Convert.ToString(r.Values["TYPE"]).Trim() == "TRN_PERIODIC"));
            Assert.Equal(14, live.Count(r => Convert.ToString(r.Values["TYPE"]).Trim() == "TRN_EVENT"));

            // Shipped SAMPLEPER shapes (the numeric/time contract).
            Assert.Equal(176, live.Count(r => Convert.ToString(r.Values["SAMPLEPER"]).Trim().Contains(":")));
            Assert.Equal(157, live.Count(r => Convert.ToString(r.Values["SAMPLEPER"]).Trim().Contains(":")
                && Convert.ToString(r.Values["SAMPLEPER"]).Trim() != "00:00:1"));
            Assert.Equal(19, live.Count(r => Convert.ToString(r.Values["SAMPLEPER"]).Trim() == "00:00:1"));
            Assert.Equal(120, live.Count(r => new[] { "2", "5", "15" }.Contains(Convert.ToString(r.Values["SAMPLEPER"]).Trim())));
            Assert.Equal(2, live.Count(r => new[] { "0.100", "0.500" }.Contains(Convert.ToString(r.Values["SAMPLEPER"]).Trim())));
            Assert.Equal(296, live.Count(r => Convert.ToString(r.Values["PERIOD"]).Trim() == "24:00:00"));
            Assert.Equal(2, live.Count(r => Convert.ToString(r.Values["PERIOD"]).Trim() == "01:00:00"));
            Assert.All(live, r => Assert.Equal(string.Empty, Convert.ToString(r.Values["TRIG"]).Trim()));
            Assert.All(live, r => Assert.Equal(string.Empty, Convert.ToString(r.Values["DEADBAND"]).Trim()));
            Assert.All(live, r => Assert.Equal(string.Empty, Convert.ToString(r.Values["ENG_ZERO"]).Trim()));
            Assert.All(live, r => Assert.Equal(string.Empty, Convert.ToString(r.Values["ENG_FULL"]).Trim()));

            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Trend);
            Assert.Equal("trend", definition.WireName);
            Assert.Equal("trend", definition.DbfFileStem);
            Assert.Equal(new[] { "NAME" }, definition.IdentityKeyFields.ToArray());
        }

        [Fact]
        public void Tools_AreRegisteredWithExpectedNames()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("list_trends", names);
            Assert.Contains("bulk_upsert_trends", names);
            Assert.Contains("delete_trends", names);
        }

        [Fact]
        public void DescribeTable_Trend_PicksUpCatalogEntry()
        {
            ToolResult result = Call("describe_table", Args("table", "trend", "project_name", MainProject));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("trend", data["table"]);
            Assert.Equal("Trend.dbf", data["dbf_file"]);
            Assert.Equal(3, data["record_count"]);
            List<Dictionary<string, object>> fields = RowsOf(data, "fields");
            Dictionary<string, object> nameField = Assert.Single(fields, f => Convert.ToString(f["name"]) == "NAME");
            Assert.Equal(79, nameField["width"]);
            Dictionary<string, object> sampleField = Assert.Single(fields, f => Convert.ToString(f["name"]) == "SAMPLEPER");
            Assert.Equal(16, sampleField["width"]);
            Dictionary<string, object> periodField = Assert.Single(fields, f => Convert.ToString(f["name"]) == "PERIOD");
            Assert.Equal(32, periodField["width"]);
        }

        // --------------------------------------------------------------
        // list_trends
        // --------------------------------------------------------------

        [Fact]
        public void ListTrends_ChainOrderSourceAnnotationAndDuplicateFlags()
        {
            Dictionary<string, object> data = DataOf(ListTrendsResult());
            List<Dictionary<string, object>> rows = RowsOf(data, "trends");
            Assert.Equal(5, data["total_count"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(data["chain_projects"]));
            Assert.Equal(
                new[] { "DeleteMeTrend", "DupTrend", "TrendMain1", "DupTrend", "IncludeOnlyTrend" },
                NamesOf(rows));
            Assert.All(rows.Take(3), r => Assert.Equal(MainProject, r["source_project"]));
            Assert.All(rows.Skip(3), r => Assert.Equal(IncludeProject, r["source_project"]));

            List<Dictionary<string, object>> dups = rows
                .Where(r => string.Equals(Convert.ToString(r["name"]), "DupTrend", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(2, dups.Count);
            Assert.All(dups, r => Assert.True((bool)r["duplicate_in_chain"]));
            Assert.All(rows.Where(r => !string.Equals(Convert.ToString(r["name"]), "DupTrend", StringComparison.OrdinalIgnoreCase)),
                r => Assert.False((bool)r["duplicate_in_chain"]));
        }

        [Fact]
        public void ListTrends_CommonShapeWithDomainFieldsPerRow()
        {
            Dictionary<string, object> row = FindTrend("TrendMain1");
            Assert.Equal("Pump01_Run", row["expr"]);
            Assert.Equal(string.Empty, row["trig"]);
            Assert.Equal("Cluster1", row["cluster"]);
            Assert.Equal("Plant.Bottler.Filler", row["equipment"]);
            Assert.Equal("00:00:02", row["sample_period"]);
            Assert.Equal("24:00:00", row["period"]);
            Assert.Equal("###.#", row["format"]);
            Assert.Equal("W", row["eng_units"]);
            Assert.Equal("[data]:trendmain1", row["filename"]);
            Assert.Equal("TRN_PERIODIC", row["type"]);
            Assert.Equal("RealPower", row["item"]);
            Assert.Equal("Area1", row["area"]);
            Assert.Equal("main trend", row["comment"]);
            Assert.Equal("0", row["eng_zero"]);
            Assert.Equal("100", row["eng_full"]);
            Assert.Equal("0.5", row["deadband"]);
            Assert.Equal(MainProject, row["source_project"]);
            Assert.False(row.ContainsKey("lsl"));
            Assert.False(row.ContainsKey("spcflag"));
            Assert.False(row.ContainsKey("stormethod"));
            Assert.False(row.ContainsKey("deleted"));
        }

        [Fact]
        public void ListTrends_Filters_ClusterEquipmentNamePattern()
        {
            Assert.Equal(3, ListTrends(Args("cluster", "cluster1")).Count);
            Assert.Equal(
                new[] { "DupTrend", "IncludeOnlyTrend" },
                NamesOf(ListTrends(Args("cluster", "IncludeCluster"))));
            Assert.Equal(
                new[] { "DupTrend", "IncludeOnlyTrend" },
                NamesOf(ListTrends(Args("equipment", "incequip.area"))));
            Assert.Equal(
                new[] { "TrendMain1" },
                NamesOf(ListTrends(Args("equipment", "plant.bottler.filler"))));

            // No wildcard: substring; with wildcards: anchored whole-name.
            Assert.Equal(2, ListTrends(Args("name_pattern", "dup")).Count);
            Assert.Equal(2, ListTrends(Args("name_pattern", "Dup*")).Count);
            Assert.Equal(5, ListTrends(Args("name_pattern", "*Trend*")).Count);
        }

        [Fact]
        public void ListTrends_Pagination_TotalTruncatedAndLimitClamp()
        {
            Dictionary<string, object> first = DataOf(ListTrendsResult(Args("limit", 2, "offset", 0)));
            Assert.Equal(5, first["total_count"]);
            Assert.True((bool)first["truncated"]);
            Assert.Equal(new[] { "DeleteMeTrend", "DupTrend" }, NamesOf(RowsOf(first, "trends")));

            Dictionary<string, object> last = DataOf(ListTrendsResult(Args("limit", 2, "offset", 4)));
            Assert.False((bool)last["truncated"]);
            Assert.Equal(new[] { "IncludeOnlyTrend" }, NamesOf(RowsOf(last, "trends")));

            Dictionary<string, object> clamped = DataOf(ListTrendsResult(Args("limit", 99999)));
            Assert.Equal(5000, clamped["limit"]);
            Assert.Equal(5, RowsOf(clamped, "trends").Count);

            ToolResult negative = ListTrendsResult(Args("offset", -1));
            Assert.False(negative.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, negative.Error.Code);
        }

        [Fact]
        public void ListTrends_BrokenInclude_WarnsOnlyAndStillListsResolvableChain()
        {
            WriteIncludeDbf(ProjectDir(MainProject), "GhostProj", IncludeProject);

            ToolResult result = ListTrendsResult();
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(5, data["total_count"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(data["chain_projects"]));
            Assert.Contains(result.Warnings,
                w => w.StartsWith("include_chain_broken", StringComparison.Ordinal) && w.Contains("GhostProj"));
        }

        [Fact]
        public void ListTrends_VerbatimFixtureRows_ListDomainShape()
        {
            File.Copy(
                Path.Combine(LocateFixtureDirectory(), "Trend.dbf"),
                ProjectFile(MainProject, "Trend.dbf"),
                true);

            List<Dictionary<string, object>> rows = ListTrends(Args("limit", 5000));
            // 298 captured fixture rows in Main + 2 crafted include rows.
            Assert.Equal(300, rows.Count);

            Dictionary<string, object> cpu = Assert.Single(rows, r => Convert.ToString(r["name"]) == "CPU");
            Assert.Equal("CPU_Usage", cpu["expr"]);
            Assert.Equal(string.Empty, cpu["trig"]);
            Assert.Equal("00:00:02", cpu["sample_period"]);
            Assert.Equal("24:00:00", cpu["period"]);
            Assert.Equal("###.#", cpu["format"]);
            Assert.Equal("%", cpu["eng_units"]);
            Assert.Equal("[data]:cpu", cpu["filename"]);
            Assert.Equal("TRN_PERIODIC", cpu["type"]);
            Assert.Equal(string.Empty, cpu["cluster"]);
            Assert.Equal("@(Citect CPU usage)", cpu["comment"]);
            Assert.Equal(MainProject, cpu["source_project"]);

            Dictionary<string, object> fic = Assert.Single(rows, r => Convert.ToString(r["name"]) == "FIC_100");
            Assert.Equal("CPU_Usage + Rand(5)", fic["expr"]);
            Assert.Equal("0.100", fic["sample_period"]);
            Assert.Equal("01:00:00", fic["period"]);

            Dictionary<string, object> oneDigit = Assert.Single(rows, r => Convert.ToString(r["name"]) == "Mixer_Agitator_ON");
            Assert.Equal("00:00:1", oneDigit["sample_period"]);
            Assert.Equal("Plant.Mixer.Agitator", oneDigit["equipment"]);
        }

        // --------------------------------------------------------------
        // bulk_upsert_trends: success paths
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_CreatePatchClearAndOwnPlusIncludePatch_PersistedAndRelisted()
        {
            byte[] before = SnapshotTrend();
            Assert.True(File.Exists(ProjectFile(MainProject, "Trend.NDX")));

            ToolResult result = Bulk(
                DomainTrend(
                    "name", "NewTrend", "expr", "IncTag", "trig", "Tank_Level",
                    "sample_period", "00:00:15", "period", "01:00:00",
                    "format", "####.##", "eng_units", "V", "filename", "[data]:newtrend",
                    "type", "TRN_PERIODIC", "cluster", "IncludeCluster",
                    "equipment", "IncEquip.Area", "item", "Value", "area", "",
                    "comment", "brand new", "eng_zero", "-10", "eng_full", "250", "deadband", "1.5"),
                DomainTrend("name", "TrendMain1", "comment", "patched main", "item", "", "eng_units", null),
                DomainTrend("name", "DupTrend", "comment", "patched main dup"));

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "NewTrend" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Equal(new object[] { "TrendMain1", "DupTrend" }, Assert.IsType<List<object>>(data["updated"]));
            Assert.Equal("trend", data["table"]);
            Assert.Equal("Trend.dbf", data["dbf_file"]);
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "Trend.NDX")));

            Dictionary<string, object> created = FindTrend("NewTrend");
            Assert.Equal("IncTag", created["expr"]); // resolves via Include variable.DBF
            Assert.Equal("Tank_Level", created["trig"]);
            Assert.Equal("00:00:15", created["sample_period"]);
            Assert.Equal("01:00:00", created["period"]);
            Assert.Equal("####.##", created["format"]);
            Assert.Equal("V", created["eng_units"]);
            Assert.Equal("[data]:newtrend", created["filename"]);
            Assert.Equal("IncludeCluster", created["cluster"]); // resolves via Include cluster.DBF
            Assert.Equal("IncEquip.Area", created["equipment"]); // resolves via Include equip.DBF
            Assert.Equal("Value", created["item"]);
            Assert.Equal(string.Empty, created["area"]);
            Assert.Equal("-10", created["eng_zero"]);
            Assert.Equal("250", created["eng_full"]);
            Assert.Equal("1.5", created["deadband"]);
            Assert.Equal(MainProject, created["source_project"]);

            Dictionary<string, object> patched = FindTrend("TrendMain1");
            Assert.Equal("patched main", patched["comment"]);
            Assert.Equal(string.Empty, patched["item"]); // explicit "" clear
            Assert.Equal(string.Empty, patched["eng_units"]); // explicit null clear
            Assert.Equal("Pump01_Run", patched["expr"]); // omitted keeps existing
            Assert.Equal("[data]:trendmain1", patched["filename"]); // omitted keeps existing

            List<Dictionary<string, object>> dups = ListTrends(Args("name_pattern", "DupTrend"));
            Assert.Equal(2, dups.Count);
            Assert.Equal(MainProject, dups[0]["source_project"]);
            Assert.Equal("patched main dup", dups[0]["comment"]);
            Assert.Equal(IncludeProject, dups[1]["source_project"]);
            Assert.Equal("include dup", dups[1]["comment"]); // Include row untouched
        }

        [Fact]
        public void Bulk_Create_DefaultsStormMethod_PatchKeepsExistingBlank()
        {
            // Ticket #32 live evidence: the compiler rejects a trend
            // whose STORMETHOD is blank (E2140), and the lean domain
            // shape cannot set it, so CREATE must default it to the
            // shipped storage format. A PATCH must not invent one for
            // a pre-existing blank row.
            string StormOf(string name)
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(ProjectFile(MainProject, "Trend.dbf"));
                DbfRecord record = Assert.Single(table.Records, r =>
                    !r.IsDeleted
                    && string.Equals(Convert.ToString(r.Values["NAME"]).Trim(), name, StringComparison.OrdinalIgnoreCase));
                return Convert.ToString(record.Values["STORMETHOD"]).Trim();
            }

            DataOf(Bulk(ValidTrend("StormDefaultTrend")));
            Assert.Equal("Floating Point (8-byte samples)", StormOf("StormDefaultTrend"));

            RewriteTable(ProjectDir(MainProject), "Trend.dbf",
                TrendRec("BlankStormTrend", "Pump01_Run", "Cluster1", "", "blank storm"));
            Assert.Equal(string.Empty, StormOf("BlankStormTrend"));

            DataOf(Bulk(DomainTrend("name", "BlankStormTrend", "comment", "patched only")));
            Assert.Equal(string.Empty, StormOf("BlankStormTrend"));
        }

        [Fact]
        public void Bulk_ResurrectAfterLogicalDelete_TakesCreatePath()
        {
            DataOf(Delete("DeleteMeTrend"));
            ToolResult result = Bulk(ValidTrend("DeleteMeTrend"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "DeleteMeTrend" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Empty(Assert.IsType<List<object>>(data["updated"]).Cast<object>().ToList());

            List<Dictionary<string, object>> rows = ListTrends(
                Args("name_pattern", "DeleteMeTrend", "include_deleted", true));
            Assert.Equal(2, rows.Count);
            Assert.True((bool)rows[0]["deleted"]);
            Assert.False((bool)rows[1]["deleted"]);
            Assert.Equal("valid trend", rows[1]["comment"]);
        }

        [Fact]
        public void Bulk_Write_RequestsVendorIndexRebuildForTrend()
        {
            FakeProjectIndexRebuilder rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            DataOf(Bulk(ValidTrend("RebuildTrend")));
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "Trend.dbf", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NAME");

            DataOf(Delete("RebuildTrend"));
            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "Trend.dbf", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NAME");
        }

        // --------------------------------------------------------------
        // bulk_upsert_trends: expr/trig matrix
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_ExprTrigPlainResolves_BackslashQualifiedAndLeadingSlash()
        {
            // Backslash-qualified shipped-style name resolves (expr).
            Dictionary<string, object> qualified = ValidTrend("QualifiedExprTrend");
            qualified["expr"] = "Line1\\MMXU1\\TotW";
            qualified["trig"] = "\\Tank_Level"; // one optional leading backslash ignored
            ToolResult result = Bulk(qualified);
            DataOf(result);
            Assert.DoesNotContain(
                result.Warnings ?? new List<string>(),
                w => w.StartsWith("unresolved_reference", StringComparison.Ordinal));
            Dictionary<string, object> row = FindTrend("QualifiedExprTrend");
            Assert.Equal("Line1\\MMXU1\\TotW", row["expr"]);
            Assert.Equal("\\Tank_Level", row["trig"]);

            // Plain identifier that resolves passes without a warning.
            Dictionary<string, object> plain = ValidTrend("PlainExprTrigTrend");
            plain["expr"] = "Tank_Level";
            plain["trig"] = "Pump01_Run";
            ToolResult plainResult = Bulk(plain);
            DataOf(plainResult);
            Assert.DoesNotContain(
                plainResult.Warnings ?? new List<string>(),
                w => w.StartsWith("unresolved_reference", StringComparison.Ordinal));
        }

        [Fact]
        public void Bulk_ExprPlainMissing_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            Dictionary<string, object> bad = ValidTrend("BadExprTrend");
            bad["expr"] = "NoSuchTagXYZ";
            ToolResult result = Bulk(ValidTrend("GoodBeforeBadExpr"), bad);
            AssertTrendFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "expr");
                Assert.Equal("EXPR", issue["dbf_field"]);
                Assert.Equal("variable_tags", issue["referenced_table"]);
                Assert.Contains("NoSuchTagXYZ", Convert.ToString(issue["message"]));
            });
            Assert.Empty(ListTrends(Args("name_pattern", "GoodBeforeBadExpr")));
        }

        [Fact]
        public void Bulk_TrigPlainMissing_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            Dictionary<string, object> bad = ValidTrend("BadTrigTrend");
            bad["trig"] = "MissingTrigTagABC";
            ToolResult result = Bulk(bad);
            AssertTrendFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "trig");
                Assert.Equal("TRIG", issue["dbf_field"]);
                Assert.Equal("variable_tags", issue["referenced_table"]);
            });
        }

        [Fact]
        public void Bulk_ExprDottedPlainMissing_FailsAsPlainToken()
        {
            SnapshotTrend();
            Dictionary<string, object> bad = ValidTrend("DottedExprTrend");
            bad["expr"] = "Plant.Bottler.Filler.Fault";
            ToolResult result = Bulk(bad);
            AssertTrendFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "expr");
            });
        }

        [Fact]
        public void Bulk_ExprTrigExpressionShaped_PassWithNonBlockingWarnings()
        {
            SnapshotTrend();
            Dictionary<string, object> trend = ValidTrend("ExprShapeTrend");
            trend["expr"] = "Tank_Level * 1.8 + 32";
            trend["trig"] = "Tank_Level > 90";
            ToolResult result = Bulk(trend);
            DataOf(result);
            Assert.Contains(result.Warnings, w => w.StartsWith("unresolved_reference", StringComparison.Ordinal) && w.Contains("'expr'") && w.Contains("trends[0]"));
            Assert.Contains(result.Warnings, w => w.StartsWith("unresolved_reference", StringComparison.Ordinal) && w.Contains("'trig'"));

            Dictionary<string, object> row = FindTrend("ExprShapeTrend");
            Assert.Equal("Tank_Level * 1.8 + 32", row["expr"]);
            Assert.Equal("Tank_Level > 90", row["trig"]);
        }

        // --------------------------------------------------------------
        // bulk_upsert_trends: references, duplicates, widths
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_MissingCluster_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            Dictionary<string, object> bad = ValidTrend("BadClusterTrend");
            bad["cluster"] = "NoSuchCluster";
            ToolResult result = Bulk(ValidTrend("GoodBeforeBadCluster"), bad);
            AssertTrendFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "cluster");
                Assert.Equal("cluster", issue["referenced_table"]);
                Assert.Equal(1, issue["row_index"]);
            });
            Assert.Empty(ListTrends(Args("name_pattern", "GoodBeforeBadCluster")));
        }

        [Fact]
        public void Bulk_MissingEquipment_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            Dictionary<string, object> bad = ValidTrend("BadEquipTrend");
            bad["equipment"] = "NoSuch.Equip";
            ToolResult result = Bulk(bad);
            AssertTrendFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "equipment");
                Assert.Equal("equipment", issue["referenced_table"]);
            });
        }

        [Fact]
        public void Bulk_BatchDuplicateName_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            ToolResult result = Bulk(ValidTrend("DupBatchTrend"), ValidTrend("dupbatchtrend"));
            AssertTrendFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details));
                Assert.Equal("batch_duplicate", entry["kind"]);
                Assert.Equal(new object[] { 0, 1 }, Assert.IsType<List<object>>(entry["row_indexes"]));
            });
        }

        [Fact]
        public void Bulk_IncludeOnlyDuplicate_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            ToolResult result = Bulk(ValidTrend("GoodBeforeIncDup"), ValidTrend("IncludeOnlyTrend"));
            AssertTrendFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "include_duplicate");
                Assert.Equal(new object[] { IncludeProject }, Assert.IsType<List<object>>(entry["source_projects"]));
            });
            Assert.Empty(ListTrends(Args("name_pattern", "GoodBeforeIncDup")));
        }

        [Fact]
        public void Bulk_OwnDuplicateAmbiguous_FailsWholeBatchAndBytesUnchanged()
        {
            RewriteTable(ProjectDir(MainProject), "Trend.dbf",
                TrendRec("TrendMain1", "Pump01_Run", "Cluster1", "", "first main"),
                TrendRec("TrendMain1", "Tank_Level", "Cluster1", "", "second main"));
            SnapshotTrend();
            ToolResult result = Bulk(DomainTrend("name", "TrendMain1", "comment", "patch attempt"));
            AssertTrendFails(result, ToolErrorCode.Duplicate, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "own_duplicate");
                Assert.Equal(2, entry["count"]);
            });
        }

        [Fact]
        public void Bulk_UnknownField_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            Dictionary<string, object> bad = ValidTrend("UnknownFieldTrend");
            bad["bogus_field"] = "x";
            ToolResult result = Bulk(ValidTrend("GoodBeforeUnknown"), bad);
            AssertTrendFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "bogus_field");
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["message"]).Contains("sample_period"));
            });

            SnapshotTrend();
            Dictionary<string, object> spc = ValidTrend("SpcFieldTrend");
            spc["lsl"] = "10"; // SPC field: not in the lean domain shape
            ToolResult spcResult = Bulk(spc);
            AssertTrendFails(spcResult, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "lsl");
            });
        }

        [Fact]
        public void Bulk_MissingOrEmptyName_FailsValidationAndBytesUnchanged()
        {
            SnapshotTrend();
            ToolResult missing = Bulk(DomainTrend("expr", "Pump01_Run"));
            AssertTrendFails(missing, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "name");
            });

            SnapshotTrend();
            ToolResult empty = Bulk(DomainTrend("name", "  ", "expr", "Pump01_Run"));
            AssertTrendFails(empty, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "name");
            });
        }

        [Fact]
        public void Bulk_OverflowNameAndFormat_FailWithFieldOverflowAndBytesUnchanged()
        {
            SnapshotTrend();
            ToolResult nameOverflow = Bulk(ValidTrend(new string('N', 80))); // NAME width is 79
            AssertTrendFails(nameOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "name");
                Assert.Equal("NAME", issue["dbf_field"]);
                Assert.Equal(79, issue["width"]);
                Assert.Equal(80, issue["byte_length"]);
            });

            SnapshotTrend();
            Dictionary<string, object> badFormat = ValidTrend("OverflowFormatTrend");
            badFormat["format"] = new string('F', 12); // FORMAT width is 11
            ToolResult formatOverflow = Bulk(badFormat);
            AssertTrendFails(formatOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "format");
                Assert.Equal("FORMAT", issue["dbf_field"]);
                Assert.Equal(11, issue["width"]);
            });
        }

        // --------------------------------------------------------------
        // bulk_upsert_trends: numeric/time shapes from shipped values
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_ShippedNumericTimeShapes_AcceptedAndPersisted()
        {
            Dictionary<string, object> timeShape = ValidTrend("ShapeTimeTrend");
            timeShape["sample_period"] = "00:00:15";
            timeShape["period"] = "24:00:00";

            Dictionary<string, object> oneDigitSeconds = ValidTrend("ShapeOneDigitTrend");
            oneDigitSeconds["sample_period"] = "00:00:1";
            oneDigitSeconds["period"] = "01:00:00";

            Dictionary<string, object> integerShape = ValidTrend("ShapeIntTrend");
            integerShape["sample_period"] = "2";
            integerShape["period"] = "00:01:00";

            Dictionary<string, object> decimalShape = ValidTrend("ShapeDecimalTrend");
            decimalShape["sample_period"] = "0.100";
            decimalShape["deadband"] = "1.5";
            decimalShape["eng_zero"] = "-10";
            decimalShape["eng_full"] = "250.25";

            Dictionary<string, object> numericJson = ValidTrend("ShapeNumericTrend");
            numericJson["sample_period"] = 5;
            numericJson["period"] = "24:00:00";
            numericJson["deadband"] = 0.25;
            numericJson["eng_zero"] = 0;
            numericJson["eng_full"] = 100;

            DataOf(Bulk(timeShape, oneDigitSeconds, integerShape, decimalShape, numericJson));

            Assert.Equal("00:00:15", FindTrend("ShapeTimeTrend")["sample_period"]);
            Assert.Equal("24:00:00", FindTrend("ShapeTimeTrend")["period"]);
            Assert.Equal("00:00:1", FindTrend("ShapeOneDigitTrend")["sample_period"]);
            Assert.Equal("01:00:00", FindTrend("ShapeOneDigitTrend")["period"]);
            Assert.Equal("2", FindTrend("ShapeIntTrend")["sample_period"]);
            Assert.Equal("00:01:00", FindTrend("ShapeIntTrend")["period"]);
            Assert.Equal("0.100", FindTrend("ShapeDecimalTrend")["sample_period"]);
            Assert.Equal("1.5", FindTrend("ShapeDecimalTrend")["deadband"]);
            Assert.Equal("-10", FindTrend("ShapeDecimalTrend")["eng_zero"]);
            Assert.Equal("250.25", FindTrend("ShapeDecimalTrend")["eng_full"]);
            Assert.Equal("5", FindTrend("ShapeNumericTrend")["sample_period"]);
            Assert.Equal("0.25", FindTrend("ShapeNumericTrend")["deadband"]);
            Assert.Equal("0", FindTrend("ShapeNumericTrend")["eng_zero"]);
            Assert.Equal("100", FindTrend("ShapeNumericTrend")["eng_full"]);
        }

        [Fact]
        public void Bulk_GarbageNumericTimeValues_FailWholeBatchAndBytesUnchanged()
        {
            SnapshotTrend();
            var cases = new[]
            {
                Tuple.Create("sample_period", "soon"),
                Tuple.Create("period", "daily"),
                Tuple.Create("period", "24:99:00"),
                Tuple.Create("sample_period", "1:2"),
                Tuple.Create("sample_period", "00:00:99"),
                Tuple.Create("deadband", "wide"),
                Tuple.Create("eng_zero", "zero"),
                Tuple.Create("eng_full", "mostly-full")
            };
            int index = 0;
            foreach (Tuple<string, string> testCase in cases)
            {
                string field = testCase.Item1;
                Dictionary<string, object> bad = ValidTrend("GarbageTrend" + index);
                bad[field] = testCase.Item2;
                ToolResult result = Bulk(bad);
                AssertTrendFails(result, ToolErrorCode.ValidationFailed, details =>
                {
                    Assert.Contains(IssuesOf(details),
                        i => Convert.ToString(i["field"]) == field);
                });
                index++;
            }
        }

        // --------------------------------------------------------------
        // delete_trends
        // --------------------------------------------------------------

        [Fact]
        public void Delete_Success_LogicalAllOrNothingWithBackupAndStaleIndexRemoval()
        {
            byte[] before = SnapshotTrend();
            ToolResult result = Delete("deletemetrend", "TRENDMAIN1");
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "DeleteMeTrend", "TrendMain1" }, Assert.IsType<List<object>>(data["deleted"]));
            Assert.Equal(2, data["deleted_count"]);
            Assert.Equal("trend", data["table"]);
            string operationId = (string)data["operation_id"];
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "Trend.NDX")));

            Assert.Empty(ListTrends(Args("name_pattern", "TrendMain1")));
            List<Dictionary<string, object>> withDeleted = ListTrends(
                Args("name_pattern", "DeleteMeTrend", "include_deleted", true));
            Assert.True((bool)Assert.Single(withDeleted)["deleted"]);
            Assert.Single(ListTrends(Args("name_pattern", "DupTrend", "cluster", "Cluster1")));
        }

        [Fact]
        public void Delete_MissingName_FailsWholeBatchAndDeletesNothing()
        {
            SnapshotTrend();
            ToolResult result = Delete("TrendMain1", "NoSuchTrend");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "NoSuchTrend" }, Assert.IsType<List<object>>(details["missing_names"]));
            Assert.Equal(_expectedTrend, MainTrendBytes());
            Assert.Single(ListTrends(Args("name_pattern", "TrendMain1", "cluster", "Cluster1")));
        }

        [Fact]
        public void Delete_DuplicateInput_FailsValidationAndDeletesNothing()
        {
            SnapshotTrend();
            ToolResult result = Delete("TrendMain1", "trendmain1");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Contains(DuplicatesOf(details),
                d => string.Equals(Convert.ToString(d["name"]), "TrendMain1", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(_expectedTrend, MainTrendBytes());
        }

        [Fact]
        public void Delete_IncludeOnlyName_IsMissingInOwnProject()
        {
            SnapshotTrend();
            ToolResult result = Delete("IncludeOnlyTrend");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "IncludeOnlyTrend" }, Assert.IsType<List<object>>(details["missing_names"]));
            Assert.Equal(_expectedTrend, MainTrendBytes());
        }

        [Fact]
        public void Delete_OwnDuplicateAmbiguous_FailsWholeBatchAndBytesUnchanged()
        {
            RewriteTable(ProjectDir(MainProject), "Trend.dbf",
                TrendRec("TrendMain1", "Pump01_Run", "Cluster1", "", "first main"),
                TrendRec("TrendMain1", "Tank_Level", "Cluster1", "", "second main"),
                TrendRec("OtherTrend", "Tag_A", "Cluster1", "", "other"));
            SnapshotTrend();
            ToolResult result = Delete("OtherTrend", "TrendMain1");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, result.Error.Code);
            Assert.Equal(_expectedTrend, MainTrendBytes());
        }

        // --------------------------------------------------------------
        // Write guards: system -> studio -> runtime -> lock
        // --------------------------------------------------------------

        [Fact]
        public void BulkWriteGuards_StudioRuntimeSystemAndLock_BlockWithBytesUnchanged()
        {
            byte[] before = SnapshotTrend();

            _host.StudioRunning = true;
            ToolResult studio = Bulk(ValidTrend("StudioBlockedTrend"));
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            Assert.Equal(before, MainTrendBytes());
            Assert.True(ListTrendsResult().Ok); // reads still work
            _host.StudioRunning = false;

            _host.RuntimeRunning = true;
            ToolResult runtime = Bulk(ValidTrend("RuntimeBlockedTrend"));
            Assert.False(runtime.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, runtime.Error.Code);
            Assert.Equal("runtime_running", ErrorDetailsOf(runtime)["reason"]);
            Assert.Equal(before, MainTrendBytes());
            Assert.True(ListTrendsResult().Ok);
            _host.RuntimeRunning = false;

            ToolResult system = BulkFor("System", ValidTrend("SystemBlockedTrend"));
            Assert.False(system.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, system.Error.Code);
            ToolResult suffixed = BulkFor("Custom_Include", ValidTrend("SystemBlockedTrend"));
            Assert.False(suffixed.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, suffixed.Error.Code);
            Assert.Equal(before, MainTrendBytes());

            string lockPath = Path.Combine(_locksDirectory, MainProject + ".lock");
            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=424242" + Environment.NewLine
                    + "timestamp=2026-12-12T10:00:00.0000000Z" + Environment.NewLine
                    + "project=" + MainProject + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult locked = Bulk(ValidTrend("LockBlockedTrend"));
                Assert.False(locked.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, locked.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(locked);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Equal(424242, details["owner_pid"]);
                Assert.Equal(before, MainTrendBytes());
            }

            // After release, the same write succeeds.
            Dictionary<string, object> data = DataOf(Bulk(ValidTrend("AfterGuardTrend")));
            Assert.Equal(new object[] { "AfterGuardTrend" }, Assert.IsType<List<object>>(data["created"]));
        }

        [Fact]
        public void DeleteWriteGuards_RuntimeAndStudioBlockWithBytesUnchanged()
        {
            SnapshotTrend();

            _host.StudioRunning = true;
            ToolResult studio = Delete("TrendMain1");
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            Assert.Equal(_expectedTrend, MainTrendBytes());
            _host.StudioRunning = false;

            _host.RuntimeRunning = true;
            ToolResult runtime = Delete("TrendMain1");
            Assert.False(runtime.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, runtime.Error.Code);
            Assert.Equal("runtime_running", ErrorDetailsOf(runtime)["reason"]);
            Assert.Equal(_expectedTrend, MainTrendBytes());
            Assert.True(ListTrendsResult().Ok); // reads still work
            _host.RuntimeRunning = false;

            Dictionary<string, object> data = DataOf(Delete("TrendMain1"));
            Assert.Equal(new object[] { "TrendMain1" }, Assert.IsType<List<object>>(data["deleted"]));
        }
    }
}
