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
    /// End-to-end tests for the Variable Tag tools (<c>query_variable_tags</c>,
    /// <c>bulk_upsert_variable_tags</c>, <c>delete_variable_tags</c>) through
    /// the dispatch boundary against temp copies of the captured
    /// minimal-project fixture (full Example variable/equip tables), with a
    /// Main -&gt; Include -&gt; Sub include chain. The real install is never
    /// written to; every mutation happens on temp copies.
    /// </summary>
    public sealed class VariableTagToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const string SubProject = "SubProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public VariableTagToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpVariableTagTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildSmallProjects();

            // Stale index placeholder: successful writes must remove it.
            File.WriteAllBytes(ProjectFile(MainProject, "variable.NDX"), new byte[] { 1, 2, 3 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);
            _host.Projects[SubProject] = ProjectDir(SubProject);

            _registry = new ToolRegistry();
            _registry.Register(QueryVariableTagsTool.CreateDefinition());
            _registry.Register(BulkUpsertVariableTagsTool.CreateDefinition());
            _registry.Register(DeleteVariableTagsTool.CreateDefinition());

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

            // MainProj: full captured units/cluster/equip (DISK_PLC, Mixer,
            // CICODE, Internal; Cluster1; Plant.Bottler.Filler, ...), small
            // crafted variable table, includes IncludeProj.
            string mainDir = ProjectDir(MainProject);
            CopyCapturedTables(mainDir, fixture);
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"),
                VarRow("Pump01_Speed", "REAL", "Mixer", "I10", "Cluster1", "Plant.Bottler.Filler", "RealPower", "Pump speed",
                    Tuple.Create("RAW_ZERO", "0"), Tuple.Create("RAW_FULL", "100"),
                    Tuple.Create("ENG_ZERO", "0"), Tuple.Create("ENG_FULL", "100"),
                    Tuple.Create("ENG_UNITS", "RPM")),
                VarRow("Tank_Level", "REAL", "CICODE", "", "", "", "Level", "Tank level",
                    Tuple.Create("ENG_UNITS", "mm")),
                VarRow("Tag_A", "INT", "DISK_PLC", "I1", "Cluster1", "", "", ""),
                VarRow("Tag_AB", "INT", "DISK_PLC", "I2", "Cluster1", "", "", ""),
                VarRow("DupTag", "INT", "DISK_PLC", "I3", "Cluster1", "", "", "main dup"),
                VarRow("AlphaTag", "STRING", "Internal", "", "", "", "", "alpha"));
            WriteIncludeDbf(mainDir, IncludeProject);

            // IncludeProj: chain-only references (IncDevice / IncludeCluster /
            // IncEquip.Area live ONLY here), includes SubProj.
            string includeDir = ProjectDir(IncludeProject);
            CopyCapturedTables(includeDir, fixture);
            RewriteTable(includeDir, "units.DBF",
                Row(Tuple.Create("SERVER", "IncServer"), Tuple.Create("NAME", "IncDevice"),
                    Tuple.Create("NUMBER", "99"), Tuple.Create("PROTOCOL", "GENERIC"), Tuple.Create("MEMORY", "TRUE")));
            RewriteTable(includeDir, "cluster.DBF",
                Row(Tuple.Create("NAME", "IncludeCluster")));
            RewriteTable(includeDir, "equip.DBF",
                Row(Tuple.Create("NAME", "IncEquip.Area"), Tuple.Create("CLUSTER", "IncludeCluster"),
                    Tuple.Create("COMMENT", "include equipment")));
            RewriteTable(includeDir, "variable.DBF",
                VarRow("DupTag", "DIGITAL", "IncDevice", "D9", "IncludeCluster", "IncEquip.Area", "On", "include dup"),
                VarRow("IncludeOnlyTag", "DIGITAL", "IncDevice", "D10", "IncludeCluster", "IncEquip.Area", "", "include only"),
                VarRow("Inc_Pump_Run", "REAL", "DISK_PLC", "I20", "Cluster1", "", "", "include pump"),
                VarRow("IncDiskTag", "INT", "DISK_PLC", "I21", "Cluster1", "", "", "include disk"));
            WriteIncludeDbf(includeDir, SubProject);

            // SubProj: transitive references (SubDevice / SubCluster /
            // Sub.Equip live ONLY here), no outgoing includes.
            string subDir = ProjectDir(SubProject);
            CopyCapturedTables(subDir, fixture);
            RewriteTable(subDir, "units.DBF",
                Row(Tuple.Create("SERVER", "SubServer"), Tuple.Create("NAME", "SubDevice"),
                    Tuple.Create("NUMBER", "100"), Tuple.Create("PROTOCOL", "GENERIC"), Tuple.Create("MEMORY", "TRUE")));
            RewriteTable(subDir, "cluster.DBF",
                Row(Tuple.Create("NAME", "SubCluster")));
            RewriteTable(subDir, "equip.DBF",
                Row(Tuple.Create("NAME", "Sub.Equip"), Tuple.Create("CLUSTER", "SubCluster")));
            RewriteTable(subDir, "variable.DBF",
                VarRow("SubTag", "DIGITAL", "IncDevice", "D11", "IncludeCluster", "IncEquip.Area", "", "sub tag"),
                VarRow("Pump_Sub", "REAL", "Mixer", "I30", "Cluster1", "", "", "sub pump"));
            WriteIncludeDbf(subDir);
        }

        private static void CopyCapturedTables(string projectDirectory, string fixtureDirectory)
        {
            Directory.CreateDirectory(projectDirectory);
            foreach (string fileName in new[] { "cluster.DBF", "units.DBF", "equip.DBF", "variable.DBF" })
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
            string equip, string item, string comment,
            params Tuple<string, string>[] extra)
        {
            List<Tuple<string, string>> fields = new List<Tuple<string, string>>
            {
                Tuple.Create("NAME", name),
                Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", address),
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

        private byte[] MainVariableBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "variable.DBF"));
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

        private static List<Dictionary<string, object>> TagsOf(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["tags"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static List<string> NamesOf(List<Dictionary<string, object>> rows)
        {
            return rows.Select(r => Convert.ToString(r["name"])).ToList();
        }

        private static Dictionary<string, object> FindTag(List<Dictionary<string, object>> rows, string name)
        {
            return Assert.Single(rows, r => string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private ToolResult Query(Dictionary<string, object> extra = null, string projectName = MainProject)
        {
            Dictionary<string, object> args = Args("project_name", projectName);
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("query_variable_tags", args);
        }

        private List<Dictionary<string, object>> QueryTags(Dictionary<string, object> extra = null)
        {
            return TagsOf(DataOf(Query(extra)));
        }

        private static Dictionary<string, object> DomainTag(params object[] nameValues)
        {
            return Args(nameValues);
        }

        private static Dictionary<string, object> ValidTag(string name)
        {
            return DomainTag(
                "name", name, "type", "INT", "io_device", "DISK_PLC",
                "address", "I100", "cluster", "Cluster1");
        }

        private ToolResult Bulk(params Dictionary<string, object>[] tags)
        {
            return BulkFor(MainProject, tags);
        }

        private ToolResult BulkFor(string projectName, params Dictionary<string, object>[] tags)
        {
            List<object> tagList = tags.Select(t => (object)t).ToList();
            return Call("bulk_upsert_variable_tags", Args("project_name", projectName, "tags", tagList));
        }

        private ToolResult Delete(params string[] names)
        {
            List<object> nameList = names.Select(n => (object)n).ToList();
            return Call("delete_variable_tags", Args("project_name", MainProject, "names", nameList));
        }

        private void AssertBulkFailsAndBytesUnchanged(
            ToolResult result,
            ToolErrorCode expectedCode,
            Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            byte[] before = MainVariableBytesExpected;
            Assert.Equal(before, MainVariableBytes());
            if (checkDetails != null)
            {
                checkDetails(ErrorDetailsOf(result));
            }
        }

        // Captured at the start of each fail-all arrange via SnapshotMain().
        private byte[] MainVariableBytesExpected;

        private byte[] SnapshotMain()
        {
            MainVariableBytesExpected = MainVariableBytes();
            return MainVariableBytesExpected;
        }

        // --------------------------------------------------------------
        // Fixture capture evidence
        // --------------------------------------------------------------

        [Fact]
        public void Fixture_FullVariableAndEquipTables_CapturedCountsTypesAndIdentity()
        {
            string fixture = LocateFixtureDirectory();
            DbfTableFile variable = DbfTableFile.ReadFromFile(Path.Combine(fixture, "variable.DBF"));
            List<DbfRecord> live = variable.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(1115, live.Count);
            Assert.Equal(1115, live.Select(r => Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()).Distinct().Count());
            HashSet<string> types = new HashSet<string>(
                live.Select(r => Convert.ToString(r.Values["TYPE"]).Trim().ToUpperInvariant()));
            Assert.Equal(new HashSet<string> { "DIGITAL", "INT", "LONG", "REAL", "STRING" }, types);
            Assert.Equal(79, variable.FindField("NAME").Width);
            Assert.Equal(16, variable.FindField("TYPE").Width);
            Assert.Equal(31, variable.FindField("UNIT").Width);
            Assert.Equal(254, variable.FindField("EQUIP").Width);
            Assert.Equal(63, variable.FindField("ITEM").Width);
            Assert.Equal(11, variable.FindField("RAW_ZERO").Width);
            Assert.Equal(8, variable.FindField("ENG_UNITS").Width);

            DbfTableFile equip = DbfTableFile.ReadFromFile(Path.Combine(fixture, "equip.DBF"));
            List<DbfRecord> liveEquip = equip.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(182, liveEquip.Count);
            Assert.Equal(182, liveEquip.Select(r => Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()).Distinct().Count());
        }

        [Fact]
        public void Tools_AreRegisteredWithExpectedNames()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("query_variable_tags", names);
            Assert.Contains("bulk_upsert_variable_tags", names);
            Assert.Contains("delete_variable_tags", names);
        }

        // --------------------------------------------------------------
        // query_variable_tags
        // --------------------------------------------------------------

        [Fact]
        public void Query_FullCapturedRow_ReturnsDomainShapedRow()
        {
            File.Copy(
                Path.Combine(LocateFixtureDirectory(), "variable.DBF"),
                ProjectFile(MainProject, "variable.DBF"),
                true);

            List<Dictionary<string, object>> rows = QueryTags(Args("name_pattern", "Agitator_Cmd"));
            Dictionary<string, object> row = Assert.Single(rows);
            Assert.Equal("Agitator_Cmd", row["name"]);
            Assert.Equal("DIGITAL", row["type"]);
            Assert.Equal("DISK_PLC", row["io_device"]);
            Assert.Equal("D302", row["address"]);
            Assert.Equal(MainProject, row["source_project"]);
            Assert.False((bool)row["duplicate_in_chain"]);
        }

        [Fact]
        public void Query_ChainOrderSourceAnnotationAndDuplicateFlag()
        {
            Dictionary<string, object> data = DataOf(Query());
            List<Dictionary<string, object>> rows = TagsOf(data);
            Assert.Equal(13, data["total_count"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject, SubProject },
                Assert.IsType<List<object>>(data["chain_projects"]));

            // Deterministic: own Project first (name-sorted), then Include
            // DFS, then Sub, each name-sorted within its Project.
            Assert.Equal(
                new[]
                {
                    "AlphaTag", "DupTag", "Pump01_Run", "Pump01_Speed", "Tag_A", "Tag_AB", "Tank_Level",
                    "DupTag", "IncDiskTag", "IncludeOnlyTag", "Inc_Pump_Run",
                    "Pump_Sub", "SubTag"
                },
                NamesOf(rows));
            Assert.All(rows.Take(7), r => Assert.Equal(MainProject, r["source_project"]));
            Assert.All(rows.Skip(7).Take(4), r => Assert.Equal(IncludeProject, r["source_project"]));
            Assert.All(rows.Skip(11), r => Assert.Equal(SubProject, r["source_project"]));

            List<Dictionary<string, object>> dups = rows
                .Where(r => string.Equals(Convert.ToString(r["name"]), "DupTag", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(2, dups.Count);
            Assert.All(dups, r => Assert.True((bool)r["duplicate_in_chain"]));
            Assert.All(rows.Where(r => !string.Equals(Convert.ToString(r["name"]), "DupTag", StringComparison.OrdinalIgnoreCase)),
                r => Assert.False((bool)r["duplicate_in_chain"]));
        }

        [Fact]
        public void Query_Filters_ExactIoDeviceClusterEquipmentAndCombined()
        {
            Assert.Equal(
                new[] { "DupTag", "Pump01_Run", "Tag_A", "Tag_AB", "IncDiskTag", "Inc_Pump_Run" },
                NamesOf(QueryTags(Args("io_device", "disk_plc"))));

            Assert.Equal(
                new[] { "DupTag", "Pump01_Run", "Pump01_Speed", "Tag_A", "Tag_AB", "IncDiskTag", "Inc_Pump_Run", "Pump_Sub" },
                NamesOf(QueryTags(Args("cluster", "cluster1"))));

            Assert.Equal(
                new[] { "Pump01_Run", "Pump01_Speed" },
                NamesOf(QueryTags(Args("equipment", "plant.bottler.filler"))));

            Assert.Equal(
                new[] { "DupTag", "IncludeOnlyTag", "SubTag" },
                NamesOf(QueryTags(Args("equipment", "IncEquip.Area"))));

            Assert.Equal(
                new[] { "DupTag", "Pump01_Run", "Tag_A", "Tag_AB", "IncDiskTag", "Inc_Pump_Run" },
                NamesOf(QueryTags(Args("io_device", "DISK_PLC", "cluster", "Cluster1"))));
        }

        [Fact]
        public void Query_NamePattern_SubstringAndWildcards()
        {
            // No wildcard: case-insensitive substring.
            Assert.Equal(
                new[] { "Pump01_Run", "Pump01_Speed", "Inc_Pump_Run", "Pump_Sub" },
                NamesOf(QueryTags(Args("name_pattern", "pump"))));

            // Wildcards present: anchored whole-name match.
            Assert.Equal(
                new[] { "Pump01_Run", "Pump01_Speed", "Inc_Pump_Run", "Pump_Sub" },
                NamesOf(QueryTags(Args("name_pattern", "*pump*"))));
            Assert.Equal(
                new[] { "Pump01_Speed" },
                NamesOf(QueryTags(Args("name_pattern", "Pump01_S????"))));
            Assert.Equal(
                new[] { "Tag_A" },
                NamesOf(QueryTags(Args("name_pattern", "Tag_?"))));
            Assert.Equal(
                new[] { "Tag_A", "Tag_AB" },
                NamesOf(QueryTags(Args("name_pattern", "TAG_*"))));
        }

        [Fact]
        public void Query_Pagination_TotalTruncatedOffsetAndLimitClamp()
        {
            Dictionary<string, object> first = DataOf(Query(Args("limit", 2, "offset", 0)));
            Assert.Equal(13, first["total_count"]);
            Assert.True((bool)first["truncated"]);
            Assert.Equal(new[] { "AlphaTag", "DupTag" }, NamesOf(TagsOf(first)));

            Dictionary<string, object> last = DataOf(Query(Args("limit", 2, "offset", 12)));
            Assert.Equal(13, last["total_count"]);
            Assert.False((bool)last["truncated"]);
            Assert.Equal(new[] { "SubTag" }, NamesOf(TagsOf(last)));

            Dictionary<string, object> clamped = DataOf(Query(Args("limit", 99999)));
            Assert.Equal(5000, clamped["limit"]);
            Assert.Equal(13, TagsOf(clamped).Count);
            Assert.False((bool)clamped["truncated"]);

            Dictionary<string, object> beyond = DataOf(Query(Args("limit", 5, "offset", 100)));
            Assert.Equal(13, beyond["total_count"]);
            Assert.Empty(TagsOf(beyond));
            Assert.False((bool)beyond["truncated"]);

            ToolResult negative = Query(Args("limit", -1));
            Assert.False(negative.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, negative.Error.Code);
        }

        [Fact]
        public void Query_BrokenInclude_WarnsAndOwnPlusResolvableResultsIntact()
        {
            WriteIncludeDbf(ProjectDir(MainProject), IncludeProject, "NoSuchLib");

            ToolResult result = Query();
            Dictionary<string, object> data = DataOf(result);
            Assert.Contains(result.Warnings, w => w.StartsWith("include_chain_broken", StringComparison.Ordinal) && w.Contains("NoSuchLib"));
            List<Dictionary<string, object>> rows = TagsOf(data);
            Assert.Equal(13, data["total_count"]);
            Assert.Contains(rows, r => Convert.ToString(r["name"]) == "Pump01_Run");
            Assert.Contains(rows, r => Convert.ToString(r["source_project"]) == SubProject);
        }

        [Fact]
        public void Query_CircularInclude_WarnsOnceAndDoesNotLoopOrDuplicateSearch()
        {
            WriteIncludeDbf(ProjectDir(IncludeProject), MainProject);

            ToolResult result = Query();
            Dictionary<string, object> data = DataOf(result);
            Assert.Contains(result.Warnings, w => w.StartsWith("include_chain_circular", StringComparison.Ordinal));
            Assert.Equal(11, data["total_count"]); // Main (7) + Include (4); Sub not reached
            Assert.Equal(1, TagsOf(data).Count(r => Convert.ToString(r["name"]) == "Pump01_Run"));
        }

        [Fact]
        public void Query_IncludeDeleted_FlagsDeletedRowsOnlyWhenRequested()
        {
            DataOf(Delete("Pump01_Run"));

            Assert.Empty(QueryTags(Args("name_pattern", "Pump01_Run")));
            List<Dictionary<string, object>> withDeleted = QueryTags(
                Args("name_pattern", "Pump01_Run", "include_deleted", true));
            Dictionary<string, object> row = Assert.Single(withDeleted);
            Assert.True((bool)row["deleted"]);

            List<Dictionary<string, object>> all = QueryTags(Args("include_deleted", true));
            Assert.False((bool)FindTag(all, "Tank_Level")["deleted"]);
        }

        [Fact]
        public void Query_UnknownProject_ReturnsNotFound()
        {
            ToolResult result = Query(projectName: "NoSuchProject");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        // --------------------------------------------------------------
        // bulk_upsert_variable_tags: success paths
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_CreatePatchAndExplicitClear_PersistedAndRequeried()
        {
            byte[] before = SnapshotMain();
            Assert.True(File.Exists(ProjectFile(MainProject, "variable.NDX")));

            ToolResult result = Bulk(
                DomainTag(
                    "name", "NewTag01", "type", "DIGITAL", "io_device", "IncDevice",
                    "address", "D99", "cluster", "IncludeCluster", "equipment", "IncEquip.Area",
                    "item", "On", "comment", "brand new",
                    "raw_zero", 0, "raw_full", "100", "eng_zero", 0, "eng_full", 100.5, "eng_units", "RPM"),
                DomainTag(
                    "name", "NewSubRefTag", "type", "INT", "io_device", "SubDevice",
                    "address", "I55", "cluster", "SubCluster", "equipment", "Sub.Equip"),
                DomainTag(
                    "name", "Pump01_Speed", "comment", "patched speed", "eng_units", ""),
                DomainTag(
                    "name", "Pump01_Run", "equipment", "", "address", "D77"));

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "NewTag01", "NewSubRefTag" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Equal(new object[] { "Pump01_Speed", "Pump01_Run" }, Assert.IsType<List<object>>(data["updated"]));
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            List<object> backups = Assert.IsType<List<object>>(data["backups"]);
            string backupPath = Assert.Single(backups.Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "variable.NDX")));

            // One Snapshot Backup of variable.dbf for the single batch.
            string backupDir = Path.Combine(_backupsDirectory, MainProject);
            Assert.Single(Directory.GetFiles(backupDir, "variable.DBF.*.bak"));

            // Persisted + re-queried: chain-only references resolved,
            // omitted fields kept, explicit empties cleared.
            Dictionary<string, object> created = FindTag(QueryTags(Args("name_pattern", "NewTag01")), "NewTag01");
            Assert.Equal("IncDevice", created["io_device"]);
            Assert.Equal("IncludeCluster", created["cluster"]);
            Assert.Equal("IncEquip.Area", created["equipment"]);
            Assert.Equal("0", created["raw_zero"]);
            Assert.Equal("100", created["raw_full"]);
            Assert.Equal("100.5", created["eng_full"]);
            Assert.Equal("RPM", created["eng_units"]);
            Assert.Equal(MainProject, created["source_project"]);

            Dictionary<string, object> subRef = FindTag(QueryTags(Args("name_pattern", "NewSubRefTag")), "NewSubRefTag");
            Assert.Equal("SubDevice", subRef["io_device"]);
            Assert.Equal("SubCluster", subRef["cluster"]);
            Assert.Equal("Sub.Equip", subRef["equipment"]);

            Dictionary<string, object> patched = FindTag(QueryTags(Args("name_pattern", "Pump01_Speed")), "Pump01_Speed");
            Assert.Equal("patched speed", patched["comment"]);
            Assert.Equal(string.Empty, patched["eng_units"]); // explicit clear
            Assert.Equal("I10", patched["address"]); // omitted keeps existing
            Assert.Equal("REAL", patched["type"]); // omitted keeps existing
            Assert.Equal("100", patched["raw_full"]); // omitted keeps existing

            Dictionary<string, object> patchedRun = FindTag(QueryTags(Args("name_pattern", "Pump01_Run")), "Pump01_Run");
            Assert.Equal(string.Empty, patchedRun["equipment"]); // explicit clear
            Assert.Equal("D77", patchedRun["address"]);
            Assert.Equal("Pump run", patchedRun["comment"]); // omitted keeps existing
        }

        [Fact]
        public void Bulk_ResurrectAfterLogicalDelete_TakesCreatePath()
        {
            DataOf(Delete("Pump01_Run"));

            ToolResult result = Bulk(DomainTag(
                "name", "Pump01_Run", "type", "INT", "io_device", "DISK_PLC", "address", "I77", "comment", "resurrected"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "Pump01_Run" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Empty(Assert.IsType<List<object>>(data["updated"]).Cast<object>().ToList());

            List<Dictionary<string, object>> rows = QueryTags(
                Args("name_pattern", "Pump01_Run", "include_deleted", true));
            Assert.Equal(2, rows.Count);
            Assert.True((bool)rows[0]["deleted"]); // the old logically-deleted row
            Assert.Equal("Pump run", rows[0]["comment"]);
            Assert.False((bool)rows[1]["deleted"]); // the resurrected live row
            Assert.Equal("resurrected", rows[1]["comment"]);
            Assert.Equal("INT", rows[1]["type"]);
            Assert.Equal(string.Empty, rows[1]["cluster"]); // create path: not merged from the deleted row
            Assert.Equal(string.Empty, rows[1]["equipment"]);
        }

        [Fact]
        public void Bulk_PatchNameExistingInOwnAndInclude_PatchesOwnRowOnly()
        {
            ToolResult result = Bulk(DomainTag("name", "DupTag", "comment", "patched main dup"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "DupTag" }, Assert.IsType<List<object>>(data["updated"]));
            Assert.Empty(Assert.IsType<List<object>>(data["created"]).Cast<object>().ToList());

            List<Dictionary<string, object>> rows = QueryTags(Args("name_pattern", "DupTag"));
            Assert.Equal(2, rows.Count);
            Assert.Equal(MainProject, rows[0]["source_project"]);
            Assert.Equal("patched main dup", rows[0]["comment"]);
            Assert.Equal(IncludeProject, rows[1]["source_project"]);
            Assert.Equal("include dup", rows[1]["comment"]);
            Assert.All(rows, r => Assert.True((bool)r["duplicate_in_chain"]));
        }

        [Fact]
        public void Bulk_DeletedIoDeviceRow_DoesNotSatisfyExistence()
        {
            string unitsPath = ProjectFile(MainProject, "units.DBF");
            DbfTableFile units = DbfTableFile.ReadFromFile(unitsPath);
            byte[] raw = units.CreateBlankRecordBytes();
            units.ApplyFieldValue(raw, units.FindField("SERVER"), "IOServer");
            units.ApplyFieldValue(raw, units.FindField("NAME"), "DEAD_DEV");
            DbfTableFile.SetRecordDeleted(raw, true);
            units.Records.Add(new DbfRecord(units.Records.Count, true, raw, units.DecodeRecord(raw)));
            File.WriteAllBytes(unitsPath, units.ToBytes());

            byte[] before = SnapshotMain();
            Dictionary<string, object> bad = ValidTag("DeadDeviceTag");
            bad["io_device"] = "DEAD_DEV";
            ToolResult result = Bulk(bad);
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(before, MainVariableBytes());
        }

        [Fact]
        public void Bulk_AmbiguousIoDeviceNameOnMultipleServers_AcceptedByName()
        {
            // Documented handling: the Variable Tag UNIT field carries no
            // SERVER qualifier, so any live units NAME match satisfies the
            // existence check even when the NAME exists on two servers.
            string unitsPath = ProjectFile(MainProject, "units.DBF");
            DbfTableFile units = DbfTableFile.ReadFromFile(unitsPath);
            byte[] raw = units.CreateBlankRecordBytes();
            units.ApplyFieldValue(raw, units.FindField("SERVER"), "OtherServer");
            units.ApplyFieldValue(raw, units.FindField("NAME"), "DISK_PLC");
            units.Records.Add(new DbfRecord(units.Records.Count, false, raw, units.DecodeRecord(raw)));
            File.WriteAllBytes(unitsPath, units.ToBytes());

            ToolResult result = Bulk(ValidTag("AmbiguousIoTag"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "AmbiguousIoTag" }, Assert.IsType<List<object>>(data["created"]));
        }

        // --------------------------------------------------------------
        // bulk_upsert_variable_tags: fail-all paths (bytes unchanged)
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_BadType_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag("BadTypeTag");
            bad["type"] = "FLOAT";
            ToolResult result = Bulk(ValidTag("GoodBeforeBadType"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "type");
                Assert.Equal(1, issue["row_index"]);
                Assert.Equal("BadTypeTag", issue["name"]);
                Assert.Contains("FLOAT", Convert.ToString(issue["message"]));
            });
            Assert.Empty(QueryTags(Args("name_pattern", "GoodBeforeBadType")));
        }

        [Fact]
        public void Bulk_MissingIoDevice_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag("BadIoTag");
            bad["io_device"] = "NoSuchDevice";
            ToolResult result = Bulk(ValidTag("GoodBeforeBadIo"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "io_device");
                Assert.Equal("io_device", issue["referenced_table"]);
            });
            Assert.Empty(QueryTags(Args("name_pattern", "GoodBeforeBadIo")));
        }

        [Fact]
        public void Bulk_MissingCluster_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag("BadClusterTag");
            bad["cluster"] = "NoSuchCluster";
            ToolResult result = Bulk(ValidTag("GoodBeforeBadCluster"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "cluster");
                Assert.Equal("cluster", issue["referenced_table"]);
            });
        }

        [Fact]
        public void Bulk_MissingEquipment_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag("BadEquipTag");
            bad["equipment"] = "NoSuch.Equip";
            ToolResult result = Bulk(ValidTag("GoodBeforeBadEquip"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "equipment");
                Assert.Equal("equipment", issue["referenced_table"]);
            });
        }

        [Fact]
        public void Bulk_BatchDuplicateName_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            ToolResult result = Bulk(ValidTag("DupBatchTag"), ValidTag("dupbatchtag"));
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.Duplicate, details =>
            {
                List<object> duplicates = Assert.IsType<List<object>>(details["duplicates"]);
                Dictionary<string, object> entry = Assert.Single(duplicates.Cast<Dictionary<string, object>>().ToList());
                Assert.Equal("batch_duplicate", entry["kind"]);
                Assert.Equal(new object[] { 0, 1 }, Assert.IsType<List<object>>(entry["row_indexes"]));
            });
        }

        [Fact]
        public void Bulk_IncludeOnlyDuplicate_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag("IncludeOnlyTag");
            ToolResult result = Bulk(ValidTag("GoodBeforeIncludeDup"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.Duplicate, details =>
            {
                List<object> duplicates = Assert.IsType<List<object>>(details["duplicates"]);
                Dictionary<string, object> entry = Assert.Single(
                    duplicates.Cast<Dictionary<string, object>>().ToList(),
                    d => Convert.ToString(d["kind"]) == "include_duplicate");
                Assert.Equal(
                    new object[] { IncludeProject },
                    Assert.IsType<List<object>>(entry["source_projects"]));
            });
        }

        [Fact]
        public void Bulk_UnknownField_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag("UnknownFieldTag");
            bad["unit"] = "DISK_PLC"; // DBF field name is not a domain field
            ToolResult result = Bulk(ValidTag("GoodBeforeUnknown"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "unit");
                Assert.Contains(
                    IssuesOf(details),
                    i => Convert.ToString(i["message"]).Contains("io_device"));
            });
        }

        [Fact]
        public void Bulk_OverflowName_FailsWholeBatchWithFieldOverflowAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag(new string('N', 80)); // NAME width is 79
            ToolResult result = Bulk(ValidTag("GoodBeforeOverflow"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "name");
                Assert.Equal("NAME", issue["dbf_field"]);
                Assert.Equal(79, issue["width"]);
                Assert.Equal(80, issue["byte_length"]);
                Assert.Equal(1, issue["row_index"]);
            });
        }

        [Fact]
        public void Bulk_NonNumericScaling_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidTag("BadScalingTag");
            bad["raw_zero"] = "abc";
            ToolResult result = Bulk(ValidTag("GoodBeforeScaling"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(
                    IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "raw_zero");
            });
        }

        // --------------------------------------------------------------
        // delete_variable_tags
        // --------------------------------------------------------------

        [Fact]
        public void Delete_Success_LogicalAllOrNothingWithBackupAndStaleIndexRemoval()
        {
            byte[] before = SnapshotMain();
            ToolResult result = Delete("pump01_run", "Tank_Level");
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "Pump01_Run", "Tank_Level" }, Assert.IsType<List<object>>(data["deleted"]));
            Assert.Equal(2, data["deleted_count"]);
            string operationId = (string)data["operation_id"];
            string backupPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "variable.NDX")));

            Assert.Empty(QueryTags(Args("name_pattern", "Pump01_Run")));
            List<Dictionary<string, object>> withDeleted = QueryTags(
                Args("include_deleted", true, "name_pattern", "Tank_Level"));
            Assert.True((bool)Assert.Single(withDeleted)["deleted"]);
        }

        [Fact]
        public void Delete_MissingName_FailsWholeBatchAndDeletesNothing()
        {
            SnapshotMain();
            ToolResult result = Delete("Pump01_Run", "NoSuchTag");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "NoSuchTag" }, Assert.IsType<List<object>>(details["missing_names"]));
            Assert.Equal(MainVariableBytesExpected, MainVariableBytes());
            Assert.Contains(QueryTags(), r => Convert.ToString(r["name"]) == "Pump01_Run");
        }

        [Fact]
        public void Delete_DuplicateInput_FailsValidationAndDeletesNothing()
        {
            SnapshotMain();
            ToolResult result = Delete("Pump01_Run", "pump01_run");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Contains(Assert.IsType<List<object>>(details["duplicates"]).Cast<Dictionary<string, object>>().ToList(),
                d => string.Equals(Convert.ToString(d["name"]), "Pump01_Run", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(MainVariableBytesExpected, MainVariableBytes());
            Assert.Contains(QueryTags(), r => Convert.ToString(r["name"]) == "Pump01_Run");
        }

        [Fact]
        public void Delete_IncludeOnlyName_IsMissingInOwnProject()
        {
            ToolResult result = Delete("IncludeOnlyTag");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal(
                new object[] { "IncludeOnlyTag" },
                Assert.IsType<List<object>>(ErrorDetailsOf(result)["missing_names"]));
        }

        // --------------------------------------------------------------
        // Write guards on bulk writes
        // --------------------------------------------------------------

        [Fact]
        public void BulkWriteGuards_StudioSystemAndLock_BlocksWithBytesUnchanged()
        {
            byte[] before = SnapshotMain();

            // Studio Lockout blocks the write; reads still work.
            _host.StudioRunning = true;
            ToolResult studio = Bulk(ValidTag("StudioBlockedTag"));
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            Assert.Equal(before, MainVariableBytes());
            Assert.True(Query().Ok);
            _host.StudioRunning = false;

            // System Project block precedes any directory resolution.
            ToolResult system = BulkFor("System", ValidTag("SystemBlockedTag"));
            Assert.False(system.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, system.Error.Code);
            ToolResult suffixed = BulkFor("Custom_Include", ValidTag("SystemBlockedTag"));
            Assert.False(suffixed.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, suffixed.Error.Code);
            Assert.Equal(before, MainVariableBytes());

            // Held per-Project write lock fails fast with owner info.
            string lockPath = Path.Combine(_locksDirectory, MainProject + ".lock");
            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=424242" + Environment.NewLine
                    + "timestamp=2026-12-11T10:00:00.0000000Z" + Environment.NewLine
                    + "project=" + MainProject + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult locked = Bulk(ValidTag("LockBlockedTag"));
                Assert.False(locked.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, locked.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(locked);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Equal(424242, details["owner_pid"]);
                Assert.Equal(before, MainVariableBytes());
                Assert.True(Query().Ok); // reads take no lock
            }

            // After release, the same write succeeds with a single backup.
            Dictionary<string, object> data = DataOf(Bulk(ValidTag("AfterLockReleaseTag")));
            Assert.Equal(new object[] { "AfterLockReleaseTag" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Contains(QueryTags(Args("name_pattern", "AfterLockReleaseTag")),
                r => Convert.ToString(r["name"]) == "AfterLockReleaseTag");
        }

        [Fact]
        public void Delete_StudioLockout_BlocksWithBytesUnchanged()
        {
            byte[] before = SnapshotMain();
            _host.StudioRunning = true;
            ToolResult result = Delete("Pump01_Run");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal(before, MainVariableBytes());
        }

        [Fact]
        public void BulkAndDelete_RuntimeLockout_BlocksWithBytesUnchanged()
        {
            byte[] before = SnapshotMain();
            _host.RuntimeRunning = true;

            ToolResult bulk = Bulk(ValidTag("RuntimeBlockedTag"));
            Assert.False(bulk.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, bulk.Error.Code);
            Assert.Equal("runtime_lockout", bulk.Error.WireCode);
            Dictionary<string, object> bulkDetails = ErrorDetailsOf(bulk);
            Assert.Equal(MainProject, bulkDetails["project_name"]);
            Assert.Equal("runtime_running", bulkDetails["reason"]);
            Assert.Equal(before, MainVariableBytes());

            ToolResult deleted = Delete("Pump01_Run");
            Assert.False(deleted.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, deleted.Error.Code);
            Assert.Equal("runtime_lockout", deleted.Error.WireCode);
            Assert.Equal(before, MainVariableBytes());

            // Reads still work and no backup was taken for the blocked writes.
            Assert.True(Query().Ok);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, MainProject)));
        }
    }
}
