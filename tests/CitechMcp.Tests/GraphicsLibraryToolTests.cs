using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for the ticket #14 graphics tools
    /// (<c>list_graphics_pages</c>, <c>list_graphics_library</c>,
    /// <c>inspect_genie</c>, <c>inspect_graphics_page</c>,
    /// <c>create_graphics_page</c>) through the dispatch boundary
    /// against temp Main -&gt; Include fixture Projects built from the
    /// captured minimal-project PAGES/SYMBOL tables and small real
    /// library samples, with the fake Builder bridge. The real install
    /// and the running user Builder session are never touched.
    /// </summary>
    public sealed class GraphicsLibraryToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public GraphicsLibraryToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpGraphicsLibraryTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildProjects();

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(ListGraphicsPagesTool.CreateDefinition());
            _registry.Register(ListGraphicsLibraryTool.CreateDefinition());
            _registry.Register(InspectGenieTool.CreateDefinition());
            _registry.Register(InspectGraphicsPageTool.CreateDefinition());
            _registry.Register(CreateGraphicsPageTool.CreateDefinition());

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

            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(mainDir, "PAGES.DBF"));
            RewriteTable(mainDir, "PAGES.DBF",
                Row(
                    Tuple.Create("NAME", "Home"),
                    Tuple.Create("TITLE", "Home Page"),
                    Tuple.Create("PAGE_INCL", "Standard")),
                Row(
                    Tuple.Create("NAME", "RowOnlyPage"),
                    Tuple.Create("TITLE", "Row Only")),
                Row(
                    Tuple.Create("NAME", "SharedPage"),
                    Tuple.Create("TITLE", "Shared Main")));
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(mainDir, "SYMBOL.DBF"));
            RewriteTable(mainDir, "SYMBOL.DBF",
                Row(
                    Tuple.Create("TYPE", "Symbol"),
                    Tuple.Create("PROJECT", "MainProj"),
                    Tuple.Create("LIBRARY", "mylib"),
                    Tuple.Create("SYMBOLNAME", "PumpSymbol")),
                Row(
                    Tuple.Create("TYPE", "Symbol"),
                    Tuple.Create("PROJECT", "Include"),
                    Tuple.Create("LIBRARY", "icons"),
                    Tuple.Create("SYMBOLNAME", "TankSymbol")));
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctg"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(ProjectFile(mainDir, "OrphanFile.ctg"), new byte[] { 4 });
            File.WriteAllBytes(ProjectFile(mainDir, "SharedPage.ctg"), new byte[] { 5 });
            // Real captured style library (352-byte empty Standard style).
            File.Copy(Path.Combine(fixture, "Standard.ctt"), ProjectFile(mainDir, "Standard.ctt"));
            File.WriteAllBytes(ProjectFile(mainDir, "mylib.ctl"), new byte[] { 9, 9 });
            File.WriteAllBytes(ProjectFile(mainDir, "mainsuper.ctm"), new byte[] { 8 });
            WriteIncludeDbf(mainDir, IncludeProject, "MissingProj");

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(includeDir, "PAGES.DBF"));
            RewriteTable(includeDir, "PAGES.DBF",
                Row(
                    Tuple.Create("NAME", "SharedPage"),
                    Tuple.Create("TITLE", "Shared Include")),
                Row(
                    Tuple.Create("NAME", "IncOnlyPage"),
                    Tuple.Create("TITLE", "Include Only")),
                Row(
                    Tuple.Create("NAME", "IncRowOnlyPage")));
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(includeDir, "SYMBOL.DBF"));
            RewriteTable(includeDir, "SYMBOL.DBF",
                Row(
                    Tuple.Create("TYPE", "Symbol"),
                    Tuple.Create("PROJECT", "IncludeProj"),
                    Tuple.Create("LIBRARY", "inclib"),
                    Tuple.Create("SYMBOLNAME", "ValveSymbol")));
            File.WriteAllBytes(ProjectFile(includeDir, "IncOnlyPage.ctg"), new byte[] { 6 });
            File.WriteAllBytes(ProjectFile(includeDir, "SharedPage.ctg"), new byte[] { 7 });
            File.WriteAllBytes(ProjectFile(includeDir, "IncOrphan.ctg"), new byte[] { 8 });
            File.WriteAllBytes(ProjectFile(includeDir, "inclib.ctl"), new byte[] { 3, 3 });
            File.WriteAllBytes(ProjectFile(includeDir, "incsuper.ctm"), new byte[] { 2 });
            File.WriteAllBytes(ProjectFile(includeDir, "incstyle.ctt"), new byte[] { 1 });
            WriteIncludeDbf(includeDir);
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

        private string ProjectFile(string projectDirectory, params string[] parts)
        {
            string path = projectDirectory;
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private static Dictionary<string, object> Data(ToolResult result)
        {
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            return (Dictionary<string, object>)result.Data;
        }

        private static List<Dictionary<string, object>> Rows(object value)
        {
            return ((List<object>)value).Cast<Dictionary<string, object>>().ToList();
        }

        private static Dictionary<string, object> FindRow(
            List<Dictionary<string, object>> rows, string key, string value, string secondKey = null, string secondValue = null)
        {
            return Assert.Single(rows, r =>
                string.Equals(Convert.ToString(r[key]), value, StringComparison.OrdinalIgnoreCase)
                && (secondKey == null
                    || string.Equals(Convert.ToString(r[secondKey]), secondValue, StringComparison.OrdinalIgnoreCase)));
        }

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok);
            return result.Error.Code.ToWireString();
        }

        private static Dictionary<string, object> ErrorDetails(ToolResult result)
        {
            return (Dictionary<string, object>)result.Error.Details;
        }

        private void SeedMotorGenie()
        {
            _bridge.GenieSchemas["Motor1"] = new GenieSchema
            {
                GenieName = "Motor1",
                LibraryName = "mylib",
                SourceProject = MainProject,
                SubstitutionParameters = new List<string> { "Tag", "MotorTag", "X", "Privilege" },
                Parameters = new List<GenieParameter>
                {
                    new GenieParameter { Name = "Tag", DefaultValue = string.Empty },
                    new GenieParameter { Name = "MotorTag", DefaultValue = "Pump01" },
                    new GenieParameter { Name = "X", DefaultValue = "100" },
                    new GenieParameter { Name = "Privilege", DefaultValue = string.Empty }
                }
            };
        }

        // --------------------------------------------------------------
        // list_graphics_pages
        // --------------------------------------------------------------

        [Fact]
        public void ListGraphicsPagesUnionsFilesAndRowsWithChainAnnotation()
        {
            ToolResult result = Call("list_graphics_pages", new Dictionary<string, object>
            {
                { "project_name", MainProject }
            });

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> pages = Rows(data["pages"]);

            Dictionary<string, object> home = FindRow(pages, "name", "Home");
            Assert.Equal(MainProject, home["source_project"]);
            Assert.True((bool)home["has_file"]);
            Assert.True((bool)home["has_pages_row"]);
            Assert.Equal("ok", home["status"]);
            Assert.Equal("Standard", home["template"]);
            Assert.Equal("Home Page", home["title"]);
            Assert.Null(home["alias"]);
            Assert.False((bool)home["duplicate_in_chain"]);

            Dictionary<string, object> rowOnly = FindRow(pages, "name", "RowOnlyPage");
            Assert.True((bool)rowOnly["has_pages_row"]);
            Assert.False((bool)rowOnly["has_file"]);
            Assert.True((bool)rowOnly["missing_file"]);
            Assert.Equal("missing_file", rowOnly["status"]);

            Dictionary<string, object> orphan = FindRow(pages, "name", "OrphanFile");
            Assert.True((bool)orphan["has_file"]);
            Assert.False((bool)orphan["has_pages_row"]);
            Assert.True((bool)orphan["orphan_file"]);
            Assert.Equal("orphan_file", orphan["status"]);
            Assert.Equal("OrphanFile.ctg", orphan["file_name"]);

            Dictionary<string, object> sharedMain = FindRow(pages, "name", "SharedPage", "source_project", MainProject);
            Dictionary<string, object> sharedInc = FindRow(pages, "name", "SharedPage", "source_project", IncludeProject);
            Assert.True((bool)sharedMain["duplicate_in_chain"]);
            Assert.True((bool)sharedInc["duplicate_in_chain"]);

            Dictionary<string, object> incOnly = FindRow(pages, "name", "IncOnlyPage");
            Assert.Equal(IncludeProject, incOnly["source_project"]);
            Assert.Equal("Include Only", incOnly["title"]);

            Assert.Equal(8, data["total_count"]);
            Assert.Contains(result.Warnings, w => w.Contains("include_chain_broken") && w.Contains("MissingProj"));
        }

        // --------------------------------------------------------------
        // list_graphics_library
        // --------------------------------------------------------------

        [Fact]
        public void ListGraphicsLibraryReportsKindsAndSymbolsWithoutAttaching()
        {
            ToolResult result = Call("list_graphics_library", new Dictionary<string, object>
            {
                { "project_name", MainProject }
            });

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> entries = Rows(data["entries"]);

            Dictionary<string, object> template = FindRow(entries, "name", "Standard");
            Assert.Equal("template", template["kind"]);
            Assert.Equal(MainProject, template["source_project"]);

            Dictionary<string, object> incTemplate = FindRow(entries, "name", "incstyle");
            Assert.Equal("template", incTemplate["kind"]);
            Assert.Equal(IncludeProject, incTemplate["source_project"]);

            Dictionary<string, object> genieLib = FindRow(entries, "name", "mylib");
            Assert.Equal("genie_library", genieLib["kind"]);
            Assert.Equal("mylib.ctl", genieLib["file_name"]);

            Dictionary<string, object> incGenieLib = FindRow(entries, "name", "inclib");
            Assert.Equal("genie_library", incGenieLib["kind"]);
            Assert.Equal(IncludeProject, incGenieLib["source_project"]);

            Dictionary<string, object> superLib = FindRow(entries, "name", "mainsuper");
            Assert.Equal("super_genie_library", superLib["kind"]);

            Dictionary<string, object> pump = FindRow(entries, "name", "PumpSymbol");
            Assert.Equal("symbol", pump["kind"]);
            Assert.Equal("Symbol", pump["type"]);
            Assert.Equal("MainProj", pump["project"]);
            Assert.Equal("mylib", pump["library"]);
            Assert.Equal("PumpSymbol", pump["symbol_name"]);
            Assert.Equal(MainProject, pump["source_project"]);

            // Stored PROJECT passthrough vs chain source annotation.
            Dictionary<string, object> tank = FindRow(entries, "name", "TankSymbol");
            Assert.Equal("Include", tank["project"]);
            Assert.Equal(MainProject, tank["source_project"]);

            Dictionary<string, object> valve = FindRow(entries, "name", "ValveSymbol");
            Assert.Equal(IncludeProject, valve["source_project"]);

            Dictionary<string, object> counts = (Dictionary<string, object>)data["kind_counts"];
            Assert.Equal(2, counts["template"]);
            Assert.Equal(2, counts["genie_library"]);
            Assert.Equal(2, counts["super_genie_library"]);
            Assert.Equal(3, counts["symbol"]);

            // Filesystem/SYMBOL.DBF only: Builder was never attached.
            Assert.Empty(_bridge.CallLog);
        }

        // --------------------------------------------------------------
        // inspect_genie
        // --------------------------------------------------------------

        [Fact]
        public void InspectGenieMarksStandardFieldsAndCachesByStamp()
        {
            SeedMotorGenie();
            Dictionary<string, object> arguments = new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "genie_name", "Motor1" }
            };

            Dictionary<string, object> first = Data(Call("inspect_genie", arguments));
            Assert.False((bool)first["cached"]);
            Assert.Equal("mylib", first["library"]);
            Assert.Equal(MainProject, first["source_project"]);
            Assert.Equal("genie", first["kind"]);

            List<Dictionary<string, object>> parameters = Rows(first["parameters"]);
            Assert.Equal(4, parameters.Count);
            Dictionary<string, object> tag = FindRow(parameters, "name", "Tag");
            Assert.True((bool)tag["is_likely_standard"]);
            Dictionary<string, object> motorTag = FindRow(parameters, "name", "MotorTag");
            Assert.False((bool)motorTag["is_likely_standard"]);
            Assert.Equal("Pump01", motorTag["default_value"]);
            Dictionary<string, object> x = FindRow(parameters, "name", "X");
            Assert.True((bool)x["is_likely_standard"]);

            List<object> substitutions = (List<object>)first["substitution_parameters"];
            Assert.Equal(new object[] { "MotorTag" }, substitutions);
            Assert.Equal(1, _bridge.ProbeCallCount);

            Dictionary<string, object> second = Data(Call("inspect_genie", arguments));
            Assert.True((bool)second["cached"]);
            Assert.Equal(1, _bridge.ProbeCallCount);

            // Source library stamp change invalidates the cached probe.
            string libraryPath = ProjectFile(ProjectDir(MainProject), "mylib.ctl");
            using (FileStream stream = new FileStream(libraryPath, FileMode.Append, FileAccess.Write))
            {
                stream.WriteByte(42);
            }

            File.SetLastWriteTimeUtc(libraryPath, DateTime.UtcNow.AddMinutes(5));
            Dictionary<string, object> third = Data(Call("inspect_genie", arguments));
            Assert.False((bool)third["cached"]);
            Assert.Equal(2, _bridge.ProbeCallCount);
        }

        [Fact]
        public void InspectGenieHonoursLibraryRestrictionAndNotFound()
        {
            SeedMotorGenie();

            ToolResult wrongLibrary = Call("inspect_genie", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "genie_name", "Motor1" },
                { "library_name", "otherlib" }
            });
            Assert.Equal("not_found", ErrorCode(wrongLibrary));

            ToolResult missing = Call("inspect_genie", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "genie_name", "NoSuchGenie" }
            });
            Assert.Equal("not_found", ErrorCode(missing));
        }

        // --------------------------------------------------------------
        // inspect_graphics_page
        // --------------------------------------------------------------

        [Fact]
        public void InspectGraphicsPageReturnsObjectsByAnAndIdentityBlock()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject { ProjectName = MainProject, PageName = "Home", AnimationNumber = 11, ObjectType = "Genie" },
                new GraphicsPageObject { ProjectName = MainProject, PageName = "Home", AnimationNumber = 12, ObjectType = "Primitive" }
            };

            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "home" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.Equal("Home", data["page_name"]); // canonical PAGES casing
            Dictionary<string, object> page = (Dictionary<string, object>)data["page"];
            Assert.Equal(MainProject, page["source_project"]);
            Assert.Equal("Standard", page["template"]);
            Assert.Equal("Home Page", page["title"]);
            Assert.True((bool)page["has_file"]);
            Assert.True((bool)page["has_pages_row"]);

            List<Dictionary<string, object>> objects = Rows(data["objects"]);
            Assert.Equal(2, objects.Count);
            Assert.Equal(11, objects[0]["an"]);
            Assert.Equal("Genie", objects[0]["object_type"]);
            Assert.Equal("Genie", objects[0]["class"]);
            Assert.Equal(12, objects[1]["an"]);
            Assert.Equal("Primitive", objects[1]["object_type"]);
            Assert.Equal(2, data["object_count"]);
            Assert.Contains("AttachOrLaunch", _bridge.CallLog);
        }

        [Fact]
        public void InspectGraphicsPageEmitsRichFieldsOnlyWhenPresent()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 11,
                    ObjectType = "Text",
                    X = 100,
                    Y = 120,
                    Width = 200,
                    Height = 100,
                    FillColor = 77,
                    LineColor = 88,
                    Visibility = "visExpr",
                    AlarmIndicator = new AlarmIndicatorProperties { Enabled = true, Expr = "alarmExpr" },
                    Text = "Spike24Txt",
                    TextColor = 99,
                    TextFont = "Arial",
                    TextFontSize = 11,
                    DisplayValue = new DisplayValueProperties
                    {
                        Type = 3,
                        Values = new List<string> { "dispExpr", "", "", "", "" }
                    },
                    Touch = new TouchProperties { Action = 1, Expression = "touchExpr", RepeatRate = 1000 },
                    AccessGeneral = new AccessGeneralProperties { Name = "objName", Area = 1, Privilege = 2 }
                },
                new GraphicsPageObject { ProjectName = MainProject, PageName = "Home", AnimationNumber = 12, ObjectType = "Genie" }
            };

            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "home" }
            });

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> objects = Rows(data["objects"]);
            Assert.Equal(2, objects.Count);

            Dictionary<string, object> text = objects[0];
            Assert.Equal(11, text["an"]);
            Assert.Equal("Text", text["class"]);
            Assert.Equal(100, text["x"]);
            Assert.Equal(200, text["width"]);
            Assert.Equal(77, text["fill_color"]);
            Assert.Equal("visExpr", text["visibility"]);
            Dictionary<string, object> alarm = (Dictionary<string, object>)text["alarm_indicator"];
            Assert.Equal(true, alarm["enabled"]);
            Assert.Equal("alarmExpr", alarm["expr"]);
            Assert.False(alarm.ContainsKey("frame_color"));
            Assert.Equal("Spike24Txt", text["text"]);
            Assert.Equal(99, text["text_color"]);
            Assert.Equal("Arial", text["text_font"]);
            Dictionary<string, object> display = (Dictionary<string, object>)text["display_value"];
            Assert.Equal(3, display["type"]);
            Assert.Equal(new List<object> { "dispExpr", "", "", "", "" }, (List<object>)display["values"]);
            Dictionary<string, object> touch = (Dictionary<string, object>)text["touch"];
            Assert.Equal(1, touch["action"]);
            Assert.Equal("touchExpr", touch["expression"]);
            Dictionary<string, object> access = (Dictionary<string, object>)text["access_general"];
            Assert.Equal("objName", access["name"]);
            Assert.Equal(1, access["area"]);

            Dictionary<string, object> plain = objects[1];
            Assert.Equal(12, plain["an"]);
            Assert.Equal("Genie", plain["class"]);
            Assert.False(plain.ContainsKey("x"));
            Assert.False(plain.ContainsKey("fill_color"));
            Assert.False(plain.ContainsKey("alarm_indicator"));
            Assert.False(plain.ContainsKey("text"));
            Assert.False(plain.ContainsKey("genie_library"));
        }

        [Fact]
        public void InspectGraphicsPageEmitsTrueColorHexAndSuppressesLegacyMinusOne()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 11,
                    ObjectType = "SquareV3",
                    FillColor = -1,
                    LineColor = -1,
                    FillOnColorEx = 0x00FF0000,
                    FillOffColorEx = 0x0000FF00,
                    LineOnColorEx = 0x00112233,
                    LineOffColorEx = 0x00112233,
                    FillColorValue = GraphicsColorValue.Decode(0x00FF0000, 0x0000FF00),
                    LineColorValue = GraphicsColorValue.FromHex("#112233"),
                    TextColor = -1,
                    TextColorValue = GraphicsColorValue.FromHex("#AABBCC")
                }
            };

            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "home" }
            });

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> objects = Rows(data["objects"]);
            Dictionary<string, object> entry = Assert.Single(objects);

            Assert.False(entry.ContainsKey("fill_color"));
            Assert.False(entry.ContainsKey("line_color"));
            Assert.False(entry.ContainsKey("text_color"));
            Assert.Equal("#FF0000", entry["fill_color_hex"]);
            Assert.Equal("#00FF00", entry["fill_flash_color_hex"]);
            Assert.Equal("#112233", entry["line_color_hex"]);
            Assert.False(entry.ContainsKey("line_flash_color_hex"));
            Assert.Equal("#AABBCC", entry["text_color_hex"]);
            Assert.False(entry.ContainsKey("text_flash_color_hex"));
            Assert.Equal(0x00112233, entry["line_on_color_ex"]);
            Assert.Equal(0x00112233, entry["line_off_color_ex"]);
            Assert.Equal(0x00FF0000, entry["fill_on_color_ex"]);
        }

        [Fact]
        public void InspectGraphicsPageMissingFailsNotFoundBeforeAttach()
        {
            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "NoSuchPage" }
            });

            Assert.Equal("not_found", ErrorCode(result));
            Assert.Empty(_bridge.CallLog);
        }

        // --------------------------------------------------------------
        // create_graphics_page
        // --------------------------------------------------------------

        [Fact]
        public void CreateGraphicsPageFromTemplateBacksUpPagesAndIgnoresStudio()
        {
            // Studio Lockout guards DBF writes only; a running Studio
            // must not block this Builder-session operation.
            _host.StudioRunning = true;

            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "NewPage" },
                { "template_name", "Standard" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.False(string.IsNullOrEmpty(Convert.ToString(data["operation_id"])));
            Assert.Equal("builder_active_page", data["verified_via"]);

            List<object> backups = (List<object>)data["backups"];
            Assert.Single(backups);
            string backupPath = Convert.ToString(backups[0]);
            Assert.True(File.Exists(backupPath), "PAGES.DBF snapshot backup should exist: " + backupPath);
            Assert.StartsWith("pages.dbf.", Path.GetFileName(backupPath).ToLowerInvariant());
            Assert.StartsWith(Path.Combine(_backupsDirectory, MainProject), backupPath, StringComparison.OrdinalIgnoreCase);

            Dictionary<string, object> template = (Dictionary<string, object>)data["template"];
            Assert.Equal("Standard", template["style"]);
            Assert.Equal(MainProject, template["source_project"]);

            FakeGraphicsBuilderBridge.CreatedGraphicsPageRequest created = Assert.Single(_bridge.CreatedPages);
            Assert.Equal("NewPage", created.PageName);
            Assert.Equal("Standard", created.TemplateStyle);
            Assert.Equal(MainProject, created.TemplateProjectName);
            Assert.Null(created.TemplateName);
        }

        [Fact]
        public void CreateGraphicsPage_RuntimeRunningDoesNotBlock()
        {
            // Ticket #19 graphics exemption: create_graphics_page operates
            // through the Builder session itself and must NOT check
            // runtime_lockout.
            _host.RuntimeRunning = true;

            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "RuntimePage" },
                { "template_name", "Standard" }
            });

            Dictionary<string, object> data = Data(result);
            FakeGraphicsBuilderBridge.CreatedGraphicsPageRequest created = Assert.Single(_bridge.CreatedPages);
            Assert.Equal("RuntimePage", created.PageName);
            Assert.Equal("builder_active_page", data["verified_via"]);
        }

        [Fact]
        public void CreateGraphicsPageDottedTemplateResolvesIntoIncludeChain()
        {
            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "DottedPage" },
                { "template_name", "incstyle.some@XGA" }
            });

            Dictionary<string, object> data = Data(result);
            FakeGraphicsBuilderBridge.CreatedGraphicsPageRequest created = Assert.Single(_bridge.CreatedPages);
            Assert.Equal(IncludeProject, created.TemplateProjectName);
            Assert.Equal("incstyle", created.TemplateStyle);
            Assert.Equal("some@XGA", created.TemplateName);
            Assert.Equal("builder_active_page", data["verified_via"]);
        }

        [Fact]
        public void CreateGraphicsPageBlankWithoutTemplate()
        {
            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "BlankPage" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.Null(data["template"]);
            Assert.Null(data["template_name"]);
            FakeGraphicsBuilderBridge.CreatedGraphicsPageRequest created = Assert.Single(_bridge.CreatedPages);
            Assert.Null(created.TemplateStyle);
            Assert.Null(created.TemplateName);
        }

        [Fact]
        public void CreateGraphicsPageFailsWhenRowOrOrphanFileExists()
        {
            ToolResult byRow = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "rowonlypage" }
            });
            Assert.Equal("validation_failed", ErrorCode(byRow));
            Dictionary<string, object> rowDetails = ErrorDetails(byRow);
            Assert.Equal("page_exists", rowDetails["reason"]);
            Assert.True((bool)rowDetails["has_pages_row"]);

            ToolResult byFile = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "ORPHANFILE" }
            });
            Assert.Equal("validation_failed", ErrorCode(byFile));
            Dictionary<string, object> fileDetails = ErrorDetails(byFile);
            Assert.Equal("page_exists", fileDetails["reason"]);
            Assert.True((bool)fileDetails["has_file"]);

            Assert.Empty(_bridge.CreatedPages);
        }

        [Fact]
        public void CreateGraphicsPageMissingTemplateListsAvailable()
        {
            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "TemplateMissingPage" },
                { "template_name", "NopeStyle" }
            });

            Assert.Equal("validation_failed", ErrorCode(result));
            Dictionary<string, object> details = ErrorDetails(result);
            Assert.Equal("template_not_found", details["reason"]);
            List<Dictionary<string, object>> available = Rows(details["available_templates"]);
            Assert.Contains(available, t => string.Equals(Convert.ToString(t["name"]), "Standard", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(t["source_project"]), MainProject, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(available, t => string.Equals(Convert.ToString(t["name"]), "incstyle", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(t["source_project"]), IncludeProject, StringComparison.OrdinalIgnoreCase));
            Assert.Empty(_bridge.CreatedPages);
        }

        [Fact]
        public void CreateGraphicsPageSystemProjectIsBlocked()
        {
            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", "System" },
                { "page_name", "BlockedPage" }
            });

            Assert.Equal("system_project_readonly", ErrorCode(result));
            Assert.Empty(_bridge.CreatedPages);
        }

        [Fact]
        public void CreateGraphicsPageBridgeMismatchPropagates()
        {
            _bridge.OpenProjectOverride = "OtherProj";

            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "MismatchPage" }
            });

            Assert.Equal("builder_project_mismatch", ErrorCode(result));
            Assert.Empty(_bridge.CreatedPages);
        }
    }
}
