using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for the Equipment tools (<c>query_equipment</c>,
    /// <c>bulk_upsert_equipment</c>, <c>delete_equipment</c>) through the
    /// dispatch boundary against temp copies of the captured
    /// minimal-project fixture (full Example equip/variable/cluster/eqtype
    /// tables), with a Main -&gt; Include -&gt; Sub include chain. The real
    /// install is never written to; every mutation happens on temp copies.
    /// </summary>
    public sealed class EquipmentToolTests : IDisposable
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

        public EquipmentToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpEquipmentTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildSmallProjects();

            // Stale index placeholders: successful writes must remove them.
            File.WriteAllBytes(ProjectFile(MainProject, "equip.NDX"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(ProjectFile(MainProject, "variable.NDX"), new byte[] { 4, 5, 6 });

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
            _registry.Register(QueryEquipmentTool.CreateDefinition());
            _registry.Register(BulkUpsertEquipmentTool.CreateDefinition());
            _registry.Register(DeleteEquipmentTool.CreateDefinition());
            // Registered only so forced-cascade tests can re-query Variable
            // Tags through the public boundary after the cascade.
            _registry.Register(QueryVariableTagsTool.CreateDefinition());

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

            // MainProj: Cluster1 only; eqtype Tank/Drive/Valve; a Plant
            // hierarchy with tags linked at Pump01 and at its Motor child,
            // a tag-linked childless Solo, a tag-free Greenhouse subtree,
            // a DupEquip duplicated in IncludeProj, and a bare row with
            // blank cluster/type. Includes IncludeProj.
            string mainDir = ProjectDir(MainProject);
            CopyCapturedTables(mainDir, fixture);
            RewriteTable(mainDir, "eqtype.DBF",
                EqTypeRow("Tank"), EqTypeRow("Drive"), EqTypeRow("Valve"));
            RewriteTable(mainDir, "equip.DBF",
                EquipRow("Plant", "Cluster1", "Tank", "", "Site A", "main plant"),
                EquipRow("Plant.Area1", "Cluster1", "Tank", "", "", "main area"),
                EquipRow("Plant.Area1.Pump01", "Cluster1", "Drive", "", "Room B", "main pump"),
                EquipRow("Plant.Area1.Pump01.Motor", "Cluster1", "Drive", "", "", "motor"),
                EquipRow("Plant.Area1.Pump02", "Cluster1", "Drive", "", "", "pump2"),
                EquipRow("Solo", "Cluster1", "Valve", "", "", "solo root"),
                EquipRow("Greenhouse", "Cluster1", "Tank", "", "", "greenhouse"),
                EquipRow("Greenhouse.Bay1", "Cluster1", "Tank", "Bay", "", "bay1"),
                EquipRow("DupEquip", "Cluster1", "Tank", "", "", "main dup"),
                EquipRow("BareEquip", "", "", "", "", "bare"));
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_RunTag", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Area1.Pump01", "On", "pump run tag"),
                VarRow("MotorTag", "REAL", "DISK_PLC", "I1", "Cluster1", "Plant.Area1.Pump01.Motor", "", "motor tag"),
                VarRow("SoloTag", "DIGITAL", "DISK_PLC", "D2", "Cluster1", "Solo", "", "solo tag"),
                VarRow("AreaTag", "INT", "DISK_PLC", "I2", "Cluster1", "Plant.Area1", "", "area tag"),
                VarRow("FreeTag", "INT", "DISK_PLC", "I3", "Cluster1", "", "", "free tag"));
            WriteIncludeDbf(mainDir, IncludeProject);

            // IncludeProj: chain-only references (IncludeCluster / IncType /
            // IncEquip live ONLY here), includes SubProj.
            string includeDir = ProjectDir(IncludeProject);
            CopyCapturedTables(includeDir, fixture);
            RewriteTable(includeDir, "cluster.DBF",
                Row(Tuple.Create("NAME", "IncludeCluster")));
            RewriteTable(includeDir, "eqtype.DBF",
                EqTypeRow("IncType"), EqTypeRow("Tank"));
            RewriteTable(includeDir, "equip.DBF",
                EquipRow("IncEquip", "IncludeCluster", "IncType", "", "", "include root"),
                EquipRow("IncEquip.Area", "IncludeCluster", "IncType", "", "", "include area"),
                EquipRow("DupEquip", "IncludeCluster", "IncType", "", "", "include dup"),
                EquipRow("IncludeOnlyEquip", "IncludeCluster", "", "", "", "include only"));
            RewriteTable(includeDir, "variable.DBF",
                VarRow("IncTag", "DIGITAL", "DISK_PLC", "D9", "IncludeCluster", "IncEquip.Area", "", "include tag"));
            WriteIncludeDbf(includeDir, SubProject);

            // SubProj: transitive references (SubCluster / SubType / SubRoot
            // live ONLY here), no outgoing includes.
            string subDir = ProjectDir(SubProject);
            CopyCapturedTables(subDir, fixture);
            RewriteTable(subDir, "cluster.DBF",
                Row(Tuple.Create("NAME", "SubCluster")));
            RewriteTable(subDir, "eqtype.DBF",
                EqTypeRow("SubType"));
            RewriteTable(subDir, "equip.DBF",
                EquipRow("SubRoot", "SubCluster", "SubType", "", "", "sub root"),
                EquipRow("SubRoot.Deep", "SubCluster", "SubType", "", "", "sub deep"));
            RewriteTable(subDir, "variable.DBF",
                VarRow("SubTag", "DIGITAL", "DISK_PLC", "D11", "SubCluster", "SubRoot", "", "sub tag"));
            WriteIncludeDbf(subDir);
        }

        private static void CopyCapturedTables(string projectDirectory, string fixtureDirectory)
        {
            Directory.CreateDirectory(projectDirectory);
            foreach (string fileName in new[] { "cluster.DBF", "units.DBF", "equip.DBF", "variable.DBF", "eqtype.DBF" })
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

        private static Dictionary<string, string> EquipRow(
            string name, string cluster, string type, string area, string location, string comment)
        {
            return Row(
                Tuple.Create("NAME", name),
                Tuple.Create("CLUSTER", cluster),
                Tuple.Create("TYPE", type),
                Tuple.Create("AREA", area),
                Tuple.Create("LOCATION", location),
                Tuple.Create("COMMENT", comment));
        }

        private static Dictionary<string, string> EqTypeRow(string name)
        {
            return Row(
                Tuple.Create("NAME", name),
                Tuple.Create("TEMPLATE", name + ".xml"),
                Tuple.Create("COMMENT", string.Empty));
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

        private byte[] MainEquipBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "equip.DBF"));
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

        private static List<Dictionary<string, object>> RowsOf(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["equipment"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static List<string> NamesOf(List<Dictionary<string, object>> rows)
        {
            return rows.Select(r => Convert.ToString(r["name"])).ToList();
        }

        private static Dictionary<string, object> FindEquip(List<Dictionary<string, object>> rows, string name)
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

            return Call("query_equipment", args);
        }

        private List<Dictionary<string, object>> QueryEquip(Dictionary<string, object> extra = null)
        {
            return RowsOf(DataOf(Query(extra)));
        }

        private List<string> QueryTagNames(string namePattern)
        {
            Dictionary<string, object> data = DataOf(Call("query_variable_tags",
                Args("project_name", MainProject, "name_pattern", namePattern)));
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["tags"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows.Select(r => Convert.ToString(r["name"])).ToList();
        }

        private static Dictionary<string, object> DomainEquip(params object[] nameValues)
        {
            return Args(nameValues);
        }

        private static Dictionary<string, object> ValidEquip(string name)
        {
            return DomainEquip(
                "name", name, "cluster", "Cluster1", "type", "Tank", "comment", "valid " + name);
        }

        private ToolResult Bulk(params Dictionary<string, object>[] equipment)
        {
            return BulkFor(MainProject, equipment);
        }

        private ToolResult BulkFor(string projectName, params Dictionary<string, object>[] equipment)
        {
            List<object> equipList = equipment.Select(e => (object)e).ToList();
            return Call("bulk_upsert_equipment", Args("project_name", projectName, "equipment", equipList));
        }

        private ToolResult Delete(params string[] names)
        {
            return DeleteCall(false, names);
        }

        private ToolResult DeleteForce(params string[] names)
        {
            return DeleteCall(true, names);
        }

        private ToolResult DeleteCall(bool force, params string[] names)
        {
            List<object> nameList = names.Select(n => (object)n).ToList();
            return Call("delete_equipment",
                Args("project_name", MainProject, "names", nameList, "force", force));
        }

        // Captured at the start of each fail-all arrange via SnapshotMain().
        private byte[] MainEquipBytesExpected;
        private byte[] MainVariableBytesExpected;

        private byte[] SnapshotMain()
        {
            MainEquipBytesExpected = MainEquipBytes();
            MainVariableBytesExpected = MainVariableBytes();
            return MainEquipBytesExpected;
        }

        private void AssertBytesUnchanged()
        {
            Assert.Equal(MainEquipBytesExpected, MainEquipBytes());
            Assert.Equal(MainVariableBytesExpected, MainVariableBytes());
        }

        private void AssertBulkFailsAndBytesUnchanged(
            ToolResult result,
            ToolErrorCode expectedCode,
            Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            AssertBytesUnchanged();
            if (checkDetails != null)
            {
                checkDetails(ErrorDetailsOf(result));
            }
        }

        // --------------------------------------------------------------
        // Fixture capture evidence
        // --------------------------------------------------------------

        [Fact]
        public void Fixture_FullEquipAndEqTypeTables_CapturedIdentityTypesAndParents()
        {
            string fixture = LocateFixtureDirectory();
            DbfTableFile equip = DbfTableFile.ReadFromFile(Path.Combine(fixture, "equip.DBF"));
            List<DbfRecord> live = equip.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(182, live.Count);
            Assert.Equal(182, live.Select(r => Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()).Distinct().Count());
            Assert.Equal(254, equip.FindField("NAME").Width);
            Assert.Equal(16, equip.FindField("CLUSTER").Width);
            Assert.Equal(254, equip.FindField("TYPE").Width);
            Assert.Equal(16, equip.FindField("AREA").Width);
            Assert.Equal(254, equip.FindField("LOCATION").Width);
            Assert.Equal(254, equip.FindField("COMMENT").Width);
            // CLUSTER is one-valued in the fixture; TYPE is free text with
            // 22 distinct values incl. blank (5 blank rows).
            Assert.Single(live.Select(r => Convert.ToString(r.Values["CLUSTER"]).Trim()).Distinct());
            Assert.Equal(5, live.Count(r => string.IsNullOrWhiteSpace(Convert.ToString(r.Values["TYPE"]))));
            Assert.Equal(22, live.Select(r => Convert.ToString(r.Values["TYPE"]).Trim()).Distinct().Count());

            DbfTableFile eqType = DbfTableFile.ReadFromFile(Path.Combine(fixture, "eqtype.DBF"));
            List<DbfRecord> liveTypes = eqType.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(21, liveTypes.Count);
            Assert.Equal(254, eqType.FindField("NAME").Width);
            HashSet<string> eqTypeNames = new HashSet<string>(
                liveTypes.Select(r => Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()));
            Assert.Equal(21, eqTypeNames.Count);

            // Every non-blank equip TYPE in the captured Example data is a
            // live eqtype NAME (the frozen type-existence rule).
            HashSet<string> equipTypes = new HashSet<string>(
                live.Where(r => !string.IsNullOrWhiteSpace(Convert.ToString(r.Values["TYPE"])))
                    .Select(r => Convert.ToString(r.Values["TYPE"]).Trim().ToUpperInvariant()));
            Assert.Equal(21, equipTypes.Count);
            Assert.True(equipTypes.IsSubsetOf(eqTypeNames), "Captured equip TYPE values must all exist in captured eqtype NAME values.");

            // Shipped demo data does not always contain parent rows in the
            // same project (47 of 182 names lack a proper-prefix row).
            HashSet<string> namesUpper = new HashSet<string>(
                live.Select(r => Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()));
            int missingParent = 0;
            foreach (string name in namesUpper)
            {
                string[] parts = name.Split('.');
                for (int i = 1; i < parts.Length; i++)
                {
                    if (!namesUpper.Contains(string.Join(".", parts.Take(i))))
                    {
                        missingParent++;
                        break;
                    }
                }
            }

            Assert.Equal(47, missingParent);
        }

        [Fact]
        public void Tools_AreRegisteredWithExpectedNames()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("query_equipment", names);
            Assert.Contains("bulk_upsert_equipment", names);
            Assert.Contains("delete_equipment", names);
        }

        // --------------------------------------------------------------
        // query_equipment
        // --------------------------------------------------------------

        [Fact]
        public void Query_ChainOrderSourceAnnotationAndDuplicateFlag()
        {
            Dictionary<string, object> data = DataOf(Query());
            List<Dictionary<string, object>> rows = RowsOf(data);
            Assert.Equal(16, data["total_count"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject, SubProject },
                Assert.IsType<List<object>>(data["chain_projects"]));

            Assert.Equal(
                new[]
                {
                    "BareEquip", "DupEquip", "Greenhouse", "Greenhouse.Bay1", "Plant", "Plant.Area1",
                    "Plant.Area1.Pump01", "Plant.Area1.Pump01.Motor", "Plant.Area1.Pump02", "Solo",
                    "DupEquip", "IncEquip", "IncEquip.Area", "IncludeOnlyEquip",
                    "SubRoot", "SubRoot.Deep"
                },
                NamesOf(rows));
            Assert.All(rows.Take(10), r => Assert.Equal(MainProject, r["source_project"]));
            Assert.All(rows.Skip(10).Take(4), r => Assert.Equal(IncludeProject, r["source_project"]));
            Assert.All(rows.Skip(14), r => Assert.Equal(SubProject, r["source_project"]));

            List<Dictionary<string, object>> dups = rows
                .Where(r => string.Equals(Convert.ToString(r["name"]), "DupEquip", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(2, dups.Count);
            Assert.All(dups, r => Assert.True((bool)r["duplicate_in_chain"]));
            Assert.All(rows.Where(r => !string.Equals(Convert.ToString(r["name"]), "DupEquip", StringComparison.OrdinalIgnoreCase)),
                r => Assert.False((bool)r["duplicate_in_chain"]));

            Dictionary<string, object> pump = FindEquip(rows, "Plant.Area1.Pump01");
            Assert.Equal("Cluster1", pump["cluster"]);
            Assert.Equal("Drive", pump["type"]);
            Assert.Equal("Room B", pump["location"]);
            Assert.Equal("main pump", pump["comment"]);
        }

        [Fact]
        public void Query_Filters_ExactClusterTypeAndCombined()
        {
            Assert.Equal(
                new[]
                {
                    "DupEquip", "Greenhouse", "Greenhouse.Bay1", "Plant", "Plant.Area1",
                    "Plant.Area1.Pump01", "Plant.Area1.Pump01.Motor", "Plant.Area1.Pump02", "Solo"
                },
                NamesOf(QueryEquip(Args("cluster", "cluster1"))));

            Assert.Equal(
                new[] { "DupEquip", "IncEquip", "IncEquip.Area", "IncludeOnlyEquip" },
                NamesOf(QueryEquip(Args("cluster", "IncludeCluster"))));

            Assert.Equal(
                new[] { "Plant.Area1.Pump01", "Plant.Area1.Pump01.Motor", "Plant.Area1.Pump02" },
                NamesOf(QueryEquip(Args("type", "drive"))));

            Assert.Equal(
                new[] { "DupEquip", "Greenhouse", "Greenhouse.Bay1", "Plant", "Plant.Area1" },
                NamesOf(QueryEquip(Args("type", "TANK"))));

            Assert.Equal(
                new[] { "Plant.Area1.Pump01", "Plant.Area1.Pump01.Motor", "Plant.Area1.Pump02" },
                NamesOf(QueryEquip(Args("cluster", "Cluster1", "type", "Drive"))));

            Assert.Equal(
                new[] { "SubRoot", "SubRoot.Deep" },
                NamesOf(QueryEquip(Args("cluster", "subcluster"))));
        }

        [Fact]
        public void Query_NamePattern_SubstringAndWildcards()
        {
            Assert.Equal(
                new[] { "Plant.Area1.Pump01", "Plant.Area1.Pump01.Motor", "Plant.Area1.Pump02" },
                NamesOf(QueryEquip(Args("name_pattern", "pump"))));

            Assert.Equal(
                new[] { "Plant.Area1.Pump01", "Plant.Area1.Pump02" },
                NamesOf(QueryEquip(Args("name_pattern", "Plant.Area1.Pump0?"))));

            Assert.Equal(
                new[] { "IncEquip", "IncEquip.Area", "IncludeOnlyEquip" },
                NamesOf(QueryEquip(Args("name_pattern", "INC*"))));
        }

        [Fact]
        public void Query_Pagination_TotalTruncatedOffsetAndLimitClamp()
        {
            Dictionary<string, object> first = DataOf(Query(Args("limit", 2, "offset", 0)));
            Assert.Equal(16, first["total_count"]);
            Assert.True((bool)first["truncated"]);
            Assert.Equal(new[] { "BareEquip", "DupEquip" }, NamesOf(RowsOf(first)));

            Dictionary<string, object> last = DataOf(Query(Args("limit", 2, "offset", 15)));
            Assert.Equal(16, last["total_count"]);
            Assert.False((bool)last["truncated"]);
            Assert.Equal(new[] { "SubRoot.Deep" }, NamesOf(RowsOf(last)));

            Dictionary<string, object> clamped = DataOf(Query(Args("limit", 99999)));
            Assert.Equal(5000, clamped["limit"]);
            Assert.Equal(16, RowsOf(clamped).Count);
            Assert.False((bool)clamped["truncated"]);

            Dictionary<string, object> beyond = DataOf(Query(Args("limit", 5, "offset", 100)));
            Assert.Equal(16, beyond["total_count"]);
            Assert.Empty(RowsOf(beyond));
            Assert.False((bool)beyond["truncated"]);

            ToolResult negative = Query(Args("limit", -1));
            Assert.False(negative.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, negative.Error.Code);
        }

        [Fact]
        public void Query_BrokenInclude_WarnsAndResolvableResultsIntact()
        {
            WriteIncludeDbf(ProjectDir(MainProject), IncludeProject, "NoSuchLib");

            ToolResult result = Query();
            Dictionary<string, object> data = DataOf(result);
            Assert.Contains(result.Warnings, w => w.StartsWith("include_chain_broken", StringComparison.Ordinal) && w.Contains("NoSuchLib"));
            Assert.Equal(16, data["total_count"]);
            Assert.Contains(RowsOf(data), r => Convert.ToString(r["name"]) == "Plant");
            Assert.Contains(RowsOf(data), r => Convert.ToString(r["source_project"]) == SubProject);
        }

        [Fact]
        public void Query_CircularInclude_WarnsOnceAndDoesNotLoopOrDuplicateSearch()
        {
            WriteIncludeDbf(ProjectDir(IncludeProject), MainProject);

            ToolResult result = Query();
            Dictionary<string, object> data = DataOf(result);
            Assert.Contains(result.Warnings, w => w.StartsWith("include_chain_circular", StringComparison.Ordinal));
            Assert.Equal(14, data["total_count"]); // Main (10) + Include (4); Sub not reached
            Assert.Equal(1, RowsOf(data).Count(r => Convert.ToString(r["name"]) == "Plant"));
        }

        [Fact]
        public void Query_IncludeDeleted_FlagsDeletedRowsOnlyWhenRequested()
        {
            DataOf(Delete("Plant.Area1.Pump02"));

            Assert.Empty(QueryEquip(Args("name_pattern", "Pump02")));
            List<Dictionary<string, object>> withDeleted = QueryEquip(
                Args("name_pattern", "Pump02", "include_deleted", true));
            Dictionary<string, object> row = Assert.Single(withDeleted);
            Assert.True((bool)row["deleted"]);

            List<Dictionary<string, object>> all = QueryEquip(Args("include_deleted", true));
            Assert.False((bool)FindEquip(all, "Plant")["deleted"]);
        }

        [Fact]
        public void Query_UnknownProject_ReturnsNotFound()
        {
            ToolResult result = Query(projectName: "NoSuchProject");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        // --------------------------------------------------------------
        // bulk_upsert_equipment: success paths
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_CreateHierarchyWithParentsLaterInBatch_PersistedAndRequeried()
        {
            byte[] before = SnapshotMain();
            Assert.True(File.Exists(ProjectFile(MainProject, "equip.NDX")));

            ToolResult result = Bulk(
                DomainEquip(
                    "name", "NewPlant.Child.GrandChild", "cluster", "Cluster1", "type", "Drive",
                    "area", "A1", "location", "Bay 9", "comment", "grandchild"),
                DomainEquip(
                    "name", "NewPlant.Child", "cluster", "IncludeCluster", "type", "IncType",
                    "comment", "child via chain cluster/type"),
                DomainEquip(
                    "name", "NewPlant", "cluster", "Cluster1", "type", "Tank", "comment", "new root"));

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(
                new object[] { "NewPlant.Child.GrandChild", "NewPlant.Child", "NewPlant" },
                Assert.IsType<List<object>>(data["created"]));
            Assert.Empty(Assert.IsType<List<object>>(data["updated"]).Cast<object>().ToList());
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            string backupPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "equip.NDX")));
            Assert.Equal(MainVariableBytesExpected, MainVariableBytes());

            string backupDir = Path.Combine(_backupsDirectory, MainProject);
            Assert.Single(Directory.GetFiles(backupDir, "equip.DBF.*.bak"));

            Dictionary<string, object> grandChild = FindEquip(
                QueryEquip(Args("name_pattern", "GrandChild")), "NewPlant.Child.GrandChild");
            Assert.Equal("Drive", grandChild["type"]);
            Assert.Equal("A1", grandChild["area"]);
            Assert.Equal("Bay 9", grandChild["location"]);
            Assert.Equal(MainProject, grandChild["source_project"]);

            Dictionary<string, object> child = FindEquip(
                QueryEquip(Args("name_pattern", "NewPlant.Child")), "NewPlant.Child");
            Assert.Equal("IncludeCluster", child["cluster"]);
            Assert.Equal("IncType", child["type"]);
        }

        [Fact]
        public void Bulk_ParentFromIncludeChain_Passes()
        {
            ToolResult result = Bulk(DomainEquip(
                "name", "IncEquip.Area.NewChild", "cluster", "SubCluster", "type", "SubType",
                "comment", "child of include parent"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "IncEquip.Area.NewChild" }, Assert.IsType<List<object>>(data["created"]));

            Dictionary<string, object> row = FindEquip(
                QueryEquip(Args("name_pattern", "NewChild")), "IncEquip.Area.NewChild");
            Assert.Equal("SubCluster", row["cluster"]);
            Assert.Equal("SubType", row["type"]);
            Assert.Equal(MainProject, row["source_project"]);
        }

        [Fact]
        public void Bulk_PatchAndExplicitClear_PersistedAndRequeried()
        {
            SnapshotMain();

            ToolResult result = Bulk(
                DomainEquip("name", "Plant.Area1.Pump01", "comment", "patched pump", "location", ""),
                DomainEquip("name", "Plant.Area1.Pump02", "type", ""));

            Dictionary<string, object> data = DataOf(result);
            Assert.Empty(Assert.IsType<List<object>>(data["created"]).Cast<object>().ToList());
            Assert.Equal(
                new object[] { "Plant.Area1.Pump01", "Plant.Area1.Pump02" },
                Assert.IsType<List<object>>(data["updated"]));

            Dictionary<string, object> patched = FindEquip(
                QueryEquip(Args("name_pattern", "Pump01")), "Plant.Area1.Pump01");
            Assert.Equal("patched pump", patched["comment"]);
            Assert.Equal(string.Empty, patched["location"]); // explicit clear
            Assert.Equal("Cluster1", patched["cluster"]); // omitted keeps existing
            Assert.Equal("Drive", patched["type"]); // omitted keeps existing

            Dictionary<string, object> clearedType = FindEquip(
                QueryEquip(Args("name_pattern", "Pump02")), "Plant.Area1.Pump02");
            Assert.Equal(string.Empty, clearedType["type"]); // explicit clear; blank type allowed
        }

        [Fact]
        public void Bulk_OmittedClusterAndTypeOnCreate_DefaultToBlank()
        {
            // Consistent with Variable Tags: omitted-on-create means blank,
            // and blank cluster/type are both allowed.
            ToolResult result = Bulk(DomainEquip("name", "Plant.BareChild", "comment", "bare child"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "Plant.BareChild" }, Assert.IsType<List<object>>(data["created"]));

            Dictionary<string, object> row = FindEquip(
                QueryEquip(Args("name_pattern", "BareChild")), "Plant.BareChild");
            Assert.Equal(string.Empty, row["cluster"]);
            Assert.Equal(string.Empty, row["type"]);
        }

        [Fact]
        public void Bulk_ResurrectAfterLogicalDelete_TakesCreatePath()
        {
            DataOf(Delete("Plant.Area1.Pump02"));

            ToolResult result = Bulk(DomainEquip("name", "Plant.Area1.Pump02", "comment", "resurrected"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "Plant.Area1.Pump02" }, Assert.IsType<List<object>>(data["created"]));
            Assert.Empty(Assert.IsType<List<object>>(data["updated"]).Cast<object>().ToList());

            List<Dictionary<string, object>> rows = QueryEquip(
                Args("name_pattern", "Pump02", "include_deleted", true));
            Assert.Equal(2, rows.Count);
            Assert.True((bool)rows[0]["deleted"]); // the old logically-deleted row
            Assert.False((bool)rows[1]["deleted"]); // the resurrected live row
            Assert.Equal("resurrected", rows[1]["comment"]);
            Assert.Equal(string.Empty, rows[1]["cluster"]); // create path: not merged from the deleted row
        }

        // --------------------------------------------------------------
        // bulk_upsert_equipment: fail-all paths (bytes unchanged)
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_MissingParent_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidEquip("NoParent.Child");
            ToolResult result = Bulk(ValidEquip("Plant.GoodSibling"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["missing_parent"]) == "NoParent");
                Assert.Equal("name", issue["field"]);
                Assert.Equal("NoParent.Child", issue["name"]);
            });
            Assert.Empty(QueryEquip(Args("name_pattern", "GoodSibling")));
        }

        [Fact]
        public void Bulk_MissingCluster_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidEquip("Plant.BadClusterChild");
            bad["cluster"] = "NoSuchCluster";
            ToolResult result = Bulk(ValidEquip("Plant.GoodBeforeBadCluster"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "cluster");
                Assert.Equal("cluster", issue["referenced_table"]);
            });
        }

        [Fact]
        public void Bulk_TypeAbsentFromEqType_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidEquip("Plant.BadTypeChild");
            bad["type"] = "NoSuchType";
            ToolResult result = Bulk(ValidEquip("Plant.GoodBeforeBadType"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "type");
                Assert.Equal("equipment_type", issue["referenced_table"]);
                Assert.Equal("eqtype.DBF", issue["referenced_dbf_file"]);
                Assert.Contains("NoSuchType", Convert.ToString(issue["message"]));
            });
            Assert.Empty(QueryEquip(Args("name_pattern", "GoodBeforeBadType")));
        }

        [Fact]
        public void Bulk_BatchDuplicateName_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            ToolResult result = Bulk(ValidEquip("Plant.DupBatchChild"), ValidEquip("plant.dupbatchchild"));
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
            Dictionary<string, object> bad = ValidEquip("IncludeOnlyEquip");
            ToolResult result = Bulk(ValidEquip("Plant.GoodBeforeIncludeDup"), bad);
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
        public void Bulk_EmptySegmentNames_FailWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            foreach (string badName in new[] { ".Plant.Child", "Plant..Child", "Plant.Child." })
            {
                Dictionary<string, object> bad = ValidEquip(badName);
                ToolResult result = Bulk(bad);
                AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
                {
                    Assert.Contains(
                        IssuesOf(details),
                        i => Convert.ToString(i["field"]) == "name"
                            && Convert.ToString(i["message"]).Contains("empty dot-segment"));
                });
            }
        }

        [Fact]
        public void Bulk_OverflowName_FailsWholeBatchWithFieldOverflowAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidEquip(new string('N', 255)); // NAME width is 254
            ToolResult result = Bulk(ValidEquip("Plant.GoodBeforeOverflow"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(
                    IssuesOf(details), i => Convert.ToString(i["field"]) == "name");
                Assert.Equal("NAME", issue["dbf_field"]);
                Assert.Equal(254, issue["width"]);
                Assert.Equal(255, issue["byte_length"]);
                Assert.Equal(1, issue["row_index"]);
            });
        }

        [Fact]
        public void Bulk_UnknownField_FailsWholeBatchAndBytesUnchanged()
        {
            SnapshotMain();
            Dictionary<string, object> bad = ValidEquip("Plant.UnknownFieldChild");
            bad["custom1"] = "not-a-domain-field";
            ToolResult result = Bulk(ValidEquip("Plant.GoodBeforeUnknown"), bad);
            AssertBulkFailsAndBytesUnchanged(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "custom1");
                Assert.Contains(
                    IssuesOf(details),
                    i => Convert.ToString(i["message"]).Contains("comment"));
            });
        }

        // --------------------------------------------------------------
        // delete_equipment
        // --------------------------------------------------------------

        [Fact]
        public void Delete_BlockedByChildEquipment_ListsChildrenSeparateFromTags()
        {
            SnapshotMain();
            ToolResult result = Delete("Greenhouse");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.DependentRecordsExist, result.Error.Code);
            AssertBytesUnchanged();

            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "Greenhouse.Bay1" }, Assert.IsType<List<object>>(details["child_equipment"]));
            Assert.Empty(Assert.IsType<List<object>>(details["linked_variable_tags"]));
            Dictionary<string, object> dependents = Assert.IsType<Dictionary<string, object>>(details["dependents"]);
            Assert.Equal(new object[] { "Greenhouse.Bay1" }, Assert.IsType<List<object>>(dependents["equipment"]));
            Assert.Empty(Assert.IsType<List<object>>(dependents["variable_tags"]));

            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Greenhouse");
            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Greenhouse.Bay1");
        }

        [Fact]
        public void Delete_BlockedByLinkedVariableTags_ListsTagsSeparateFromChildren()
        {
            SnapshotMain();
            ToolResult result = Delete("Solo");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.DependentRecordsExist, result.Error.Code);
            AssertBytesUnchanged();

            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Empty(Assert.IsType<List<object>>(details["child_equipment"]));
            Assert.Equal(new object[] { "SoloTag" }, Assert.IsType<List<object>>(details["linked_variable_tags"]));
            Dictionary<string, object> dependents = Assert.IsType<Dictionary<string, object>>(details["dependents"]);
            Assert.Empty(Assert.IsType<List<object>>(dependents["equipment"]));
            Assert.Equal(new object[] { "SoloTag" }, Assert.IsType<List<object>>(dependents["variable_tags"]));
        }

        [Fact]
        public void Delete_ForcedCascade_DeletesSubtreeAndLinkedTagsInOneBatch()
        {
            byte[] equipBefore = SnapshotMain();
            byte[] variableBefore = MainVariableBytesExpected;

            ToolResult result = DeleteForce("plant.area1.pump01");
            Dictionary<string, object> data = DataOf(result);

            Assert.Equal(new object[] { "Plant.Area1.Pump01" }, Assert.IsType<List<object>>(data["deleted"]));
            Assert.Equal(1, data["deleted_count"]);
            Assert.Equal(
                new object[] { "Plant.Area1.Pump01.Motor", "Plant.Area1.Pump01" },
                Assert.IsType<List<object>>(data["deleted_equipment"]));
            Assert.Equal(2, data["deleted_equipment_count"]);
            Assert.Equal(
                new object[] { "MotorTag", "Pump01_RunTag" },
                Assert.IsType<List<object>>(data["deleted_variable_tags"]));
            Assert.Equal(2, data["deleted_variable_tags_count"]);

            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            List<string> backups = Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList();
            Assert.Equal(2, backups.Count);
            Assert.Contains(backups, b => Path.GetFileName(b).StartsWith("equip.DBF", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(backups, b => Path.GetFileName(b).StartsWith("variable.DBF", StringComparison.OrdinalIgnoreCase));
            foreach (string backupPath in backups)
            {
                Assert.True(File.Exists(backupPath));
                Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            }

            Assert.Equal(equipBefore, File.ReadAllBytes(backups.Single(b => Path.GetFileName(b).StartsWith("equip.DBF", StringComparison.OrdinalIgnoreCase))));
            Assert.Equal(variableBefore, File.ReadAllBytes(backups.Single(b => Path.GetFileName(b).StartsWith("variable.DBF", StringComparison.OrdinalIgnoreCase))));
            Assert.False(File.Exists(ProjectFile(MainProject, "equip.NDX")));
            Assert.False(File.Exists(ProjectFile(MainProject, "variable.NDX")));

            // Descendants gone via re-query; ancestors and sibling intact.
            Assert.Empty(QueryEquip(Args("name_pattern", "Pump01")));
            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Plant");
            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Plant.Area1");
            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Plant.Area1.Pump02");

            List<Dictionary<string, object>> withDeleted = QueryEquip(
                Args("name_pattern", "Pump01", "include_deleted", true));
            Assert.Equal(2, withDeleted.Count);
            Assert.All(withDeleted, r => Assert.True((bool)r["deleted"]));

            // Linked tags gone via re-query; the tag on the surviving
            // ancestor equipment remains.
            Assert.Empty(QueryTagNames("Pump01_RunTag"));
            Assert.Empty(QueryTagNames("MotorTag"));
            Assert.Equal(new object[] { "AreaTag" }, QueryTagNames("AreaTag").Cast<object>().ToList());
        }

        [Fact]
        public void Delete_PlainLeaf_SucceedsWithEquipOnlyBackup()
        {
            byte[] equipBefore = SnapshotMain();

            ToolResult result = Delete("Greenhouse.Bay1");
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new object[] { "Greenhouse.Bay1" }, Assert.IsType<List<object>>(data["deleted"]));
            Assert.Equal(1, data["deleted_count"]);
            Assert.Equal(new object[] { "Greenhouse.Bay1" }, Assert.IsType<List<object>>(data["deleted_equipment"]));
            Assert.Empty(Assert.IsType<List<object>>(data["deleted_variable_tags"]));

            string backupPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(equipBefore, File.ReadAllBytes(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "equip.NDX")));
            Assert.True(File.Exists(ProjectFile(MainProject, "variable.NDX")));

            Assert.Empty(QueryEquip(Args("name_pattern", "Bay1")));
            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Greenhouse");
        }

        [Fact]
        public void Delete_MissingName_FailsWholeBatchAndDeletesNothing()
        {
            SnapshotMain();
            ToolResult result = Delete("Greenhouse.Bay1", "NoSuchEquip");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(new object[] { "NoSuchEquip" }, Assert.IsType<List<object>>(details["missing_names"]));
            AssertBytesUnchanged();
            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Greenhouse.Bay1");
        }

        [Fact]
        public void Delete_DuplicateInput_FailsValidationAndDeletesNothing()
        {
            SnapshotMain();
            ToolResult result = Delete("Solo", "solo");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Contains(Assert.IsType<List<object>>(details["duplicates"]).Cast<Dictionary<string, object>>().ToList(),
                d => string.Equals(Convert.ToString(d["name"]), "Solo", StringComparison.OrdinalIgnoreCase));
            AssertBytesUnchanged();
            Assert.Contains(QueryEquip(), r => Convert.ToString(r["name"]) == "Solo");
        }

        [Fact]
        public void Delete_IncludeOnlyName_IsNotFoundInOwnProject()
        {
            SnapshotMain();
            ToolResult result = Delete("IncludeOnlyEquip");
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal(
                new object[] { "IncludeOnlyEquip" },
                Assert.IsType<List<object>>(ErrorDetailsOf(result)["missing_names"]));
            AssertBytesUnchanged();
        }

        // --------------------------------------------------------------
        // Write guards on bulk writes
        // --------------------------------------------------------------

        [Fact]
        public void BulkWriteGuards_StudioAndSystem_BlocksWithBytesUnchanged()
        {
            SnapshotMain();

            // Studio Lockout blocks the write; reads still work.
            _host.StudioRunning = true;
            ToolResult studio = Bulk(ValidEquip("Plant.StudioBlockedChild"));
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            AssertBytesUnchanged();
            Assert.True(Query().Ok);
            _host.StudioRunning = false;

            // System Project block precedes any directory resolution.
            ToolResult system = BulkFor("System", ValidEquip("Plant.SystemBlockedChild"));
            Assert.False(system.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, system.Error.Code);
            AssertBytesUnchanged();

            // After the guard clears, the same write succeeds.
            ToolResult ok = Bulk(ValidEquip("Plant.AfterGuardChild"));
            Dictionary<string, object> data = DataOf(ok);
            Assert.Equal(new object[] { "Plant.AfterGuardChild" }, Assert.IsType<List<object>>(data["created"]));
        }

        [Fact]
        public void BulkAndDelete_RuntimeLockout_BlocksWithBytesUnchanged()
        {
            SnapshotMain();
            _host.RuntimeRunning = true;

            ToolResult bulk = Bulk(ValidEquip("Plant.RuntimeBlockedChild"));
            Assert.False(bulk.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, bulk.Error.Code);
            Assert.Equal("runtime_lockout", bulk.Error.WireCode);
            Dictionary<string, object> bulkDetails = ErrorDetailsOf(bulk);
            Assert.Equal(MainProject, bulkDetails["project_name"]);
            Assert.Equal("runtime_running", bulkDetails["reason"]);
            AssertBytesUnchanged();

            ToolResult deleted = Delete("Solo");
            Assert.False(deleted.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, deleted.Error.Code);
            Assert.Equal("runtime_lockout", deleted.Error.WireCode);
            AssertBytesUnchanged();

            Assert.True(Query().Ok);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, MainProject)));
        }
    }
}
