using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #53 (ADR-0021 §6): real P&amp;ID geometry
    /// (<c>place_pipe</c>, <c>place_polygon</c>), live
    /// <c>place_trend</c> / <c>set_properties.trend</c>, and safe
    /// <c>import_image</c> — service tests against a minimal temp
    /// Project + FakeGraphicsBuilderBridge, bridge tests against the
    /// scripted FakeComInvoker. Strictly offline: no Builder contact.
    /// </summary>
    public sealed class PidGeometryAndTrendServiceTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private static readonly byte[] OriginalPageBytes = { 1, 2, 3, 4, 5 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly string _imagesDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public PidGeometryAndTrendServiceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpPidGeometryTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            _imagesDirectory = Path.Combine(_root, "images");
            string mainDir = Path.Combine(_userRoot, MainProject);
            Directory.CreateDirectory(mainDir);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);
            Directory.CreateDirectory(_imagesDirectory);
            File.WriteAllBytes(Path.Combine(mainDir, "Home.ctg"), (byte[])OriginalPageBytes.Clone());

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = mainDir;

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(MutateGraphicsPageTool.CreateDefinition());
            _registry.Register(InspectGraphicsPageTool.CreateDefinition());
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

        private ToolResult Call(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("mutate_graphics_page", arguments, _context);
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

        private static List<object> Rows(object value)
        {
            return ((List<object>)value).ToList();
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

        private static List<object> Points(params int[] xy)
        {
            var points = new List<object>();
            for (int i = 0; i + 1 < xy.Length; i += 2)
            {
                points.Add(new Dictionary<string, object> { { "x", xy[i] }, { "y", xy[i + 1] } });
            }

            return points;
        }

        private static Dictionary<string, object> Pen(string expression, object color)
        {
            var pen = new Dictionary<string, object> { { "expression", expression } };
            if (color != null) pen["color"] = color;
            return pen;
        }

        private string WriteImage(string fileName, long length)
        {
            string path = Path.Combine(_imagesDirectory, fileName);
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                stream.SetLength(length);
            }

            return path;
        }

        // ------------------------------------------------------------------
        // place_pipe
        // ------------------------------------------------------------------

        [Fact]
        public void PlacePipeMultiVertexWithRefAndInlineProperties()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "place_pipe", "points", Points(10, 20, 110, 20, 110, 120), "ref", "pipe1",
                    "properties", new Dictionary<string, object> { { "fill_color", "#112233" }, { "line_color", 5 } }),
                Op("kind", "set_properties", "an", "$pipe1",
                    "properties", new Dictionary<string, object> { { "visibility", "Tank_Level > 0" } })));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["pipe1"]);

            GraphicsPageMutation applied = _bridge.AppliedMutations[0];
            Assert.Equal("place_pipe", applied.Operation);
            Assert.Equal("pipe1", applied.Ref);
            Assert.Equal(3, applied.Points.Count);
            Assert.Equal(10, applied.Points[0].X);
            Assert.Equal(20, applied.Points[0].Y);
            Assert.Equal(110, applied.Points[2].X);
            Assert.Equal(120, applied.Points[2].Y);
            Assert.True(applied.HasInlineProperties);
            Assert.Equal("#112233", applied.FillColorValue.Hex);
            Assert.Equal(5, applied.LineColorValue.PaletteIndex);
        }

        [Fact]
        public void PlacePipeTooFewPointsFailsWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_pipe", "points", Points(10, 20))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void PlacePipeMissingPointsFails()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_pipe")));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Theory]
        [InlineData(32768, 0)]
        [InlineData(-32769, 0)]
        [InlineData(0, 40000)]
        public void PlacePipePointOutsideInt16Fails(int x, int y)
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_pipe", "points", Points(x, y, 10, 10))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void PlacePipeInlineXYIsRejected()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_pipe", "points", Points(0, 0, 10, 10),
                "properties", new Dictionary<string, object> { { "x", 5 } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        // ------------------------------------------------------------------
        // place_polygon
        // ------------------------------------------------------------------

        [Fact]
        public void PlacePolygonDefaultClosedRequiresThreePoints()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_polygon", "points", Points(0, 0, 10, 10))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void PlacePolygonOpenAllowsTwoPoints()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_polygon", "points", Points(0, 0, 10, 10), "closed", false)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("place_polygon", applied.Operation);
            Assert.False(applied.Closed);
            Assert.Equal(2, applied.Points.Count);
        }

        [Fact]
        public void PlacePolygonClosedThreePointsDefaultsClosed()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_polygon", "points", Points(0, 0, 100, 0, 50, 80))));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.Closed);
            Assert.Equal(3, applied.Points.Count);
        }

        // ------------------------------------------------------------------
        // place_trend / set_properties.trend
        // ------------------------------------------------------------------

        [Fact]
        public void PlaceTrendDefaultsWidthHeightSamplesAndPixels()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("place_trend", applied.Operation);
            Assert.Equal(300, applied.Width.Value);
            Assert.Equal(150, applied.Height.Value);
            Assert.NotNull(applied.Trend);
            Assert.Equal(300, applied.Trend.Samples.Value);
            Assert.Equal(1, applied.Trend.PixelsPerSample.Value);
            Assert.NotNull(applied.Trend.Pens);
            Assert.Empty(applied.Trend.Pens);
        }

        [Fact]
        public void PlaceTrendFullSpecAssignsDefaultVividPenColor()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20, "width", 200, "height", 100,
                "samples", 150, "pixels_per_sample", 2,
                "pens", new List<object> { Pen("Tank_Level", "#FF0000"), Pen("Pressure", null) })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal(150, applied.Trend.Samples.Value);
            Assert.Equal(2, applied.Trend.PixelsPerSample.Value);
            Assert.Equal(2, applied.Trend.Pens.Count);
            Assert.Equal("#FF0000", applied.Trend.Pens[0].Color.Hex);
            Assert.NotNull(applied.Trend.Pens[1].Color);
            Assert.False(applied.Trend.Pens[1].Color.IsPalette);
            Assert.NotEqual(0, applied.Trend.Pens[1].Color.OnRgb);
            Assert.Equal(applied.Trend.Pens[1].Color.OnRgb, applied.Trend.Pens[1].Color.OffRgb);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(32768)]
        public void PlaceTrendInvalidSamplesFailsWithZeroBuilderCalls(int samples)
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20, "samples", samples)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(33)]
        public void PlaceTrendInvalidPixelsPerSampleFailsWithZeroBuilderCalls(int px)
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20, "pixels_per_sample", px)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            if (px == 0)
            {
                Assert.Contains("0x800706BE", Flattened(ErrorDetails(result)));
            }
        }

        [Fact]
        public void PlaceTrendPixelsPerSample32IsAccepted()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20, "pixels_per_sample", 32)));

            Data(result);
            Assert.Equal(32, Assert.Single(_bridge.AppliedMutations).Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendTooManyPensFails()
        {
            var pens = new List<object>();
            for (int i = 0; i < 9; i++) pens.Add(Pen("Tag" + i, "#FF0000"));

            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20, "pens", pens)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void PlaceTrendEmptyPenExpressionFails()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20,
                "pens", new List<object> { Pen("   ", "#FF0000") })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void PlaceTrendPalettePenColorFailsRequiringTrueColor()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20,
                "pens", new List<object> { Pen("Tank_Level", 5) })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Contains("TrueColor", Flattened(ErrorDetails(result)));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void PlaceTrendPenExpressionRunsWiringWarningScan()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20,
                "pens", new List<object> { Pen("GhostTag", "#FF0000") })));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = DictRows(data["warnings"]);
            Assert.Contains(warnings, w =>
                Convert.ToString(w["reference"]) == "GhostTag"
                && Convert.ToString(w["field"]) == "trend.pens");
        }

        [Fact]
        public void PlaceTrendInlineTrendIsRejectedLikeSymbolSetPrecedent()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20,
                "properties", new Dictionary<string, object>
                {
                    {
                        "trend", new Dictionary<string, object>
                        {
                            { "pens", new List<object> { Pen("Tank_Level", "#FF0000") } }
                        }
                    }
                })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void SetPropertiesTrendParsesTypedBlock()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "set_properties", "an", 11,
                "properties", new Dictionary<string, object>
                {
                    {
                        "trend", new Dictionary<string, object>
                        {
                            { "samples", 111 },
                            { "pixels_per_sample", 2 },
                            { "pens", new List<object> { Pen("Tank_Level", "#00FF00") } }
                        }
                    }
                })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.Trend);
            Assert.Equal(111, applied.Trend.Samples.Value);
            Assert.Equal(2, applied.Trend.PixelsPerSample.Value);
            Assert.Single(applied.Trend.Pens);
            Assert.Equal("Tank_Level", applied.Trend.Pens[0].Expression);
            Assert.True(applied.Properties.ContainsKey("trend"));
        }

        [Fact]
        public void SetPropertiesTrendNullClears()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "set_properties", "an", 11,
                "properties", new Dictionary<string, object> { { "trend", null } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Null(applied.Trend);
            Assert.Contains(applied.ClearedProperties,
                key => string.Equals(key, "trend", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void SetPropertiesTrendPixelsPerSampleZeroFails()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "set_properties", "an", 11,
                "properties", new Dictionary<string, object>
                {
                    {
                        "trend", new Dictionary<string, object>
                        {
                            { "pixels_per_sample", 0 },
                            { "pens", new List<object> { Pen("Tank_Level", "#FF0000") } }
                        }
                    }
                })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        // ------------------------------------------------------------------
        // import_image
        // ------------------------------------------------------------------

        [Fact]
        public void ImportImageValidBmpWithRefAndInlineProperties()
        {
            string path = WriteImage("logo.bmp", 128);

            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", path, "x", 60, "y", 70, "ref", "logo",
                "properties", new Dictionary<string, object> { { "visibility", "Tank_Level > 0" } })));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["logo"]);

            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("import_image", applied.Operation);
            Assert.Equal(path, applied.FilePath);
            Assert.Equal(60, applied.X.Value);
            Assert.Equal(70, applied.Y.Value);
            Assert.True(applied.HasInlineProperties);
        }

        [Fact]
        public void ImportImageUppercaseJpegIsAccepted()
        {
            string path = WriteImage("PHOTO.JPEG", 64);

            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", path)));

            Data(result);
            Assert.Equal(path, Assert.Single(_bridge.AppliedMutations).FilePath);
        }

        [Fact]
        public void ImportImagePngIsRejectedCitingAdr0021ModalHazard()
        {
            string path = WriteImage("logo.png", 64);

            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", path)));

            Assert.Equal("validation_failed", ErrorCode(result));
            string flat = Flattened(ErrorDetails(result));
            Assert.Contains(".png", flat);
            Assert.Contains("ADR-0021", flat);
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void ImportImageUnsupportedExtensionIsRejected()
        {
            string path = WriteImage("anim.gif", 64);

            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", path)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ImportImageMissingFileIsRejected()
        {
            string path = Path.Combine(_imagesDirectory, "missing.bmp");

            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", path)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ImportImageRelativePathIsRejected()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", "logo.bmp")));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ImportImageDirectoryPathIsRejected()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", _imagesDirectory)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ImportImageOver16MbIsRejected()
        {
            string path = WriteImage("huge.jpg", PidGeometryAndTrendParser.MaxImportImageBytes + 1);

            ToolResult result = Call(MutateArgs(Op("kind", "import_image", "file_path", path)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Contains("16 MB", Flattened(ErrorDetails(result)));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        // ------------------------------------------------------------------
        // inspect mapping (Fake bridge PageObjects -> service wire)
        // ------------------------------------------------------------------

        [Fact]
        public void InspectMapsPointsClosedAndTrendGatedByClass()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    ProjectName = MainProject, PageName = "Home", AnimationNumber = 1, ObjectType = "Pipe",
                    Points = new List<PidPoint> { new PidPoint(10, 20), new PidPoint(110, 20) }
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject, PageName = "Home", AnimationNumber = 2, ObjectType = "PolyLineV2",
                    Points = new List<PidPoint> { new PidPoint(0, 0), new PidPoint(5, 5) },
                    Closed = false
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject, PageName = "Home", AnimationNumber = 3, ObjectType = "Trend",
                    Trend = new TrendProperties
                    {
                        Samples = 300,
                        PixelsPerSample = 2,
                        Pens = new List<TrendPen>
                        {
                            new TrendPen { Index = 0, Expression = "Tank_Level", Color = GraphicsColorValue.FromHex("#FF0000") },
                            new TrendPen { Index = 1, Expression = string.Empty, Color = GraphicsColorValue.FromHex("#00FF00") },
                            new TrendPen { Index = 2, Expression = "Pressure", Color = GraphicsColorValue.FromHex("#123456", "#ABCDEF") }
                        }
                    }
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject, PageName = "Home", AnimationNumber = 4, ObjectType = "SquareV3",
                    Points = new List<PidPoint> { new PidPoint(1, 1) },
                    Trend = new TrendProperties { Samples = 10, PixelsPerSample = 1, Pens = new List<TrendPen>() }
                }
            };

            ToolResult result = _registry.Dispatch("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            }, _context);

            var data = (Dictionary<string, object>)result.Data;
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            var objects = DictRows(data["objects"]);
            Dictionary<string, object> pipe = objects.Single(o => (int)o["an"] == 1);
            var pipePoints = DictRows(pipe["points"]);
            Assert.Equal(2, pipePoints.Count);
            Assert.Equal(110, pipePoints[1]["x"]);

            Dictionary<string, object> poly = objects.Single(o => (int)o["an"] == 2);
            Assert.Equal(2, DictRows(poly["points"]).Count);
            Assert.False((bool)poly["closed"]);

            Dictionary<string, object> trendObj = objects.Single(o => (int)o["an"] == 3);
            var trend = (Dictionary<string, object>)trendObj["trend"];
            Assert.Equal(300, trend["samples"]);
            Assert.Equal(2, trend["pixels_per_sample"]);
            var pens = DictRows(trend["pens"]);
            Assert.Equal(2, pens.Count);
            Assert.Equal(0, pens[0]["index"]);
            Assert.Equal("Tank_Level", pens[0]["expression"]);
            Assert.Equal("#FF0000", pens[0]["color"]);
            Assert.Equal(2, pens[1]["index"]);

            Dictionary<string, object> square = objects.Single(o => (int)o["an"] == 4);
            Assert.False(square.ContainsKey("points"));
            Assert.False(square.ContainsKey("trend"));
            Assert.False(square.ContainsKey("closed"));
        }

        [Fact]
        public void ToolCountStays55AndDescriptionsDocumentNewOps()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(57, registry.Definitions.Count);

            ToolDefinition mutate = null;
            ToolDefinition inspect = null;
            foreach (ToolDefinition definition in registry.Definitions)
            {
                if (definition.Name == "mutate_graphics_page") mutate = definition;
                if (definition.Name == "inspect_graphics_page") inspect = definition;
            }

            Assert.NotNull(mutate);
            Assert.Contains("place_pipe", mutate.Description);
            Assert.Contains("place_polygon", mutate.Description);
            Assert.Contains("place_trend", mutate.Description);
            Assert.Contains("import_image", mutate.Description);
            Assert.Contains("pixels_per_sample", mutate.Description);

            Assert.NotNull(inspect);
            Assert.Contains("points", inspect.Description);
            Assert.Contains("trend", inspect.Description);
        }
    }

    /// <summary>Bridge-seam tests (scripted COM invoker) for #53 execution.</summary>
    public sealed class PidGeometryAndTrendBridgeTests
    {
        private const int DispEException = unchecked((int)0x80020009);
        private const int RpcCallFailed = unchecked((int)0x800706BE);

        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment();
        private readonly FakeComInvoker _invoker = new FakeComInvoker();

        private GraphicsBuilderBridge CreateBridge()
        {
            return new GraphicsBuilderBridge(
                _host,
                null,
                _invoker,
                new StaComQueue(),
                null,
                delegate { return null; },
                null,
                null,
                null,
                null,
                null,
                null,
                TimeSpan.Zero);
        }

        private void ScriptBase(string objectClass)
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", (short)88);
            _invoker.OnReturns("AttributeClass", objectClass);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        private static List<PidPoint> Pts(params int[] xy)
        {
            var points = new List<PidPoint>();
            for (int i = 0; i + 1 < xy.Length; i += 2) points.Add(new PidPoint(xy[i], xy[i + 1]));
            return points;
        }

        [Fact]
        public void BridgePlacePipeDrawsStartSectionsEndInOrder()
        {
            ScriptBase("Pipe");
            var drawn = new List<string>();
            foreach (string member in new[] { "DrawPipeStart", "DrawPipeSection", "DrawPipeEnd" })
            {
                string captured = member;
                _invoker.On(captured, delegate(object[] args)
                {
                    drawn.Add(captured + "(" + string.Join(",", args.Select(a => Convert.ToString(a)).ToArray()) + ")");
                    return new ComInvocationResult(null, null);
                });
            }

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation { Operation = "place_pipe", Points = Pts(10, 20, 110, 20, 110, 120), Ref = "pipe1" }
                });

                Assert.True(result.Saved);
                Assert.Equal(88, result.ResolvedRefs["pipe1"]);
                Assert.Equal("Pipe", result.Results[0].ObjectType);
                Assert.Equal(new[]
                {
                    "DrawPipeStart(10,20)", "DrawPipeSection(110,20)", "DrawPipeSection(110,120)", "DrawPipeEnd()"
                }, drawn.ToArray());
            }
        }

        [Fact]
        public void BridgePlacePolygonOpenSetsAttributePolygonOpen1()
        {
            ScriptBase("PolyLineV2");
            var drawn = new List<string>();
            foreach (string member in new[] { "DrawPolygonStart", "DrawPolygonLine", "DrawPolygonEnd" })
            {
                string captured = member;
                _invoker.On(captured, delegate(object[] args)
                {
                    drawn.Add(captured);
                    return new ComInvocationResult(null, null);
                });
            }

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation { Operation = "place_polygon", Points = Pts(0, 0, 10, 10), Closed = false }
                });

                Assert.True(result.Saved);
                Assert.Equal(new[] { "DrawPolygonStart", "DrawPolygonLine", "DrawPolygonEnd" }, drawn.ToArray());
                Assert.Contains(_invoker.PropertyPuts,
                    p => (string)p[0] == "AttributePolygonOpen" && (short)p[1] == (short)1);
            }
        }

        [Fact]
        public void BridgePlacePolygonClosedSetsAttributePolygonOpen0()
        {
            ScriptBase("PolyLineV2");
            _invoker.OnReturns("DrawPolygonStart", null);
            _invoker.OnReturns("DrawPolygonLine", null);
            _invoker.OnReturns("DrawPolygonEnd", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation { Operation = "place_polygon", Points = Pts(0, 0, 100, 0, 50, 80) }
                });

                Assert.Contains(_invoker.PropertyPuts,
                    p => (string)p[0] == "AttributePolygonOpen" && (short)p[1] == (short)0);
            }
        }

        [Fact]
        public void BridgePlaceTrendDrawsAndPuts26ArgTrendExWithPadding()
        {
            ScriptBase("Trend");
            object[] drawArgs = null;
            object[] putArgs = null;
            _invoker.On("DrawTrend", delegate(object[] args) { drawArgs = args; return new ComInvocationResult(null, null); });
            _invoker.On("PropertiesTrendPutEx", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_trend",
                X = 100,
                Y = 120,
                Width = 300,
                Height = 150,
                Ref = "trend1",
                Trend = new TrendProperties
                {
                    Samples = 200,
                    PixelsPerSample = 2,
                    Pens = new List<TrendPen>
                    {
                        new TrendPen { Expression = "Tank_Level", Color = GraphicsColorValue.FromHex("#FF0000") },
                        new TrendPen { Expression = "Pressure" }
                    }
                }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                Assert.Equal(88, result.ResolvedRefs["trend1"]);
                Assert.NotNull(drawArgs);
                Assert.Equal(new object[] { (short)100, (short)120, (short)400, (short)270 }, drawArgs.ToArray());
                Assert.NotNull(putArgs);
                Assert.Equal(26, putArgs.Length);
                Assert.Equal((short)200, putArgs[0]);
                Assert.Equal((short)2, putArgs[1]);
                Assert.Equal("Tank_Level", putArgs[2]);
                Assert.Equal(0x00FF0000, putArgs[3]);
                Assert.Equal(0x00FF0000, putArgs[4]);
                Assert.Equal("Pressure", putArgs[5]);
                Assert.NotEqual(0, (int)putArgs[6]);
                Assert.Equal(string.Empty, putArgs[8]);
                Assert.Equal(0, putArgs[9]);
                Assert.Equal(0, putArgs[10]);
                Assert.Equal(string.Empty, putArgs[23]);
                Assert.Equal(0, putArgs[25]);
            }
        }

        [Fact]
        public void BridgePlaceTrendPixelsPerSampleZeroNeverReachesCom()
        {
            ScriptBase("Trend");
            _invoker.OnReturns("DrawTrend", null);
            _invoker.OnReturns("PropertiesTrendPutEx", null);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_trend",
                X = 10,
                Y = 20,
                Width = 300,
                Height = 150,
                Trend = new TrendProperties
                {
                    Samples = 100,
                    PixelsPerSample = 0,
                    Pens = new List<TrendPen> { new TrendPen { Expression = "Tank_Level" } }
                }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate { bridge.ApplyMutationBatch("qq", "Home", new[] { mutation }); });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PropertiesTrendPutEx"));
                Assert.Equal(0, _invoker.CallCount("DrawTrend"));
            }
        }

        [Fact]
        public void BridgeSetPropertiesTrendOnTrendPutsEx()
        {
            ScriptBase("Trend");
            _invoker.OnReturns("AttributeAN", (short)77);
            object[] putArgs = null;
            _invoker.On("PropertiesTrendPutEx", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });

            var mutation = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = 77,
                Trend = new TrendProperties
                {
                    Samples = 123,
                    PixelsPerSample = 3,
                    Pens = new List<TrendPen>
                    {
                        new TrendPen { Expression = "Tank_Level", Color = GraphicsColorValue.FromHex("#00FF00", "#003300") }
                    }
                },
                Properties = new Dictionary<string, object>()
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                Assert.NotNull(putArgs);
                Assert.Equal((short)123, putArgs[0]);
                Assert.Equal((short)3, putArgs[1]);
                Assert.Equal("Tank_Level", putArgs[2]);
                Assert.Equal(0x0000FF00, putArgs[3]);
                Assert.Equal(0x00003300, putArgs[4]);
            }
        }

        [Fact]
        public void BridgeSetPropertiesTrendOnSquareFailsWithoutPutEx()
        {
            ScriptBase("SquareV3");
            _invoker.OnReturns("PropertiesTrendPutEx", null);

            var mutation = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = 77,
                Trend = new TrendProperties
                {
                    Samples = 100,
                    PixelsPerSample = 1,
                    Pens = new List<TrendPen> { new TrendPen { Expression = "Tank_Level" } }
                },
                Properties = new Dictionary<string, object>()
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate { bridge.ApplyMutationBatch("qq", "Home", new[] { mutation }); });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PropertiesTrendPutEx"));
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeSetPropertiesTrendNullClearsPensPreservingSamples()
        {
            ScriptBase("Trend");
            _invoker.OnReturns("AttributeAN", (short)77);
            object[] putArgs = null;
            _invoker.On("PropertiesTrendPutEx", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });

            var outs = new List<object> { (short)250, (short)2, "OldTag", 0x00FF0000, 0x00FF0000 };
            for (int i = 0; i < 7; i++)
            {
                outs.Add(string.Empty);
                outs.Add(0);
                outs.Add(0);
            }

            _invoker.OnReturns("PropertiesTrendGetEx", null, outs.ToArray());

            var mutation = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = 77,
                Properties = new Dictionary<string, object>(),
                ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "trend" }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.NotNull(putArgs);
                Assert.Equal((short)250, putArgs[0]);
                Assert.Equal((short)2, putArgs[1]);
                for (int pen = 0; pen < 8; pen++)
                {
                    Assert.Equal(string.Empty, putArgs[2 + pen * 3]);
                    Assert.Equal(0, putArgs[3 + pen * 3]);
                    Assert.Equal(0, putArgs[4 + pen * 3]);
                }
            }
        }

        [Fact]
        public void BridgeImportImageSuccessSnapshotsVerifiesBitmapAndPositions()
        {
            ScriptBase("Bitmap");
            _invoker.OnSequence("AttributeAN",
                FakeComInvoker.Returns((short)11),
                FakeComInvoker.Returns((short)88));

            object[] importArgs = null;
            object[] positionArgs = null;
            _invoker.On("PageImport", delegate(object[] args) { importArgs = args; return new ComInvocationResult(null, null); });
            _invoker.On("PositionAt", delegate(object[] args) { positionArgs = args; return new ComInvocationResult(null, null); });

            var mutation = new GraphicsPageMutation
            {
                Operation = "import_image",
                FilePath = @"C:\images\logo.bmp",
                X = 60,
                Y = 70,
                Ref = "logo"
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                Assert.Equal(88, result.ResolvedRefs["logo"]);
                Assert.Equal(@"C:\images\logo.bmp", importArgs[0]);
                Assert.Equal(new object[] { (short)60, (short)70 }, positionArgs.ToArray());
            }
        }

        [Fact]
        public void BridgeImportImageStaleAnFailsValidationWithoutPositioning()
        {
            ScriptBase("Bitmap");
            _invoker.OnSequence("AttributeAN",
                FakeComInvoker.Returns((short)88),
                FakeComInvoker.Returns((short)88));
            _invoker.OnReturns("PageImport", null);
            _invoker.OnReturns("PositionAt", null);

            var mutation = new GraphicsPageMutation
            {
                Operation = "import_image",
                FilePath = @"C:\images\logo.bmp",
                X = 60,
                Y = 70
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate { bridge.ApplyMutationBatch("qq", "Home", new[] { mutation }); });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(1, _invoker.CallCount("PageImport"));
                Assert.Equal(0, _invoker.CallCount("PositionAt"));
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeImportImageNonBitmapClassFailsValidation()
        {
            ScriptBase("SquareV3");
            _invoker.OnSequence("AttributeAN",
                FakeComInvoker.Returns((short)11),
                FakeComInvoker.Returns((short)88));
            _invoker.OnReturns("PageImport", null);

            var mutation = new GraphicsPageMutation
            {
                Operation = "import_image",
                FilePath = @"C:\images\logo.bmp"
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate { bridge.ApplyMutationBatch("qq", "Home", new[] { mutation }); });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeInspectPipeReadsNodeCoordinatesInOrder()
        {
            ScriptBase("Pipe");
            _invoker.OnReturns("AttributeNodeCoordinatesFirst", null, (short)10, (short)20);
            _invoker.OnSequence("AttributeNodeCoordinatesNext",
                FakeComInvoker.Returns(null, (short)110, (short)20),
                FakeComInvoker.Returns(null, (short)110, (short)120),
                FakeComInvoker.Throws(DispEException));

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                IReadOnlyList<GraphicsPageObject> objects = bridge.EnumeratePageObjects("qq", "Home");
                GraphicsPageObject obj = Assert.Single(objects);
                Assert.NotNull(obj.Points);
                Assert.Equal(3, obj.Points.Count);
                Assert.Equal(10, obj.Points[0].X);
                Assert.Equal(110, obj.Points[1].X);
                Assert.Equal(120, obj.Points[2].Y);
                Assert.Equal(1, _invoker.CallCount("AttributeNodeCoordinatesFirst"));
            }
        }

        [Fact]
        public void BridgeInspectPolyLineV2ReadsPointsAndClosedFlag()
        {
            ScriptBase("PolyLineV2");
            _invoker.OnReturns("AttributeNodeCoordinatesFirst", null, (short)0, (short)0);
            _invoker.OnSequence("AttributeNodeCoordinatesNext",
                FakeComInvoker.Returns(null, (short)5, (short)5),
                FakeComInvoker.Throws(DispEException));
            _invoker.OnReturns("AttributePolygonOpen", (short)1);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));
                Assert.NotNull(obj.Points);
                Assert.Equal(2, obj.Points.Count);
                Assert.False(obj.Closed.Value);
            }
        }

        [Fact]
        public void BridgeInspectTrendDecodesPensAndFlashingColors()
        {
            ScriptBase("Trend");
            var outs = new List<object> { (short)300, (short)2 };
            outs.Add("Tank_Level"); outs.Add(0x00FF0000); outs.Add(0x00FF0000);
            outs.Add(string.Empty); outs.Add(0); outs.Add(0);
            outs.Add("Pressure"); outs.Add(0x00123456); outs.Add(0x00ABCDEF);
            for (int i = 0; i < 5; i++)
            {
                outs.Add(string.Empty);
                outs.Add(0);
                outs.Add(0);
            }

            _invoker.OnReturns("PropertiesTrendGetEx", null, outs.ToArray());

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));
                Assert.NotNull(obj.Trend);
                Assert.Equal(300, obj.Trend.Samples.Value);
                Assert.Equal(2, obj.Trend.PixelsPerSample.Value);
                Assert.Equal(2, obj.Trend.Pens.Count);
                Assert.Equal(0, obj.Trend.Pens[0].Index);
                Assert.Equal("Tank_Level", obj.Trend.Pens[0].Expression);
                Assert.Equal(0x00FF0000, obj.Trend.Pens[0].Color.OnRgb);
                Assert.Equal(2, obj.Trend.Pens[1].Index);
                Assert.True(obj.Trend.Pens[1].Color.IsFlashing);
                Assert.Equal("#ABCDEF", obj.Trend.Pens[1].Color.FlashHex);
                Assert.Equal(0, _invoker.CallCount("AttributeNodeCoordinatesFirst"));
            }
        }

        [Fact]
        public void BridgeInspectNodeReadRpcLossAbortsInspection()
        {
            ScriptBase("Pipe");
            _invoker.OnReturns("AttributeNodeCoordinatesFirst", null, (short)10, (short)20);
            _invoker.OnThrows("AttributeNodeCoordinatesNext", RpcCallFailed);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { bridge.EnumeratePageObjects("qq", "Home"); });
                Assert.Equal(ToolErrorCode.InternalError, ex.Code);
            }
        }
    }

    /// <summary>Offline parser + compatibility unit tests (#53).</summary>
    public sealed class PidGeometryAndTrendParserTests
    {
        [Fact]
        public void CompatibilityConstantsNormalizeAndTrendGate()
        {
            Assert.Equal("PolyLineV2", GraphicsAnimationCompatibility.ClassPolyLineV2);
            Assert.Equal("Trend", GraphicsAnimationCompatibility.ClassTrend);
            Assert.Equal("Bitmap", GraphicsAnimationCompatibility.ClassBitmap);
            Assert.Equal("Group", GraphicsAnimationCompatibility.ClassGroup);

            Assert.Equal("PolyLineV2", GraphicsAnimationCompatibility.NormalizeClass("PolyLineV2"));
            Assert.Equal("Trend", GraphicsAnimationCompatibility.NormalizeClass("trend"));
            Assert.Equal("Bitmap", GraphicsAnimationCompatibility.NormalizeClass("bitmap"));
            Assert.Equal("Group", GraphicsAnimationCompatibility.NormalizeClass("group"));

            Assert.True(GraphicsAnimationCompatibility.IsCompatible(
                "PolyLineV2", GraphicsAnimationCompatibility.CategoryFillLevel));
            Assert.True(GraphicsAnimationCompatibility.IsCompatible("Trend", "trend"));
            Assert.False(GraphicsAnimationCompatibility.IsCompatible("SquareV3", "trend"));

            ToolException ex = Assert.Throws<ToolException>(
                delegate { GraphicsAnimationCompatibility.ThrowIfIncompatible(9, "SquareV3", "trend"); });
            Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
        }

        [Fact]
        public void ParserPointsRejectsUnknownPointKeysAndOutOfRange()
        {
            List<PidPoint> points;
            string error;
            var badKey = new List<object>
            {
                new Dictionary<string, object> { { "x", 1 }, { "y", 2 }, { "z", 3 } },
                new Dictionary<string, object> { { "x", 3 }, { "y", 4 } }
            };
            Assert.False(PidGeometryAndTrendParser.TryParsePoints(badKey, "points", 2, out points, out error));
            Assert.Contains("unknown", error.ToLowerInvariant());

            var outOfRange = new List<object>
            {
                new Dictionary<string, object> { { "x", 40000 }, { "y", 2 } },
                new Dictionary<string, object> { { "x", 3 }, { "y", 4 } }
            };
            Assert.False(PidGeometryAndTrendParser.TryParsePoints(outOfRange, "points", 2, out points, out error));
        }

        [Fact]
        public void ParserTrendBlockGuardsSamplesAndPixels()
        {
            TrendProperties trend;
            string error;

            var zeroPixels = new Dictionary<string, object>
            {
                { "pixels_per_sample", 0 },
                { "pens", new List<object> { new Dictionary<string, object> { { "expression", "Tag1" } } } }
            };
            Assert.False(PidGeometryAndTrendParser.TryParseTrendBlock(zeroPixels, out trend, out error));
            Assert.Contains("0x800706BE", error);

            var zeroSamples = new Dictionary<string, object> { { "samples", 0 } };
            Assert.False(PidGeometryAndTrendParser.TryParseTrendBlock(zeroSamples, out trend, out error));
            Assert.Contains("1..32767", error);
        }

        [Fact]
        public void ParserImportImagePathGuards()
        {
            string root = Path.Combine(Path.GetTempPath(), "CitechMcpPidParserTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string bmp = Path.Combine(root, "ok.bmp");
                File.WriteAllBytes(bmp, new byte[] { 1, 2, 3 });
                string error;
                Assert.True(PidGeometryAndTrendParser.ValidateImportImagePath(bmp, out error));

                string png = Path.Combine(root, "bad.png");
                File.WriteAllBytes(png, new byte[] { 1 });
                Assert.False(PidGeometryAndTrendParser.ValidateImportImagePath(png, out error));
                Assert.Contains("ADR-0021", error);

                Assert.False(PidGeometryAndTrendParser.ValidateImportImagePath("relative.bmp", out error));
                Assert.False(PidGeometryAndTrendParser.ValidateImportImagePath(
                    Path.Combine(root, "missing.jpg"), out error));
                Assert.False(PidGeometryAndTrendParser.ValidateImportImagePath(root, out error));
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        [Fact]
        public void DefaultPenColorsAreDistinctVividTrueColors()
        {
            var seen = new HashSet<int>();
            for (int i = 0; i < 8; i++)
            {
                GraphicsColorValue color = PidGeometryAndTrendParser.DefaultPenColor(i);
                Assert.False(color.IsPalette);
                Assert.NotEqual(0, color.OnRgb);
                Assert.True(seen.Add(color.OnRgb));
            }
        }
    }
}
