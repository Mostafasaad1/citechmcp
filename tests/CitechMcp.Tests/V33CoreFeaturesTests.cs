using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
    /// Pure <see cref="LayoutDiagnosticsAnalyzer"/> unit tests (#59 Slice 2):
    /// deterministic geometry, canvas coverage, out-of-bounds/clipped
    /// detection, and text-overlap rules. No I/O, no COM.
    /// </summary>
    public sealed class V33LayoutDiagnosticsAnalyzerTests
    {
        private static GraphicsPageObject Obj(int an, string type, int? x, int? y, int? w, int? h)
        {
            return new GraphicsPageObject
            {
                AnimationNumber = an,
                ObjectType = type,
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
        }

        private static GraphicsPageObject TextObj(int an, int x, int y, int w, int h, string text)
        {
            GraphicsPageObject obj = Obj(an, "Text", x, y, w, h);
            obj.Text = text;
            return obj;
        }

        private static PageAppearanceInfo Canvas(int? w, int? h)
        {
            return new PageAppearanceInfo { Width = w, Height = h };
        }

        private static Dictionary<string, object> Dict(object value)
        {
            return (Dictionary<string, object>)value;
        }

        private static List<object> Rows(object value)
        {
            return ((List<object>)value).ToList();
        }

        private static List<Dictionary<string, object>> DictRows(object value)
        {
            return Rows(value).Cast<Dictionary<string, object>>().ToList();
        }

        [Fact]
        public void EmptyPageHasZeroCountAndNoBoundsOrCanvas()
        {
            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(new List<GraphicsPageObject>(), null);

            Assert.Equal(0, diag["object_count"]);
            Assert.False(diag.ContainsKey("content_bounds"));
            Assert.Equal(0, diag["text_overlap_count"]);
            Assert.Empty(Rows(diag["text_overlaps"]));
            Assert.False(diag.ContainsKey("canvas_width"));
            Assert.False(diag.ContainsKey("canvas_coverage_pct"));
            Assert.False(diag.ContainsKey("out_of_bounds"));
            Assert.False(diag.ContainsKey("clipped_objects"));
        }

        [Fact]
        public void NullObjectsAndNullAppearanceAreGraceful()
        {
            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(null, null);

            Assert.Equal(0, diag["object_count"]);
            Assert.False(diag.ContainsKey("content_bounds"));
            Assert.Empty(Rows(diag["text_overlaps"]));
        }

        [Fact]
        public void CleanFullCanvasLayoutHasFullCoverageAndNoIssues()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 1920, 1080),
                TextObj(2, 100, 100, 200, 30, "Title")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(1920, 1080));

            Assert.Equal(2, diag["object_count"]);
            Dictionary<string, object> bounds = Dict(diag["content_bounds"]);
            Assert.Equal(0, bounds["min_x"]);
            Assert.Equal(0, bounds["min_y"]);
            Assert.Equal(1920, bounds["max_x"]);
            Assert.Equal(1080, bounds["max_y"]);
            Assert.Equal(1920, diag["canvas_width"]);
            Assert.Equal(1080, diag["canvas_height"]);
            Assert.Equal(100.0, diag["canvas_coverage_pct"]);
            Assert.Empty(Rows(diag["out_of_bounds"]));
            Assert.Empty(Rows(diag["clipped_objects"]));
            Assert.Equal(0, diag["text_overlap_count"]);
        }

        [Fact]
        public void CoverageUsesClampedContentBoundsSpan()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 100, 50, 200, 100),
                Obj(2, "SquareV3", 400, 150, 200, 100)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(1000, 500));

            Dictionary<string, object> bounds = Dict(diag["content_bounds"]);
            Assert.Equal(100, bounds["min_x"]);
            Assert.Equal(50, bounds["min_y"]);
            Assert.Equal(600, bounds["max_x"]);
            Assert.Equal(250, bounds["max_y"]);
            // Span 500x200 = 100000 of 500000 = 20.0%.
            Assert.Equal(20.0, diag["canvas_coverage_pct"]);
        }

        [Fact]
        public void CoverageIsZeroWhenAllContentOutsideCanvas()
        {
            var objects = new List<GraphicsPageObject> { Obj(1, "SquareV3", 5000, 5000, 100, 100) };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(1000, 500));

            Assert.Equal(0.0, diag["canvas_coverage_pct"]);
        }

        [Fact]
        public void OutOfBoundsFlagsNegativePositionAndCompletelyOutside()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(10, "Text", -10, 100, 50, 20),
                Obj(11, "Text", 2000, 100, 50, 20),
                Obj(12, "SquareV3", 100, 2000, 50, 20),
                Obj(13, "SquareV3", 100, 100, 50, 20)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(1920, 1080));
            List<Dictionary<string, object>> outOfBounds = DictRows(diag["out_of_bounds"]);

            Assert.Equal(3, outOfBounds.Count);
            Assert.Contains(outOfBounds, o => (int)o["an"] == 10 && Convert.ToString(o["reason"]) == "negative_position");
            Assert.Contains(outOfBounds, o => (int)o["an"] == 11 && Convert.ToString(o["reason"]) == "completely_outside_canvas");
            Assert.Contains(outOfBounds, o => (int)o["an"] == 12 && Convert.ToString(o["reason"]) == "completely_outside_canvas");
            Assert.DoesNotContain(outOfBounds, o => (int)o["an"] == 13);
            Dictionary<string, object> first = outOfBounds.First(o => (int)o["an"] == 10);
            Assert.Equal(-10, first["x"]);
            Assert.Equal("Text", first["object_type"]);
        }

        [Fact]
        public void ClippedObjectsFlagsStartingInsideButExtendingPastEdge()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(20, "SquareV3", 950, 450, 100, 100),
                Obj(21, "SquareV3", 0, 0, 1000, 500),
                Obj(22, "SquareV3", 2000, 0, 100, 100)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(1000, 500));
            List<Dictionary<string, object>> clipped = DictRows(diag["clipped_objects"]);

            Dictionary<string, object> entry = Assert.Single(clipped);
            Assert.Equal(20, entry["an"]);
            Assert.Equal(1050, entry["right"]);
            Assert.Equal(550, entry["bottom"]);
            Assert.Equal(950, entry["x"]);
            Assert.Equal(100, entry["width"]);
        }

        [Fact]
        public void TextTextOverlapDetectedAboveOnePixelTolerance()
        {
            var objects = new List<GraphicsPageObject>
            {
                TextObj(1, 100, 100, 200, 30, "Alpha"),
                TextObj(2, 150, 110, 200, 30, "Beta"),
                TextObj(3, 100, 500, 200, 30, "FarAway")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);
            List<Dictionary<string, object>> overlaps = DictRows(diag["text_overlaps"]);

            Assert.Equal(1, diag["text_overlap_count"]);
            Dictionary<string, object> entry = Assert.Single(overlaps);
            Assert.Equal(1, entry["an_a"]);
            Assert.Equal(2, entry["an_b"]);
            Assert.Equal(150, entry["overlap_width"]);
            Assert.Equal(20, entry["overlap_height"]);
            Assert.Equal("Alpha", entry["text_a"]);
            Assert.Equal("Beta", entry["text_b"]);
        }

        [Fact]
        public void OnePixelOrEdgeAdjacencyIsNotATextOverlap()
        {
            var objects = new List<GraphicsPageObject>
            {
                TextObj(1, 100, 100, 200, 30, "Alpha"),
                // Starts at y=129: exactly 1px of vertical overlap with
                // Alpha (bottom 130), inside the >1px tolerance.
                TextObj(2, 100, 129, 200, 30, "OnePixelBelow")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);

            Assert.Equal(0, diag["text_overlap_count"]);
        }

        [Fact]
        public void TextDeliberatelyCenteredInsideButtonIsSkipped()
        {
            GraphicsPageObject button = Obj(1, "Button", 100, 100, 200, 50);
            button.Button = new ButtonProperties { Text = "Start" };
            GraphicsPageObject label = TextObj(2, 150, 110, 100, 30, "Start");

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                new List<GraphicsPageObject> { button, label }, null);

            Assert.Equal(0, diag["text_overlap_count"]);
        }

        [Fact]
        public void TextPartiallyOverlappingButtonIsReported()
        {
            GraphicsPageObject button = Obj(1, "Button", 100, 100, 200, 50);
            button.Button = new ButtonProperties { Text = "Start" };
            GraphicsPageObject label = TextObj(2, 250, 120, 200, 30, "Straddling");

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                new List<GraphicsPageObject> { button, label }, null);
            List<Dictionary<string, object>> overlaps = DictRows(diag["text_overlaps"]);

            Assert.Equal(1, diag["text_overlap_count"]);
            Dictionary<string, object> entry = Assert.Single(overlaps);
            Assert.Equal(1, entry["an_a"]);
            Assert.Equal(2, entry["an_b"]);
            Assert.Equal(50, entry["overlap_width"]);
            Assert.Equal(30, entry["overlap_height"]);
            Assert.Equal("Start", entry["text_a"]);
            Assert.Equal("Straddling", entry["text_b"]);
        }

        [Fact]
        public void TextInsideSquareAndCircleCardsIsNeverReported()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 400, 300),
                Obj(2, "CircleV2", 500, 0, 300, 300),
                TextObj(3, 50, 50, 200, 30, "CardLabel"),
                TextObj(4, 550, 50, 200, 30, "GaugeLabel")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(1920, 1080));

            Assert.Equal(0, diag["text_overlap_count"]);
        }

        [Fact]
        public void ZeroSizeTextObjectsDoNotProduceOverlaps()
        {
            var objects = new List<GraphicsPageObject>
            {
                TextObj(1, 100, 100, 0, 30, "ZeroWidth"),
                TextObj(2, 100, 100, 200, 30, "Normal")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);

            Assert.Equal(0, diag["text_overlap_count"]);
        }

        [Fact]
        public void OverlapListIsCappedAtFiftyButCountIsTotal()
        {
            var objects = new List<GraphicsPageObject>();
            for (int i = 0; i < 30; i++)
            {
                objects.Add(TextObj(i + 1, 100, 100, 200, 30, "T" + i));
            }

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);

            // 30 choose 2 = 435 overlapping pairs, list capped at 50.
            Assert.Equal(435, diag["text_overlap_count"]);
            Assert.Equal(50, Rows(diag["text_overlaps"]).Count);
        }

        [Fact]
        public void MissingCanvasOmitsCanvasFieldsButKeepsBoundsAndOverlaps()
        {
            var objects = new List<GraphicsPageObject>
            {
                TextObj(1, 100, 100, 200, 30, "Alpha"),
                TextObj(2, 150, 110, 200, 30, "Beta")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, new PageAppearanceInfo());

            Assert.True(diag.ContainsKey("content_bounds"));
            Assert.Equal(1, diag["text_overlap_count"]);
            Assert.False(diag.ContainsKey("canvas_width"));
            Assert.False(diag.ContainsKey("canvas_height"));
            Assert.False(diag.ContainsKey("canvas_coverage_pct"));
            Assert.False(diag.ContainsKey("out_of_bounds"));
            Assert.False(diag.ContainsKey("clipped_objects"));
        }

        [Fact]
        public void ZeroCanvasDimensionsAreTreatedAsUnavailable()
        {
            var objects = new List<GraphicsPageObject> { Obj(1, "SquareV3", 0, 0, 10, 10) };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(0, 0));

            Assert.False(diag.ContainsKey("canvas_width"));
            Assert.False(diag.ContainsKey("canvas_coverage_pct"));
        }

        [Fact]
        public void PartialGeometryObjectsAreExcludedFromCountAndBounds()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 10, 20, 100, 50),
                Obj(2, "SquareV3", 500, null, 100, 50),
                Obj(3, "Text", null, null, null, null)
            };
            objects[2].Text = "NoGeometry";

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Canvas(1920, 1080));

            Assert.Equal(1, diag["object_count"]);
            Dictionary<string, object> bounds = Dict(diag["content_bounds"]);
            Assert.Equal(10, bounds["min_x"]);
            Assert.Equal(20, bounds["min_y"]);
            Assert.Equal(110, bounds["max_x"]);
            Assert.Equal(70, bounds["max_y"]);
            Assert.Empty(Rows(diag["out_of_bounds"]));
        }
    }

    /// <summary>
    /// Integration tests for #59 Slices 1 and 3 plus the
    /// <c>inspect_graphics_page</c> <c>layout_diagnostics</c> emission
    /// (Slice 2), through the dispatch boundary against temp fixture
    /// Projects and the fake Builder bridge. Strictly offline.
    /// </summary>
    public sealed class V33CoreFeaturesTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const string SaProject = "SA_Include";
        private static readonly byte[] OriginalPageBytes = { 1, 2, 3, 4, 5 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public V33CoreFeaturesTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpV33CoreTests-" + Guid.NewGuid().ToString("N"));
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
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);
            _host.Projects[SaProject] = ProjectDir(SaProject);

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(MutateGraphicsPageTool.CreateDefinition());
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
                if (Directory.Exists(_root)) Directory.Delete(_root, true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        // ------------------------------------------------------------------
        // Fixture projects
        // ------------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();

            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(mainDir, "PAGES.DBF"));
            RewriteTable(mainDir, "PAGES.DBF",
                Row(Tuple.Create("NAME", "Home"), Tuple.Create("TITLE", "Home Page")),
                Row(Tuple.Create("NAME", "OldPage"), Tuple.Create("TITLE", "Old Page")));
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctg"), (byte[])OriginalPageBytes.Clone());
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(mainDir, "variable.DBF"));
            RewriteTable(mainDir, "variable.DBF",
                Row(Tuple.Create("NAME", "Tank_Level")),
                Row(Tuple.Create("NAME", "SB_SteamPressure")),
                Row(Tuple.Create("NAME", "PressureOnlyVar")));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(mainDir, "equip.DBF"));
            RewriteTable(mainDir, "equip.DBF", Row(Tuple.Create("NAME", "Equip1")));
            File.Copy(Path.Combine(fixture, "Trend.dbf"), ProjectFile(mainDir, "Trend.dbf"));
            RewriteTable(mainDir, "Trend.dbf",
                Row(Tuple.Create("NAME", "Tr_TankLevel"), Tuple.Create("EXPR", "Tank_Level")),
                Row(Tuple.Create("NAME", "Tr_SteamPressure"), Tuple.Create("EXPR", "SB_SteamPressure")));
            File.Copy(Path.Combine(fixture, "param.DBF"), ProjectFile(mainDir, "param.DBF"));
            RewriteParam(mainDir,
                ParamRec("Page", "Startup", "OldPage", "old startup"),
                ParamRec("General", "TagDB", "1", ""));
            File.Copy(Path.Combine(fixture, "Standard.ctt"), ProjectFile(mainDir, "Standard.ctt"));
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(includeDir, "variable.DBF"));
            RewriteTable(includeDir, "variable.DBF",
                Row(Tuple.Create("NAME", "IncludeVar")));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(includeDir, "equip.DBF"));
            RewriteTable(includeDir, "equip.DBF", Row(Tuple.Create("NAME", "IncludeEquip")));
            File.Copy(Path.Combine(fixture, "Trend.dbf"), ProjectFile(includeDir, "Trend.dbf"));
            RewriteTable(includeDir, "Trend.dbf",
                Row(Tuple.Create("NAME", "Tr_IncludeOnly"), Tuple.Create("EXPR", "IncludeVar")));
            WriteIncludeDbf(includeDir);

            string saDir = ProjectDir(SaProject);
            Directory.CreateDirectory(saDir);
            WriteIncludeDbf(saDir);
        }

        private string ProjectDir(string projectName)
        {
            return Path.Combine(_userRoot, projectName);
        }

        private static string ProjectFile(string projectDirectory, params string[] parts)
        {
            string path = projectDirectory;
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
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

        private static Dictionary<string, string> ParamRec(string section, string name, string value, string comment)
        {
            return Row(
                Tuple.Create("SECTION", section), Tuple.Create("NAME", name),
                Tuple.Create("DATA", value), Tuple.Create("COMMENT", comment));
        }

        private static void RewriteTable(string projectDirectory, string fileName, params Dictionary<string, string>[] rows)
        {
            string path = ProjectFile(projectDirectory, fileName);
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

        private void RewriteParam(string projectDirectory, params Dictionary<string, string>[] rows)
        {
            RewriteTable(projectDirectory, "param.DBF", rows);
        }

        private List<Dictionary<string, object>> ReadParams()
        {
            string path = ProjectFile(ProjectDir(MainProject), "param.DBF");
            DbfTableFile table = DbfTableFile.ReadFromFile(path);
            var rows = new List<Dictionary<string, object>>();
            foreach (DbfRecord record in table.Records)
            {
                if (record.IsDeleted) continue;
                rows.Add(new Dictionary<string, object>
                {
                    { "SECTION", FieldStr(record.Values, "SECTION") },
                    { "NAME", FieldStr(record.Values, "NAME") },
                    { "DATA", FieldStr(record.Values, "DATA") },
                    { "COMMENT", FieldStr(record.Values, "COMMENT") }
                });
            }

            return rows;
        }

        private static string FieldStr(IReadOnlyDictionary<string, object> values, string field)
        {
            object value;
            if (values != null && values.TryGetValue(field, out value) && value != null)
            {
                return Convert.ToString(value).Trim();
            }

            return string.Empty;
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
                ProjectFile(projectDirectory, "INCLUDE.DBF"),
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

        // ------------------------------------------------------------------
        // Call helpers
        // ------------------------------------------------------------------

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private static Dictionary<string, object> Data(ToolResult result)
        {
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            return (Dictionary<string, object>)result.Data;
        }

        private static Dictionary<string, object> ErrorDetails(ToolResult result)
        {
            Assert.False(result.Ok, "expected failure");
            return (Dictionary<string, object>)result.Error.Details;
        }

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok, "expected failure");
            return result.Error.Code.ToWireString();
        }

        private static string Flattened(object value)
        {
            if (value == null) return string.Empty;
            var dict = value as Dictionary<string, object>;
            if (dict != null)
            {
                return string.Join(" ", dict.Values.Select(Flattened));
            }

            var list = value as System.Collections.IEnumerable;
            if (list != null && !(value is string))
            {
                var parts = new List<string>();
                foreach (object item in list) parts.Add(Flattened(item));
                return string.Join(" ", parts);
            }

            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        }

        private static List<Dictionary<string, object>> DictRows(object value)
        {
            return ((List<object>)value).Cast<Dictionary<string, object>>().ToList();
        }

        private static Dictionary<string, object> Op(params object[] keysAndValues)
        {
            var op = new Dictionary<string, object>();
            for (int i = 0; i < keysAndValues.Length; i += 2)
            {
                op[(string)keysAndValues[i]] = keysAndValues[i + 1];
            }

            return op;
        }

        private Dictionary<string, object> MutateArgs(params Dictionary<string, object>[] operations)
        {
            return new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" },
                { "operations", operations.Cast<object>().ToList() }
            };
        }

        private static Dictionary<string, object> Pen(string expression)
        {
            return new Dictionary<string, object> { { "expression", expression }, { "color", "#FF0000" } };
        }

        private static List<Dictionary<string, object>> TrendWarnings(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> warnings = DictRows(data["warnings"]);
            return warnings.Where(w =>
                string.Equals(Convert.ToString(w["field"]), "trend.pens", StringComparison.Ordinal)).ToList();
        }

        private static bool HasTrendMessage(ToolResult result, Dictionary<string, object> data, string needle)
        {
            if (Flattened(data["warnings"]).IndexOf(needle, StringComparison.Ordinal) >= 0) return true;
            foreach (string warning in result.Warnings)
            {
                if (warning != null && warning.IndexOf(needle, StringComparison.Ordinal) >= 0) return true;
            }

            return false;
        }

        // ------------------------------------------------------------------
        // Slice 1: TREND.DBF pen validation
        // ------------------------------------------------------------------

        [Fact]
        public void ValidOwnTrendTagPenProducesNoTrendWarnings()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("Tr_TankLevel") })));

            Dictionary<string, object> data = Data(result);
            Assert.Empty(TrendWarnings(data));
            Assert.False(HasTrendMessage(result, data, "Trend pen"));
        }

        [Fact]
        public void ValidTrendTagMatchingIsCaseInsensitiveAndTrimmed()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("  tr_tanklevel  ") })));

            Dictionary<string, object> data = Data(result);
            Assert.Empty(TrendWarnings(data));
        }

        [Fact]
        public void ValidIncludeTrendTagPenProducesNoTrendWarnings()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("Tr_IncludeOnly") })));

            Dictionary<string, object> data = Data(result);
            Assert.Empty(TrendWarnings(data));
            Assert.False(HasTrendMessage(result, data, "Trend pen"));
        }

        [Fact]
        public void VariableTagPenWithTrendExprSuggestsExactTrendTag()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("SB_SteamPressure") })));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = TrendWarnings(data);
            Assert.Single(warnings);
            string expected = "Trend pen 'SB_SteamPressure' is not a Trend Tag in TREND.DBF (Citect Trend Objects plot Trend Tags, not raw Variable Tags); did you mean Trend Tag 'Tr_SteamPressure' (EXPR='SB_SteamPressure')?";
            Assert.True(HasTrendMessage(result, data, expected), "expected suggestion warning: " + expected);
            Assert.Equal("SB_SteamPressure", Convert.ToString(warnings[0]["reference"]));
        }

        [Fact]
        public void VariableTagPenWithoutTrendExprWarnsVariableTagMessage()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("PressureOnlyVar") })));

            Dictionary<string, object> data = Data(result);
            Assert.Single(TrendWarnings(data));
            string expected = "Trend pen 'PressureOnlyVar' names a Variable Tag in VARIABLE.DBF rather than a Trend Tag in TREND.DBF; Citect Trend Objects require Trend Tag names from TREND.DBF (create a Trend Tag via bulk_upsert_trends first) or the chart will render blank at Runtime.";
            Assert.True(HasTrendMessage(result, data, expected), "expected variable-tag warning: " + expected);
        }

        [Fact]
        public void UnknownPenWarnsNotFoundInTrendDbf()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("GhostTag123") })));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = TrendWarnings(data);
            Assert.Single(warnings);
            Assert.Equal("GhostTag123", Convert.ToString(warnings[0]["reference"]));
            Assert.Equal("trend.pens", Convert.ToString(warnings[0]["field"]));
            string expected = "Trend pen 'GhostTag123' was not found in TREND.DBF across Project 'MainProj' or its Include chain.";
            Assert.True(HasTrendMessage(result, data, expected), "expected not-found warning: " + expected);
        }

        [Fact]
        public void FunctionCallPenIsExemptFromTrendTagCheck()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("SomeFunc(Tank_Level)") })));

            Dictionary<string, object> data = Data(result);
            Assert.Empty(TrendWarnings(data));
            Assert.False(HasTrendMessage(result, data, "Trend pen"));
        }

        [Fact]
        public void LiteralPenIsExemptFromTrendTagCheck()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("42") })));

            Dictionary<string, object> data = Data(result);
            Assert.Empty(TrendWarnings(data));
        }

        [Fact]
        public void SetPropertiesTrendPenUsesTrendValidation()
        {
            var trendBlock = new Dictionary<string, object>
            {
                { "samples", 111 },
                { "pixels_per_sample", 2 },
                { "pens", new List<object> { Pen("SB_SteamPressure") } }
            };

            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "set_properties", "an", 11,
                    "properties", new Dictionary<string, object> { { "trend", trendBlock } })));

            Dictionary<string, object> data = Data(result);
            Assert.Single(TrendWarnings(data));
            Assert.True(HasTrendMessage(result, data, "did you mean Trend Tag 'Tr_SteamPressure'"));
        }

        [Fact]
        public void SetPropertiesValidTrendPenProducesNoWarnings()
        {
            var trendBlock = new Dictionary<string, object>
            {
                { "pens", new List<object> { Pen("Tr_TankLevel") } }
            };

            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "set_properties", "an", 11,
                    "properties", new Dictionary<string, object> { { "trend", trendBlock } })));

            Dictionary<string, object> data = Data(result);
            Assert.Empty(TrendWarnings(data));
        }

        [Fact]
        public void InlineTrendBlockOnPlacementUsesTrendValidation()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 20,
                    "properties", new Dictionary<string, object>
                    {
                        {
                            "trend", new Dictionary<string, object>
                            {
                                { "pens", new List<object> { Pen("GhostInline") } }
                            }
                        }
                    })));

            Dictionary<string, object> data = Data(result);
            Assert.Single(TrendWarnings(data));
            Assert.True(HasTrendMessage(result, data, "Trend pen 'GhostInline' was not found in TREND.DBF"));
        }

        [Fact]
        public void MissingTrendDbfIsGracefullyEmptySet()
        {
            File.Delete(ProjectFile(ProjectDir(MainProject), "Trend.dbf"));
            File.Delete(ProjectFile(ProjectDir(IncludeProject), "Trend.dbf"));

            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("Tr_TankLevel") })));

            Dictionary<string, object> data = Data(result);
            Assert.Single(TrendWarnings(data));
            Assert.True(HasTrendMessage(result, data, "was not found in TREND.DBF across Project 'MainProj'"));
        }

        [Fact]
        public void ExprMatchIsCaseInsensitiveAndTrimmed()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("  sb_steampressure  ") })));

            Dictionary<string, object> data = Data(result);
            Assert.Single(TrendWarnings(data));
            Assert.True(HasTrendMessage(result, data, "did you mean Trend Tag 'Tr_SteamPressure' (EXPR='sb_steampressure')?"));
        }

        [Fact]
        public void MixedPensOnlyWarnForInvalidPens()
        {
            ToolResult result = Call("mutate_graphics_page", MutateArgs(
                Op("kind", "place_trend", "x", 10, "y", 20,
                    "pens", new List<object> { Pen("Tr_TankLevel"), Pen("GhostTag123"), Pen("Tr_IncludeOnly") })));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = TrendWarnings(data);
            Assert.Single(warnings);
            Assert.Equal("GhostTag123", Convert.ToString(warnings[0]["reference"]));
        }

        // ------------------------------------------------------------------
        // Slice 2 integration: inspect_graphics_page layout_diagnostics
        // ------------------------------------------------------------------

        [Fact]
        public void InspectEmitsLayoutDiagnosticsFromObjectGeometryAndAppearance()
        {
            _bridge.PageAppearanceToReturn = new PageAppearanceInfo { Width = 1920, Height = 1080 };
            GraphicsPageObject square = new GraphicsPageObject
            {
                AnimationNumber = 1, ObjectType = "SquareV3", X = 0, Y = 0, Width = 1920, Height = 1080
            };
            GraphicsPageObject labelA = new GraphicsPageObject
            {
                AnimationNumber = 2, ObjectType = "Text", X = 100, Y = 100, Width = 200, Height = 30, Text = "Alpha"
            };
            GraphicsPageObject labelB = new GraphicsPageObject
            {
                AnimationNumber = 3, ObjectType = "Text", X = 150, Y = 110, Width = 200, Height = 30, Text = "Beta"
            };
            _bridge.PageObjects = new List<GraphicsPageObject> { square, labelA, labelB };

            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.True(data.ContainsKey("layout_diagnostics"), "layout_diagnostics must be emitted by default");
            var diag = (Dictionary<string, object>)data["layout_diagnostics"];
            Assert.Equal(3, diag["object_count"]);
            Assert.Equal(1920, diag["canvas_width"]);
            Assert.Equal(1080, diag["canvas_height"]);
            Assert.Equal(100.0, diag["canvas_coverage_pct"]);
            Assert.Equal(1, diag["text_overlap_count"]);
            var bounds = (Dictionary<string, object>)diag["content_bounds"];
            Assert.Equal(0, bounds["min_x"]);
            Assert.Equal(1920, bounds["max_x"]);
        }

        [Fact]
        public void InspectLayoutDiagnosticsGracefulWithoutAppearance()
        {
            _bridge.PageAppearanceToReturn = null;
            GraphicsPageObject only = new GraphicsPageObject
            {
                AnimationNumber = 1, ObjectType = "SquareV3", X = 10, Y = 20, Width = 100, Height = 50
            };
            _bridge.PageObjects = new List<GraphicsPageObject> { only };

            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Dictionary<string, object> data = Data(result);
            var diag = (Dictionary<string, object>)data["layout_diagnostics"];
            Assert.Equal(1, diag["object_count"]);
            Assert.True(diag.ContainsKey("content_bounds"));
            Assert.False(diag.ContainsKey("canvas_width"));
        }

        // ------------------------------------------------------------------
        // Slice 3: create_graphics_page(set_as_startup)
        // ------------------------------------------------------------------

        private Dictionary<string, object> CreateArgs(string pageName, object setAsStartup)
        {
            var args = new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", pageName }
            };
            if (setAsStartup != null)
            {
                args["set_as_startup"] = setAsStartup;
            }

            return args;
        }

        private static string ParamValue(List<Dictionary<string, object>> rows, string section, string name)
        {
            foreach (Dictionary<string, object> row in rows)
            {
                if (string.Equals(Convert.ToString(row["SECTION"]), section, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Convert.ToString(row["NAME"]), name, StringComparison.OrdinalIgnoreCase))
                {
                    return Convert.ToString(row["DATA"]);
                }
            }

            return null;
        }

        [Fact]
        public void SetAsStartupFalseDefaultIgnoresStudioAndRuntimeAndSkipsParam()
        {
            _host.StudioRunning = true;
            _host.RuntimeRunning = true;

            ToolResult result = Call("create_graphics_page", CreateArgs("FalseDefaultPage", null));

            Dictionary<string, object> data = Data(result);
            Assert.Single(_bridge.CreatedPages);
            Assert.False(data.ContainsKey("startup_parameters_written"));
            Assert.Equal("OldPage", ParamValue(ReadParams(), "Page", "Startup"));
            Assert.Null(ParamValue(ReadParams(), "MultiMonitors", "StartupPageScreen1"));
            Assert.DoesNotContain(((List<object>)data["backups"]).Cast<object>(),
                b => Convert.ToString(b).IndexOf("param", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public void SetAsStartupExplicitFalseIgnoresStudioAndRuntime()
        {
            _host.StudioRunning = true;
            _host.RuntimeRunning = true;

            ToolResult result = Call("create_graphics_page", CreateArgs("ExplicitFalsePage", false));

            Data(result);
            Assert.Single(_bridge.CreatedPages);
            Assert.Equal("OldPage", ParamValue(ReadParams(), "Page", "Startup"));
        }

        [Fact]
        public void SetAsStartupTrueStudioRunningFailsBeforeBuilderAndParam()
        {
            _host.StudioRunning = true;

            ToolResult result = Call("create_graphics_page", CreateArgs("StudioBlockedPage", true));

            Assert.Equal("studio_lockout", ErrorCode(result));
            Assert.Equal("studio_running", Convert.ToString(ErrorDetails(result)["reason"]));
            Assert.Empty(_bridge.CreatedPages);
            Assert.Equal(0, _bridge.CreatePageCallCount);
            Assert.Equal("OldPage", ParamValue(ReadParams(), "Page", "Startup"));
        }

        [Fact]
        public void SetAsStartupTrueWithOnlyGraphicsBuilderCompanionStudioPassesLockout()
        {
            // Ticket #61 live refinement (6-run evidence): a bound Graphics
            // Builder session always carries a CitectIDE Project Editor
            // companion parented by CtDraw32, and closing/killing that
            // companion kills the Builder through the shared kernel. Only an
            // INDEPENDENT Studio session must block the scoped lane.
            _host.StudioRunning = true;
            _host.StudioIsGraphicsBuilderCompanion = true;
            _host.GraphicsBuilderRunning = true;

            ToolResult result = Call("create_graphics_page", CreateArgs("CompanionStartupPage", true));

            Dictionary<string, object> data = Data(result);
            Assert.Single(_bridge.CreatedPages);
            Assert.Equal("CompanionStartupPage", ParamValue(ReadParams(), "Page", "Startup"));
            Assert.Contains(DictRows(data["startup_parameters_written"]), w =>
                Convert.ToString(w["section"]) == "Page" && Convert.ToString(w["name"]) == "Startup");
        }

        [Fact]
        public void SetAsStartupTrueWithIndependentStudioStillBlockedWhenBuilderRunning()
        {
            // A genuinely independent Studio session (plus a Builder) still
            // blocks: the companion refinement must not weaken the lockout.
            _host.StudioRunning = true;
            _host.StudioIsGraphicsBuilderCompanion = false;
            _host.GraphicsBuilderRunning = true;

            ToolResult result = Call("create_graphics_page", CreateArgs("IndependentBlockedPage", true));

            Assert.Equal("studio_lockout", ErrorCode(result));
            Assert.Equal("studio_running", Convert.ToString(ErrorDetails(result)["reason"]));
            Assert.Empty(_bridge.CreatedPages);
            Assert.Equal("OldPage", ParamValue(ReadParams(), "Page", "Startup"));
        }

        [Fact]
        public void SetAsStartupTrueRuntimeRunningFailsBeforeBuilderAndParam()
        {
            _host.RuntimeRunning = true;

            ToolResult result = Call("create_graphics_page", CreateArgs("RuntimeBlockedPage", true));

            Assert.Equal("runtime_lockout", ErrorCode(result));
            Assert.Equal("runtime_running", Convert.ToString(ErrorDetails(result)["reason"]));
            Assert.Empty(_bridge.CreatedPages);
            Assert.Equal(0, _bridge.CreatePageCallCount);
            Assert.Equal("OldPage", ParamValue(ReadParams(), "Page", "Startup"));
        }

        [Fact]
        public void SetAsStartupTrueCleanNonSaWritesOnlyPageStartupWithParamBackup()
        {
            ToolResult result = Call("create_graphics_page", CreateArgs("NewStartup", true));

            Dictionary<string, object> data = Data(result);
            Assert.Single(_bridge.CreatedPages);
            Assert.Equal("NewStartup", ParamValue(ReadParams(), "Page", "Startup"));
            Assert.Null(ParamValue(ReadParams(), "MultiMonitors", "StartupPageScreen1"));
            Assert.Equal("1", ParamValue(ReadParams(), "General", "TagDB"));

            var written = DictRows(data["startup_parameters_written"]);
            Dictionary<string, object> entry = Assert.Single(written);
            Assert.Equal("Page", entry["section"]);
            Assert.Equal("Startup", entry["name"]);
            Assert.Equal("NewStartup", entry["value"]);

            string operationId = Convert.ToString(data["operation_id"]);
            Assert.False(string.IsNullOrEmpty(operationId));
            List<object> backups = (List<object>)data["backups"];
            Assert.Contains(backups.Cast<object>(), b =>
            {
                string path = Convert.ToString(b);
                return path.IndexOf("param", StringComparison.OrdinalIgnoreCase) >= 0
                    && path.IndexOf(operationId.Substring(0, 8), StringComparison.Ordinal) >= 0
                    && File.Exists(path);
            });
            // PAGES snapshot shares the same operation token.
            Assert.Contains(backups.Cast<object>(), b =>
                Convert.ToString(b).IndexOf(operationId.Substring(0, 8), StringComparison.Ordinal) >= 0);
        }

        [Fact]
        public void SetAsStartupTrueOnSaProjectWritesMultiMonitorsToo()
        {
            WriteIncludeDbf(ProjectDir(MainProject), IncludeProject, SaProject);

            ToolResult result = Call("create_graphics_page", CreateArgs("SaStartup", true));

            Dictionary<string, object> data = Data(result);
            Assert.Single(_bridge.CreatedPages);
            Assert.Equal("SaStartup", ParamValue(ReadParams(), "Page", "Startup"));
            Assert.Equal("SaStartup", ParamValue(ReadParams(), "MultiMonitors", "StartupPageScreen1"));

            var written = DictRows(data["startup_parameters_written"]);
            Assert.Equal(2, written.Count);
            Assert.Contains(written, w => Convert.ToString(w["section"]) == "MultiMonitors"
                && Convert.ToString(w["name"]) == "StartupPageScreen1"
                && Convert.ToString(w["value"]) == "SaStartup");
        }

        [Fact]
        public void SetAsStartupTrueWithExistingMultiMonitorsRowWritesSecondKeyWithoutSa()
        {
            RewriteParam(ProjectDir(MainProject),
                ParamRec("Page", "Startup", "OldPage", "old"),
                ParamRec("MultiMonitors", "SomeOtherScreen", "something", "existing multi"));

            ToolResult result = Call("create_graphics_page", CreateArgs("MultiStartup", true));

            Dictionary<string, object> data = Data(result);
            Assert.Equal("MultiStartup", ParamValue(ReadParams(), "Page", "Startup"));
            Assert.Equal("MultiStartup", ParamValue(ReadParams(), "MultiMonitors", "StartupPageScreen1"));
            Assert.Equal("something", ParamValue(ReadParams(), "MultiMonitors", "SomeOtherScreen"));
            Assert.Equal(2, DictRows(data["startup_parameters_written"]).Count);
        }

        [Fact]
        public void SetAsStartupTrueUpdatesExistingMultiMonitorsStartupValue()
        {
            RewriteParam(ProjectDir(MainProject),
                ParamRec("Page", "Startup", "OldPage", "old"),
                ParamRec("MultiMonitors", "StartupPageScreen1", "OldScreen", "old screen"));

            ToolResult result = Call("create_graphics_page", CreateArgs("UpdatedStartup", true));

            Data(result);
            Assert.Equal("UpdatedStartup", ParamValue(ReadParams(), "MultiMonitors", "StartupPageScreen1"));
            // Still exactly one such row (patch, not duplicate create).
            int count = ReadParams().Count(r =>
                string.Equals(Convert.ToString(r["SECTION"]), "MultiMonitors", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(r["NAME"]), "StartupPageScreen1", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, count);
        }

        [Theory]
        [InlineData("yes")]
        [InlineData(123)]
        public void SetAsStartupNonBooleanIsRejectedBeforeBuilder(object badValue)
        {
            // int via object path: the string case arrives as a string, numeric as int.
            ToolResult result = Call("create_graphics_page", CreateArgs("BadBoolPage", badValue));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Empty(_bridge.CreatedPages);
            Assert.Equal("OldPage", ParamValue(ReadParams(), "Page", "Startup"));
        }

        [Fact]
        public void SetAsStartupDuplicateStartupRowFailsWithoutCreatingOrphanParamBackup()
        {
            RewriteParam(ProjectDir(MainProject),
                ParamRec("Page", "Startup", "OldA", "dup a"),
                ParamRec("Page", "Startup", "OldB", "dup b"));

            int paramBackupsBefore = Directory.GetFiles(_backupsDirectory, "*param*", SearchOption.AllDirectories).Length;

            ToolResult result = Call("create_graphics_page", CreateArgs("DupParamPage", true));

            Assert.False(result.Ok);
            Assert.Equal("validation_failed", ErrorCode(result));
            int paramBackupsAfter = Directory.GetFiles(_backupsDirectory, "*param*", SearchOption.AllDirectories).Length;
            Assert.Equal(paramBackupsBefore, paramBackupsAfter);
        }

        [Fact]
        public void ToolCountStays57AndDescriptionsDocumentV33Features()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(66, registry.Definitions.Count);

            ToolDefinition create = null;
            ToolDefinition inspect = null;
            foreach (ToolDefinition definition in registry.Definitions)
            {
                if (definition.Name == "create_graphics_page") create = definition;
                if (definition.Name == "inspect_graphics_page") inspect = definition;
            }

            Assert.NotNull(create);
            Assert.Contains("set_as_startup", create.Description);
            Assert.Contains("Startup", create.Description);
            var schema = (Dictionary<string, object>)create.InputSchema;
            var properties = (Dictionary<string, object>)schema["properties"];
            Assert.True(properties.ContainsKey("set_as_startup"));
            var setProp = (Dictionary<string, object>)properties["set_as_startup"];
            Assert.Equal("boolean", setProp["type"]);

            Assert.NotNull(inspect);
            Assert.Contains("layout_diagnostics", inspect.Description);
        }
    }
}
