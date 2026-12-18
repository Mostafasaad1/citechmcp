using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Audit;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Issue #70 (V4.0): offline tests for the Cicode reference scanner,
    /// <c>find_tag_references</c> and <c>audit_project</c> against temp
    /// copies of the captured minimal-project fixture. No Citect process,
    /// Studio, Builder, Compiler or Runtime is ever contacted; Graphics
    /// Page scanning runs against <see cref="FakeGraphicsBuilderBridge"/>.
    /// </summary>
    public sealed class ProjectAuditTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncProj";
        private const string BrokenProject = "BrokenProj";
        private const string CircularProject = "CircProj";
        private const string UnregisteredProject = "NotInMaster";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public ProjectAuditTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpProjectAuditTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildProjects();
            WriteMasterDbf();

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
            _host.Projects[BrokenProject] = ProjectDir(BrokenProject);
            _host.Projects[CircularProject] = ProjectDir(CircularProject);
            // UnregisteredProject deliberately absent from the host registry
            // and from MASTER.DBF (its directory exists under the user root).

            _bridge = new FakeGraphicsBuilderBridge
            {
                PageObjects = new List<GraphicsPageObject>
                {
                    new GraphicsPageObject
                    {
                        AnimationNumber = 11,
                        ObjectType = "Text",
                        Text = "Pump01_Run status",
                        FillColorAnimation = new FillColorAnimationProperties
                        {
                            Mode = "on_off",
                            Expressions = new List<string> { "Pump01_Run" }
                        },
                        Touch = new TouchProperties { Action = 1, Expression = "GhostGraphics_Tag = 1" }
                    },
                    new GraphicsPageObject
                    {
                        AnimationNumber = 12,
                        ObjectType = "Set",
                        SymbolSet = new SymbolSetProperties
                        {
                            Expressions = new List<string> { "Tank_Level" }
                        }
                    }
                }
            };

            _registry = new ToolRegistry();
            _registry.Register(FindTagReferencesTool.CreateDefinition());
            _registry.Register(AuditProjectTool.CreateDefinition());

            _context = new ToolContext(_host, _bridge, null)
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
        // Fixture projects (captured headers, crafted live rows)
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();
            BuildMainProject(fixture);
            BuildIncludeProject(fixture);
            BuildBrokenProjects(fixture);
        }

        private void BuildMainProject(string fixture)
        {
            string dir = ProjectDir(MainProject);
            CopyCapturedTables(dir, fixture);
            RewriteTable(dir, "cluster.DBF", Row(Tuple.Create("NAME", "Cluster1")));
            RewriteTable(dir, "units.DBF",
                Row(Tuple.Create("SERVER", "IOServer"), Tuple.Create("NAME", "DISK_PLC")));
            RewriteTable(dir, "category.DBF", Row(Tuple.Create("CATEGORY", "CatA")));
            RewriteTable(dir, "equip.DBF",
                Row(Tuple.Create("NAME", "Plant.Area"), Tuple.Create("CLUSTER", "Cluster1")),
                Row(Tuple.Create("NAME", "Plant.Bottler.Filler"), Tuple.Create("CLUSTER", "Cluster1")));
            RewriteTable(dir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On"),
                VarRow("Pump01_Run_Dup", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On"),
                VarRow("Tank_Level", "REAL", "DISK_PLC", "R1", "Cluster1", "", "Level"),
                VarRow("Orphan_Tag", "INT", "DISK_PLC", "I9", "Cluster1", "", ""),
                VarRow("BadEquip_Tag", "INT", "DISK_PLC", "I10", "MissingCluster", "Missing.Equip", ""),
                VarRow("BadUnit_Tag", "INT", "NoSuchUnit", "I11", "Cluster1", "", ""));
            RewriteTable(dir, "digalm.DBF",
                DigRow("AlmPump", "Pump01_Run", "Tank_Level", "CatA", "Cluster1", "Plant.Bottler.Filler"),
                DigRow("AlmDangling", "Ghost_Tag", "", "CatA", "Cluster1", ""),
                DigRow("AlmBadCat", "Tank_Level", "", "NoCat", "NoCluster", "No.Equip"));
            RewriteTable(dir, "anaalm.DBF",
                AnaRow("AlmTank", "Tank_Level", "CatA", "Cluster1", ""),
                AnaRow("AlmAnaDangling", "Phantom_Tag", "CatA", "Cluster1", ""));
            RewriteTable(dir, "advalm.DBF",
                AdvRow("AlmAdv", "Tank_Level > 90 AND Pump01_Run", "CatA", "Cluster1", ""),
                AdvRow("AlmAdvDangling", "Missing_Tag + 1", "CatA", "Cluster1", ""));
            RewriteTable(dir, "Trend.dbf",
                TrendRow("TrendMain", "Pump01_Run", "Cluster1", "Plant.Bottler.Filler"),
                TrendRow("TrendDangling", "Specter_Tag", "NoCluster", ""));
            RewriteTable(dir, "param.DBF",
                Row(Tuple.Create("SECTION", "Page"), Tuple.Create("NAME", "Startup"), Tuple.Create("DATA", "NoSuchPage")),
                Row(Tuple.Create("SECTION", "MultiMonitors"), Tuple.Create("NAME", "StartupPageScreen1"), Tuple.Create("DATA", "MainPage")));
            RewriteTable(dir, "pages.DBF",
                Row(Tuple.Create("NAME", "MainPage")),
                Row(Tuple.Create("NAME", "SecondPage")));
            WriteIncludeDbf(dir, IncludeProject);
            File.WriteAllText(Path.Combine(dir, "main.ci"),
                "// Pump01_Run mentioned in a slash comment must not count\n"
                + "! Ghost_Tag mentioned in a bang comment must not count\n"
                + "/* Tank_Level mentioned in a block comment must not count */\n"
                + "/* multi-line block\n"
                + "   Ghost_Tag phantom inside the block comment */\n"
                + "FUNCTION MainFunc(INT nLocal)\n"
                + "    INT nCounter;\n"
                + "    STRING sText;\n"
                + "    sText = \"Pump01_Run in a string ^\" Tank_Level still string\";\n"
                + "    nCounter = Pump01_Run + nLocal;\n"
                + "    nCounter = IncTag;\n"
                + "    IF nCounter > 0 THEN\n"
                + "        Sleep(100);\n"
                + "        PageDisplay(\"MainPage\");\n"
                + "    END\n"
                + "    AlarmAck(Pump01_Run);\n"
                + "    Unknown_Tag_Ref = 1;\n"
                + "END\n",
                Encoding.UTF8);
        }

        private void BuildIncludeProject(string fixture)
        {
            string dir = ProjectDir(IncludeProject);
            CopyCapturedTables(dir, fixture);
            RewriteTable(dir, "cluster.DBF", Row(Tuple.Create("NAME", "IncludeCluster")));
            RewriteTable(dir, "units.DBF",
                Row(Tuple.Create("SERVER", "IOServer"), Tuple.Create("NAME", "IncDevice")));
            RewriteTable(dir, "category.DBF", Row(Tuple.Create("CATEGORY", "CatA")));
            RewriteTable(dir, "equip.DBF",
                Row(Tuple.Create("NAME", "IncEquip.Area"), Tuple.Create("CLUSTER", "IncludeCluster")));
            RewriteTable(dir, "variable.DBF",
                VarRow("IncTag", "DIGITAL", "IncDevice", "D9", "IncludeCluster", "IncEquip.Area", ""));
            RewriteTable(dir, "digalm.DBF",
                DigRow("IncAlm", "IncTag", "", "CatA", "IncludeCluster", "IncEquip.Area"));
            RewriteTable(dir, "anaalm.DBF");
            RewriteTable(dir, "advalm.DBF");
            RewriteTable(dir, "Trend.dbf");
            RewriteTable(dir, "param.DBF");
            RewriteTable(dir, "pages.DBF");
            WriteIncludeDbf(dir);
        }

        private void BuildBrokenProjects(string fixture)
        {
            string brokenDir = ProjectDir(BrokenProject);
            CopyCapturedTables(brokenDir, fixture);
            RewriteEmptyProjectTables(brokenDir);
            WriteIncludeDbf(brokenDir, CircularProject, UnregisteredProject, "GhostMissing");

            string circularDir = ProjectDir(CircularProject);
            CopyCapturedTables(circularDir, fixture);
            RewriteEmptyProjectTables(circularDir);
            WriteIncludeDbf(circularDir, BrokenProject);

            string unregisteredDir = ProjectDir(UnregisteredProject);
            CopyCapturedTables(unregisteredDir, fixture);
            RewriteEmptyProjectTables(unregisteredDir);
            WriteIncludeDbf(unregisteredDir);
        }

        private static void RewriteEmptyProjectTables(string dir)
        {
            RewriteTable(dir, "cluster.DBF", Row(Tuple.Create("NAME", "Cluster1")));
            RewriteTable(dir, "units.DBF",
                Row(Tuple.Create("SERVER", "IOServer"), Tuple.Create("NAME", "DISK_PLC")));
            RewriteTable(dir, "category.DBF", Row(Tuple.Create("CATEGORY", "CatA")));
            RewriteTable(dir, "equip.DBF");
            RewriteTable(dir, "variable.DBF");
            RewriteTable(dir, "digalm.DBF");
            RewriteTable(dir, "anaalm.DBF");
            RewriteTable(dir, "advalm.DBF");
            RewriteTable(dir, "Trend.dbf");
            RewriteTable(dir, "param.DBF");
            RewriteTable(dir, "pages.DBF");
        }

        private void WriteMasterDbf()
        {
            File.WriteAllBytes(
                Path.Combine(_userRoot, "MASTER.DBF"),
                CraftMasterBytes(new[]
                {
                    MainProject, IncludeProject, BrokenProject, CircularProject
                }));
        }

        private byte[] CraftMasterBytes(IList<string> projectNames)
        {
            string[] fields = { "NAME", "TITLE", "PATH" };
            int[] widths = { 64, 64, 160 };
            int headerLength = 32 + fields.Length * 32 + 1;
            int recordLength = 1;
            foreach (int width in widths)
            {
                recordLength += width;
            }

            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(projectNames.Count), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                for (int i = 0; i < fields.Length; i++)
                {
                    WriteFieldDescriptor(stream, fields[i], widths[i]);
                }

                stream.WriteByte(0x0D);
                foreach (string name in projectNames)
                {
                    stream.WriteByte(0x20);
                    WritePadded(stream, name, widths[0]);
                    WritePadded(stream, string.Empty, widths[1]);
                    WritePadded(stream, ProjectDir(name) + "\\", widths[2]);
                }

                stream.WriteByte(0x1A);
                return stream.ToArray();
            }
        }

        private static void CopyCapturedTables(string projectDirectory, string fixtureDirectory)
        {
            Directory.CreateDirectory(projectDirectory);
            foreach (string fileName in new[]
            {
                "cluster.DBF", "units.DBF", "equip.DBF", "variable.DBF",
                "digalm.DBF", "anaalm.DBF", "advalm.DBF", "category.DBF",
                "Trend.dbf", "param.DBF", "pages.DBF"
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
            string name, string type, string unit, string address, string cluster, string equip, string item)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("TYPE", type), Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", address), Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item));
        }

        private static Dictionary<string, string> DigRow(
            string tag, string varA, string varB, string category, string cluster, string equip)
        {
            return Row(
                Tuple.Create("TAG", tag), Tuple.Create("VAR_A", varA), Tuple.Create("VAR_B", varB),
                Tuple.Create("CATEGORY", category), Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip));
        }

        private static Dictionary<string, string> AnaRow(
            string tag, string varValue, string category, string cluster, string equip)
        {
            return Row(
                Tuple.Create("TAG", tag), Tuple.Create("VAR", varValue),
                Tuple.Create("CATEGORY", category), Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip));
        }

        private static Dictionary<string, string> AdvRow(
            string tag, string expr, string category, string cluster, string equip)
        {
            return Row(
                Tuple.Create("TAG", tag), Tuple.Create("EXPR", expr),
                Tuple.Create("CATEGORY", category), Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip));
        }

        private static Dictionary<string, string> TrendRow(string name, string expr, string cluster, string equip)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("EXPR", expr),
                Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip),
                Tuple.Create("SAMPLEPER", "00:00:02"), Tuple.Create("PERIOD", "24:00:00"),
                Tuple.Create("TYPE", "TRN_PERIODIC"));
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

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private ToolResult CallWith(ToolContext context, string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, context);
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

        private static List<Dictionary<string, object>> RowsOf(Dictionary<string, object> data, string key)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data[key]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static Dictionary<string, object> DictOf(Dictionary<string, object> data, string key)
        {
            return Assert.IsType<Dictionary<string, object>>(data[key]);
        }

        private Dictionary<string, object> FindRefs(Dictionary<string, object> arguments)
        {
            return DataOf(Call("find_tag_references", arguments));
        }

        private Dictionary<string, object> Audit(Dictionary<string, object> arguments)
        {
            return DataOf(Call("audit_project", arguments));
        }

        private static List<Dictionary<string, object>> FindingsByRule(Dictionary<string, object> data, string ruleId)
        {
            return RowsOf(data, "findings")
                .Where(f => string.Equals(Convert.ToString(f["rule_id"]), ruleId, StringComparison.Ordinal))
                .ToList();
        }

        private static HashSet<string> SymbolsOf(List<Dictionary<string, object>> findings)
        {
            return new HashSet<string>(
                findings.Select(f => Convert.ToString(f["symbol"])), StringComparer.OrdinalIgnoreCase);
        }

        private static Dictionary<string, object> TagEntry(Dictionary<string, object> data, string tag)
        {
            return Assert.Single(RowsOf(data, "tags"),
                t => string.Equals(Convert.ToString(t["tag"]), tag, StringComparison.OrdinalIgnoreCase));
        }

        private static Dictionary<string, object> CategoryEntry(Dictionary<string, object> tagEntry, string category)
        {
            return DictOf(tagEntry, "references_by_category");
        }

        private static int CategoryCount(Dictionary<string, object> tagEntry, string category)
        {
            Dictionary<string, object> byCategory = DictOf(tagEntry, "references_by_category");
            object value;
            if (!byCategory.TryGetValue(category, out value) || value == null)
            {
                return 0;
            }

            return Convert.ToInt32(value);
        }

        // --------------------------------------------------------------
        // CicodeReferenceScanner (direct unit tests)
        // --------------------------------------------------------------

        [Fact]
        public void ScannerIgnoresCommentsAndStringLiteralsAndExtractsDeclarations()
        {
            string content =
                "// AlphaTag slash comment\n"
                + "! BravoTag bang comment\n"
                + "/* CharlieTag block comment\n"
                + "   DeltaTag block comment line */\n"
                + "FUNCTION Demo(INT nParam, REAL rScale)\n"
                + "    INT nLocal, nSecond;\n"
                + "    STRING sText;\n"
                + "    OBJECT oThing;\n"
                + "    nLocal = EchoTag;\n"
                + "    sText = \"FoxtrotTag ^\" GolfTag\";\n"
                + "    Demo(nParam);\n"
                + "    Sleep(10);\n"
                + "END\n";

            CicodeScanResult result = CicodeReferenceScanner.Scan("sample.ci", content);

            HashSet<string> identifiers = new HashSet<string>(
                result.Occurrences.Select(o => o.Identifier), StringComparer.OrdinalIgnoreCase);
            Assert.Contains("EchoTag", identifiers);
            Assert.DoesNotContain("AlphaTag", identifiers);
            Assert.DoesNotContain("BravoTag", identifiers);
            Assert.DoesNotContain("CharlieTag", identifiers);
            Assert.DoesNotContain("DeltaTag", identifiers);
            Assert.DoesNotContain("FoxtrotTag", identifiers);
            Assert.DoesNotContain("GolfTag", identifiers);

            Assert.Contains("Demo", result.DeclaredFunctions);
            Assert.Contains("nParam", result.DeclaredParameters);
            Assert.Contains("rScale", result.DeclaredParameters);
            Assert.Contains("nLocal", result.DeclaredVariables);
            Assert.Contains("nSecond", result.DeclaredVariables);
            Assert.Contains("sText", result.DeclaredVariables);
            Assert.Contains("oThing", result.DeclaredVariables);
            Assert.Contains("nLocal", result.DeclaredNames);
            Assert.Contains("Demo", result.DeclaredNames);

            CicodeIdentifierOccurrence echo = Assert.Single(result.Occurrences,
                o => string.Equals(o.Identifier, "EchoTag", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(9, echo.Line);
            Assert.Equal(14, echo.Column);
            Assert.Equal("sample.ci", echo.FileName);
            Assert.Contains("EchoTag", echo.Snippet);

            Assert.Contains(result.Occurrences,
                o => string.Equals(o.Identifier, "Demo", StringComparison.OrdinalIgnoreCase) && o.IsCall);
            Assert.Contains(result.Occurrences,
                o => string.Equals(o.Identifier, "Sleep", StringComparison.OrdinalIgnoreCase) && o.IsCall);
        }

        // --------------------------------------------------------------
        // find_tag_references
        // --------------------------------------------------------------

        [Fact]
        public void FindExactTagTracesEveryCategoryExcludingCommentsAndStrings()
        {
            Dictionary<string, object> data = FindRefs(Args(
                "project_name", MainProject,
                "tags", new List<object> { "Pump01_Run" }));

            Dictionary<string, object> entry = TagEntry(data, "Pump01_Run");
            Assert.True(Convert.ToBoolean(entry["found_in_variable_dbf"]));
            Assert.Equal(6, Convert.ToInt32(data["total_reference_count"]));
            Assert.Equal(6, Convert.ToInt32(entry["total_reference_count"]));
            Assert.Equal(1, CategoryCount(entry, "variable_tags"));
            Assert.Equal(1, CategoryCount(entry, "digital_alarms"));
            Assert.Equal(0, CategoryCount(entry, "analog_alarms"));
            Assert.Equal(1, CategoryCount(entry, "advanced_alarms"));
            Assert.Equal(1, CategoryCount(entry, "trends"));
            Assert.Equal(0, CategoryCount(entry, "equipment"));
            Assert.Equal(2, CategoryCount(entry, "cicode_files"));
            Assert.Equal(0, CategoryCount(entry, "graphics_pages"));

            List<Dictionary<string, object>> cicodeRefs = RowsOf(entry, "references")
                .Where(r => string.Equals(Convert.ToString(r["category"]), "cicode_files", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, cicodeRefs.Count);
            Assert.All(cicodeRefs, r =>
            {
                Assert.Equal("main.ci", Convert.ToString(r["file"]));
                Assert.True(Convert.ToInt32(r["line"]) > 0);
                Assert.True(Convert.ToInt32(r["column"]) > 0);
                Assert.Contains("Pump01_Run", Convert.ToString(r["snippet"]));
            });
        }

        [Fact]
        public void FindExactTagTankLevelHasNoCicodeReferenceFromCommentOrString()
        {
            Dictionary<string, object> data = FindRefs(Args(
                "project_name", MainProject,
                "tags", new List<object> { "Tank_Level" }));

            Dictionary<string, object> entry = TagEntry(data, "Tank_Level");
            // def + AlmPump VAR_B + AlmBadCat VAR_A + AlmTank VAR + AlmAdv EXPR = 5.
            Assert.Equal(5, Convert.ToInt32(entry["total_reference_count"]));
            Assert.Equal(1, CategoryCount(entry, "variable_tags"));
            Assert.Equal(2, CategoryCount(entry, "digital_alarms"));
            Assert.Equal(1, CategoryCount(entry, "analog_alarms"));
            Assert.Equal(1, CategoryCount(entry, "advanced_alarms"));
            Assert.Equal(0, CategoryCount(entry, "cicode_files"));
        }

        [Fact]
        public void FindWildcardPatternExpandsToMatchingVariableTags()
        {
            Dictionary<string, object> data = FindRefs(Args(
                "project_name", MainProject,
                "pattern", "Pump*"));

            Assert.Contains("Pump01_Run", RowsOf(data, "tags").Select(t => Convert.ToString(t["tag"])));
            Assert.Contains("Pump01_Run_Dup", RowsOf(data, "tags").Select(t => Convert.ToString(t["tag"])));
            Assert.Equal(7, Convert.ToInt32(data["total_reference_count"]));
        }

        [Fact]
        public void FindSubstringPatternMatchesVariableTags()
        {
            Dictionary<string, object> data = FindRefs(Args(
                "project_name", MainProject,
                "pattern", "Tank"));

            Dictionary<string, object> entry = TagEntry(data, "Tank_Level");
            Assert.Equal(5, Convert.ToInt32(entry["total_reference_count"]));
        }

        [Fact]
        public void FindIncludeChainFalseMissesIncludeTagAndTrueFindsIt()
        {
            Dictionary<string, object> ownOnly = FindRefs(Args(
                "project_name", MainProject,
                "tags", new List<object> { "IncTag" },
                "include_chain", false));
            Dictionary<string, object> ownEntry = TagEntry(ownOnly, "IncTag");
            Assert.False(Convert.ToBoolean(ownEntry["found_in_variable_dbf"]));
            // The own-Project Cicode reference is still traced; the
            // definition and the Include alarm appear only with the chain.
            Assert.Equal(1, Convert.ToInt32(ownEntry["total_reference_count"]));
            Assert.Equal(1, CategoryCount(ownEntry, "cicode_files"));

            Dictionary<string, object> chained = FindRefs(Args(
                "project_name", MainProject,
                "tags", new List<object> { "IncTag" },
                "include_chain", true));
            Dictionary<string, object> chainEntry = TagEntry(chained, "IncTag");
            Assert.True(Convert.ToBoolean(chainEntry["found_in_variable_dbf"]));
            Assert.Equal(3, Convert.ToInt32(chainEntry["total_reference_count"]));
            Assert.Contains(RowsOf(chainEntry, "references"),
                r => string.Equals(Convert.ToString(r["source_project"]), IncludeProject, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void FindGraphicsPagesScansBridgeExpressionsWhenRequested()
        {
            Dictionary<string, object> data = FindRefs(Args(
                "project_name", MainProject,
                "tags", new List<object> { "Pump01_Run" },
                "include_graphics_pages", true));

            Dictionary<string, object> entry = TagEntry(data, "Pump01_Run");
            Assert.True(CategoryCount(entry, "graphics_pages") >= 2);
            HashSet<string> pages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, object> reference in RowsOf(entry, "references")
                .Where(r => string.Equals(Convert.ToString(r["category"]), "graphics_pages", StringComparison.Ordinal)))
            {
                pages.Add(Convert.ToString(reference["page_name"]));
            }

            Assert.Contains("MainPage", pages);
            Assert.Contains("SecondPage", pages);
        }

        [Fact]
        public void FindRequiresTagsOrPattern()
        {
            ToolResult neither = Call("find_tag_references", Args("project_name", MainProject));
            Assert.False(neither.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, neither.Error.Code);

            ToolResult emptyTags = Call("find_tag_references", Args(
                "project_name", MainProject,
                "tags", new List<object>()));
            Assert.False(emptyTags.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, emptyTags.Error.Code);

            ToolResult blankTags = Call("find_tag_references", Args(
                "project_name", MainProject,
                "tags", new List<object> { "  " }));
            Assert.False(blankTags.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, blankTags.Error.Code);
        }

        [Fact]
        public void FindUnknownProjectFailsNotFound()
        {
            ToolResult result = Call("find_tag_references", Args(
                "project_name", "NoSuchProject",
                "tags", new List<object> { "Pump01_Run" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        // --------------------------------------------------------------
        // audit_project
        // --------------------------------------------------------------

        [Fact]
        public void AuditReportsDuplicateIoAddressOncePerCollidingGroup()
        {
            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            List<Dictionary<string, object>> findings = FindingsByRule(data, "duplicate_io_address");
            Dictionary<string, object> finding = Assert.Single(findings);
            Assert.Equal("error", Convert.ToString(finding["severity"]));
            Assert.Contains("D1", Convert.ToString(finding["symbol"]));
            Assert.Contains("Pump01_Run", Convert.ToString(finding["message"]));
            Assert.Contains("Pump01_Run_Dup", Convert.ToString(finding["message"]));
        }

        [Fact]
        public void AuditReportsDanglingTagReferencesConservatively()
        {
            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            HashSet<string> symbols = SymbolsOf(FindingsByRule(data, "dangling_tag_reference"));
            Assert.Equal(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Ghost_Tag", "Phantom_Tag", "Missing_Tag", "Specter_Tag", "Unknown_Tag_Ref"
                },
                symbols);
            Assert.DoesNotContain("Sleep", symbols);
            Assert.DoesNotContain("PageDisplay", symbols);
            Assert.DoesNotContain("AlarmAck", symbols);
            Assert.DoesNotContain("MainFunc", symbols);
            Assert.DoesNotContain("nCounter", symbols);
            Assert.DoesNotContain("nLocal", symbols);
            Assert.DoesNotContain("sText", symbols);
            Assert.DoesNotContain("IncTag", symbols);
        }

        // Ticket #75 live-hardening regression (V4.0 live gate run 1):
        // real SA/Include Cicode uses MODULE/PRIVATE/PUBLIC scope words,
        // SELECT CASE .. CASE IS syntax, bare BITAND, hex literals
        // (0xFF) and INT CONSTANT declarations. The scanner lexed
        // 0xFF as identifier 'xFF', lacked those keywords, and treated
        // CONSTANT as the declarator name — 544 false dangling errors
        // on a clean real SA starter project. Own-project Cicode with
        // those forms must not flag, while a genuine unknown still does.
        [Fact]
        public void AuditCicodeKeywordsHexLiteralsAndConstantDeclarationsAreNotDangling()
        {
            File.WriteAllText(Path.Combine(ProjectDir(MainProject), "keywords.ci"),
                "MODULE INT g_nLiveCount = 0;\n"
                + "PUBLIC INT CONSTANT kMaxLive = 10;\n"
                + "CONSTANT kPlainConst = 3;\n"
                + "PRIVATE STRING sLiveName = \"live\";\n"
                + "INT FUNCTION LiveCheck()\n"
                + "    INT nResult;\n"
                + "    nResult = Pump01_Run BITAND 0xFF;\n"
                + "    nResult = nResult + kMaxLive + kPlainConst + 0x0001 + g_nLiveCount;\n"
                + "    SELECT CASE nResult\n"
                + "    CASE IS > 0\n"
                + "        nResult = 1;\n"
                + "    END\n"
                + "    nResult = TotallyMissingTag123;\n"
                + "    RETURN nResult;\n"
                + "END\n",
                Encoding.UTF8);

            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            HashSet<string> symbols = SymbolsOf(FindingsByRule(data, "dangling_tag_reference"));
            foreach (string notDangling in new[]
            {
                "MODULE", "PRIVATE", "PUBLIC", "SELECT", "CASE", "IS", "BITAND",
                "xFF", "x0001", "kMaxLive", "kPlainConst", "g_nLiveCount", "sLiveName"
            })
            {
                Assert.DoesNotContain(notDangling, symbols);
            }

            Assert.Contains("TotallyMissingTag123", symbols);
        }

        // Ticket #75 live-hardening regression: dangling Cicode ERRORS
        // are scoped to the OWN Project. Include-chain library Cicode
        // references vendor constants defined outside .ci text
        // (compiled headers), which produced 544 unactionable false
        // positives on a real SA starter chain. A missing tag in chain
        // Cicode must not flag; the same defect in own Cicode must.
        [Fact]
        public void AuditCicodeDanglingInIncludeChainIsNotReportedButOwnIs()
        {
            File.WriteAllText(Path.Combine(ProjectDir(IncludeProject), "chainbad.ci"),
                "INT FUNCTION ChainBad()\n"
                + "    INT nResult;\n"
                + "    nResult = ChainOnlyMissingTag;\n"
                + "    RETURN nResult;\n"
                + "END\n",
                Encoding.UTF8);

            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            HashSet<string> symbols = SymbolsOf(FindingsByRule(data, "dangling_tag_reference"));
            Assert.DoesNotContain("ChainOnlyMissingTag", symbols);
            Assert.Contains("Unknown_Tag_Ref", symbols);
        }

        [Fact]
        public void AuditReportsOrphanVariableTags()
        {
            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            HashSet<string> symbols = SymbolsOf(FindingsByRule(data, "orphan_variable_tag"));
            Assert.Equal(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Pump01_Run_Dup", "Orphan_Tag", "BadEquip_Tag", "BadUnit_Tag"
                },
                symbols);
            Assert.All(FindingsByRule(data, "orphan_variable_tag"),
                f => Assert.Equal("info", Convert.ToString(f["severity"])));
        }

        [Fact]
        public void AuditReportsBrokenTopologyLinks()
        {
            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            List<Dictionary<string, object>> findings = FindingsByRule(data, "broken_topology_link");
            HashSet<string> symbols = SymbolsOf(findings);
            Assert.Equal(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "MissingCluster", "Missing.Equip", "NoSuchUnit", "NoCluster", "NoCat", "No.Equip"
                },
                symbols);
            Assert.Equal(7, findings.Count);
            Assert.All(findings, f => Assert.Equal("error", Convert.ToString(f["severity"])));
        }

        [Fact]
        public void AuditReportsMissingStartupPageAsWarning()
        {
            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            Dictionary<string, object> finding = Assert.Single(FindingsByRule(data, "startup_page_missing"));
            Assert.Equal("warning", Convert.ToString(finding["severity"]));
            Assert.Equal("NoSuchPage", Convert.ToString(finding["symbol"]));
        }

        [Fact]
        public void AuditSummaryCountsAreConsistentAndNotCleanWhenErrorsExist()
        {
            Dictionary<string, object> data = Audit(Args("project_name", MainProject));
            Dictionary<string, object> summary = DictOf(data, "summary");
            List<Dictionary<string, object>> findings = RowsOf(data, "findings");

            int errors = Convert.ToInt32(summary["errors"]);
            int warnings = Convert.ToInt32(summary["warnings"]);
            int info = Convert.ToInt32(summary["info"]);
            Assert.Equal(errors, findings.Count(f => string.Equals(Convert.ToString(f["severity"]), "error", StringComparison.Ordinal)));
            Assert.Equal(warnings, findings.Count(f => string.Equals(Convert.ToString(f["severity"]), "warning", StringComparison.Ordinal)));
            Assert.Equal(info, findings.Count(f => string.Equals(Convert.ToString(f["severity"]), "info", StringComparison.Ordinal)));
            Assert.Equal(errors + warnings + info, Convert.ToInt32(summary["total"]));
            Assert.Equal(findings.Count, Convert.ToInt32(summary["total"]));
            Assert.False(Convert.ToBoolean(summary["clean"]));

            Dictionary<string, object> byRule = DictOf(data, "counts_by_rule");
            Assert.Equal(1, Convert.ToInt32(byRule["duplicate_io_address"]));
            Assert.Equal(5, Convert.ToInt32(byRule["dangling_tag_reference"]));
            Assert.Equal(4, Convert.ToInt32(byRule["orphan_variable_tag"]));
            Assert.Equal(7, Convert.ToInt32(byRule["broken_topology_link"]));
            Assert.Equal(1, Convert.ToInt32(byRule["startup_page_missing"]));

            Assert.All(findings, f =>
            {
                Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(f["location"])));
                Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(f["message"])));
                Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(f["remediation"])));
            });
        }

        [Fact]
        public void AuditCleanIncludeProjectHasNoFindings()
        {
            Dictionary<string, object> data = Audit(Args("project_name", IncludeProject));
            Dictionary<string, object> summary = DictOf(data, "summary");
            Assert.Equal(0, Convert.ToInt32(summary["errors"]));
            Assert.Equal(0, Convert.ToInt32(summary["total"]));
            Assert.True(Convert.ToBoolean(summary["clean"]));
            Assert.Empty(RowsOf(data, "findings"));
        }

        [Fact]
        public void AuditReportsBrokenAndCircularIncludeChain()
        {
            Dictionary<string, object> data = Audit(Args("project_name", BrokenProject));
            List<Dictionary<string, object>> findings = FindingsByRule(data, "broken_include_chain");
            HashSet<string> symbols = SymbolsOf(findings);
            Assert.Contains("GhostMissing", symbols);
            Assert.Contains(UnregisteredProject, symbols);
            Assert.Contains(findings, f =>
                Convert.ToString(f["message"]).IndexOf("circular", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.All(findings, f => Assert.Equal("error", Convert.ToString(f["severity"])));
        }

        [Fact]
        public void AuditGraphicsPagesAddDanglingReferencesOnlyWhenRequested()
        {
            Dictionary<string, object> without = Audit(Args("project_name", MainProject));
            Assert.DoesNotContain("GhostGraphics_Tag",
                SymbolsOf(FindingsByRule(without, "dangling_tag_reference")));

            Dictionary<string, object> with = Audit(Args(
                "project_name", MainProject,
                "include_graphics_pages", true));
            Assert.Contains("GhostGraphics_Tag",
                SymbolsOf(FindingsByRule(with, "dangling_tag_reference")));
            Assert.Equal(2, Convert.ToInt32(with["graphics_pages_scanned"]));
        }

        [Fact]
        public void AuditGraphicsUnavailableBridgeIsNonBlockingWarning()
        {
            ToolContext noBridge = new ToolContext(_host, null, null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory
            };
            ToolResult result = CallWith(noBridge, "audit_project", Args(
                "project_name", MainProject,
                "include_graphics_pages", true));
            Dictionary<string, object> data = DataOf(result);
            Assert.Contains(result.Warnings, w => w.IndexOf("graphics", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.DoesNotContain("GhostGraphics_Tag",
                SymbolsOf(FindingsByRule(data, "dangling_tag_reference")));
            Assert.Equal(0, Convert.ToInt32(data["graphics_pages_scanned"]));
        }

        [Fact]
        public void AuditIsReadOnlyWhileStudioAndRuntimeAreRunning()
        {
            _host.StudioRunning = true;
            _host.RuntimeRunning = true;
            try
            {
                Dictionary<string, object> data = Audit(Args("project_name", MainProject));
                Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(DictOf(data, "summary")["total"])));
            }
            finally
            {
                _host.StudioRunning = false;
                _host.RuntimeRunning = false;
            }
        }

        [Fact]
        public void AuditUnknownProjectFailsNotFound()
        {
            ToolResult result = Call("audit_project", Args("project_name", "NoSuchProject"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        [Fact]
        public void AuditGraphicsPagesDoesNotFlagStaticTextLabelsAsDanglingTags()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    AnimationNumber = 10,
                    ObjectType = "Text",
                    Text = "Feedwater Pump Status Overview"
                },
                new GraphicsPageObject
                {
                    AnimationNumber = 11,
                    ObjectType = "Text",
                    Text = "STATIC LABEL",
                    DisplayValue = new DisplayValueProperties { Values = new List<string> { "MissingDynamicTag" } }
                }
            };

            Dictionary<string, object> data = Audit(Args("project_name", MainProject, "include_graphics_pages", true));
            List<Dictionary<string, object>> dangling = FindingsByRule(data, "dangling_tag_reference");

            Assert.DoesNotContain(dangling, f => string.Equals(Convert.ToString(f["symbol"]), "Feedwater", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(dangling, f => string.Equals(Convert.ToString(f["symbol"]), "Overview", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dangling, f => string.Equals(Convert.ToString(f["symbol"]), "MissingDynamicTag", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void AuditGraphicsPagesAcceptsTrendTagsOnTrendPensAndFlagsMissingPens()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    AnimationNumber = 20,
                    ObjectType = "Trend",
                    Trend = new TrendProperties
                    {
                        Pens = new List<TrendPen>
                        {
                            new TrendPen { Expression = "TrendMain" },
                            new TrendPen { Expression = "Cluster1.TrendMain" },
                            new TrendPen { Expression = "Tr_NoSuchTrend" }
                        }
                    }
                }
            };

            Dictionary<string, object> data = Audit(Args("project_name", MainProject, "include_graphics_pages", true));
            List<Dictionary<string, object>> dangling = FindingsByRule(data, "dangling_tag_reference");

            Assert.DoesNotContain(dangling, f => string.Equals(Convert.ToString(f["symbol"]), "TrendMain", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(dangling, f => string.Equals(Convert.ToString(f["symbol"]), "Cluster1.TrendMain", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dangling, f => string.Equals(Convert.ToString(f["symbol"]), "Tr_NoSuchTrend", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void AuditGraphicsPagesScansOwnProjectPagesOnlySkippingIncludedLibraryPages()
        {
            RewriteTable(ProjectDir(IncludeProject), "pages.DBF",
                Row(Tuple.Create("NAME", "VendorAlarmTemplate")),
                Row(Tuple.Create("NAME", "VendorHelpPage")));

            Dictionary<string, object> data = Audit(Args(
                "project_name", MainProject,
                "include_graphics_pages", true));

            // MainProject has 2 own pages (MainPage, SecondPage); IncludeProject's
            // vendor pages must NOT be opened in Graphics Builder.
            Assert.Equal(2, Convert.ToInt32(data["graphics_pages_scanned"]));
            Assert.DoesNotContain(_bridge.CallLog, call => call.IndexOf("VendorAlarmTemplate", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.DoesNotContain(_bridge.CallLog, call => call.IndexOf("VendorHelpPage", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public void AuditGraphicsPagesFilterScansOnlyRequestedPagesAndWarnsOnMissingPage()
        {
            ToolResult result = Call("audit_project", Args(
                "project_name", MainProject,
                "graphics_pages", new List<object> { "MainPage", "NoSuchPage" }));

            Assert.True(result.Ok);
            Dictionary<string, object> data = Assert.IsType<Dictionary<string, object>>(result.Data);
            Assert.True((bool)data["include_graphics_pages"]);
            Assert.Equal(1, Convert.ToInt32(data["graphics_pages_scanned"]));
            Assert.Contains(_bridge.CallLog, call => call.IndexOf("MainPage", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.DoesNotContain(_bridge.CallLog, call => call.IndexOf("SecondPage", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.Contains(result.Warnings, w => w.IndexOf("graphics_page_not_found", StringComparison.Ordinal) >= 0 && w.IndexOf("NoSuchPage", StringComparison.Ordinal) >= 0);
        }

        [Fact]
        public void AuditGraphicsPagesFilterWithIncludeGraphicsPagesFalseRejected()
        {
            ToolResult result = Call("audit_project", Args(
                "project_name", MainProject,
                "include_graphics_pages", false,
                "graphics_pages", new List<object> { "MainPage" }));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
        }

        // --------------------------------------------------------------
        // Tool registration / schema
        // --------------------------------------------------------------

        [Fact]
        public void ProductionRegistryContainsAuditToolsWithExpectedSchema()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(66, registry.Definitions.Count);

            ToolDefinition find = Assert.Single(registry.Definitions,
                d => string.Equals(d.Name, "find_tag_references", StringComparison.Ordinal));
            Dictionary<string, object> findSchema = Assert.IsType<Dictionary<string, object>>(find.InputSchema);
            List<object> findRequired = Assert.IsType<List<object>>(findSchema["required"]);
            Assert.Contains("project_name", findRequired.Select(v => Convert.ToString(v)));
            Dictionary<string, object> findProperties =
                Assert.IsType<Dictionary<string, object>>(findSchema["properties"]);
            Assert.Contains("tags", findProperties.Keys);
            Assert.Contains("pattern", findProperties.Keys);
            Assert.Contains("include_chain", findProperties.Keys);
            Assert.Contains("include_graphics_pages", findProperties.Keys);
            Assert.Contains("graphics_pages", findProperties.Keys);

            ToolDefinition audit = Assert.Single(registry.Definitions,
                d => string.Equals(d.Name, "audit_project", StringComparison.Ordinal));
            Dictionary<string, object> auditSchema = Assert.IsType<Dictionary<string, object>>(audit.InputSchema);
            List<object> auditRequired = Assert.IsType<List<object>>(auditSchema["required"]);
            Assert.Contains("project_name", auditRequired.Select(v => Convert.ToString(v)));
            Dictionary<string, object> auditProperties =
                Assert.IsType<Dictionary<string, object>>(auditSchema["properties"]);
            Assert.Contains("include_chain", auditProperties.Keys);
            Assert.Contains("include_graphics_pages", auditProperties.Keys);
            Assert.Contains("graphics_pages", auditProperties.Keys);
        }
    }
}
