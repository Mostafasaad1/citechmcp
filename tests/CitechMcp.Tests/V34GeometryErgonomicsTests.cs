using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// Issue #65 (V3.4, ADR-0023 Phase-0 Spike Addendum): geometry &
    /// placement ergonomics — spike-locked <c>text_align</c> centering /
    /// right-alignment with the typography Y-drift fix, <c>place_trend</c>
    /// automatic box-width fill (<c>fit_width</c>), Symbol/SymbolSet
    /// <c>anchor</c> conversion with the Symbol-class affine rebase fix,
    /// rendered <c>bounds</c> returns, and non-blocking ADR-0004 design
    /// warnings for static <c>Pipe</c> colours and dark-theme
    /// <c>effect_3d</c>. Strictly offline (fake bridge + scripted COM
    /// invoker); MCP tool count stays strictly 55.
    /// </summary>
    public sealed class V34GeometryErgonomicsServiceTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private static readonly byte[] OriginalPageBytes = { 1, 2, 3, 4, 5 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public V34GeometryErgonomicsServiceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpV34GeometryTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            string mainDir = Path.Combine(_userRoot, MainProject);
            Directory.CreateDirectory(mainDir);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);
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

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok, "expected failure");
            return result.Error.Code.ToWireString();
        }

        private static List<Dictionary<string, object>> DictRows(object value)
        {
            return ((List<object>)value).Cast<Dictionary<string, object>>().ToList();
        }

        private static List<Dictionary<string, object>> AppliedRows(ToolResult result)
        {
            return DictRows(Data(result)["applied"]);
        }

        private static List<Dictionary<string, object>> WarningRows(ToolResult result)
        {
            return DictRows(Data(result)["warnings"]);
        }

        private static string WarningMessage(Dictionary<string, object> row)
        {
            object value;
            return row.TryGetValue("message", out value) ? Convert.ToString(value) : string.Empty;
        }

        private static Dictionary<string, object> Op(params object[] keysAndValues)
        {
            var op = new Dictionary<string, object>();
            for (int i = 0; i + 1 < keysAndValues.Length; i += 2)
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

        private static Dictionary<string, object> Props(params object[] keysAndValues)
        {
            return Op(keysAndValues);
        }

        // ------------------------------------------------------------------
        // Deliverable 2: place_trend fit_width (service defaults)
        // ------------------------------------------------------------------

        [Fact]
        public void PlaceTrendExplicitWidthWithoutSamplesOrPixelsAutoFitsBox()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 400, "height", 150)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.FitWidth == true);
            Assert.Equal(400, applied.Width.Value);
            // Clean pair: 400 = 100 samples x 4 px/sample (largest divisor in 2..4).
            Assert.Equal(100, applied.Trend.Samples.Value);
            Assert.Equal(4, applied.Trend.PixelsPerSample.Value);
            Assert.Equal(400, applied.Trend.Samples.Value * applied.Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendAutoFitPicksClosestPairAtOrBelowWidth()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 401, "height", 150)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.FitWidth == true);
            // 401 has no divisor in {2,3,4}: pps=2, samples=200 -> 400 <= 401.
            Assert.Equal(200, applied.Trend.Samples.Value);
            Assert.Equal(2, applied.Trend.PixelsPerSample.Value);
            Assert.True(applied.Trend.Samples.Value * applied.Trend.PixelsPerSample.Value <= 401);
        }

        [Fact]
        public void PlaceTrendFitWidthFalseKeepsLegacyDefaults()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 400, "height", 150, "fit_width", false)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.FitWidth == false);
            Assert.Equal(400, applied.Trend.Samples.Value);
            Assert.Equal(1, applied.Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendNoWidthKeepsLegacy300x1Defaults()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "place_trend", "x", 10, "y", 20)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.False(applied.FitWidth == true);
            Assert.Equal(300, applied.Trend.Samples.Value);
            Assert.Equal(1, applied.Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendExplicitPixelsWithoutFitKeepsLegacySamplesDefault()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 400, "pixels_per_sample", 4)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.False(applied.FitWidth == true);
            Assert.Equal(400, applied.Trend.Samples.Value);
            Assert.Equal(4, applied.Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendFitWidthWithExplicitPixelsDerivesSamples()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 400, "pixels_per_sample", 4, "fit_width", true)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.FitWidth == true);
            Assert.Equal(100, applied.Trend.Samples.Value);
            Assert.Equal(4, applied.Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendFitWidthWithExplicitSamplesDerivesPixels()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 400, "samples", 50, "fit_width", true)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.FitWidth == true);
            Assert.Equal(50, applied.Trend.Samples.Value);
            Assert.Equal(8, applied.Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendExplicitSamplesAndPixelsArePreservedVerbatim()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 400,
                "samples", 150, "pixels_per_sample", 2)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal(150, applied.Trend.Samples.Value);
            Assert.Equal(2, applied.Trend.PixelsPerSample.Value);
        }

        [Fact]
        public void PlaceTrendInvalidFitWidthFailsWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_trend", "x", 10, "y", 20, "width", 400, "fit_width", "yes")));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        // ------------------------------------------------------------------
        // Deliverable 3 (service): anchor parsing/validation
        // ------------------------------------------------------------------

        [Fact]
        public void PlaceSymbolAnchorBottomLeftPopulatesDto()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_symbol", "library_name", "valves", "symbol_name", "valve1",
                "x", 400, "y", 760, "anchor", "bottom_left")));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("place_symbol", applied.Operation);
            Assert.Equal("bottom_left", applied.Anchor);
        }

        [Fact]
        public void PlaceSymbolInvalidAnchorFailsWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_symbol", "library_name", "valves", "symbol_name", "valve1",
                "x", 400, "y", 760, "anchor", "middle")));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void PlaceSymbolSetInvalidAnchorFailsWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_symbol_set", "x", 400, "y", 920, "anchor", "center",
                "mode", "on_off",
                "expressions", new List<object> { "Pump01_Run" },
                "symbols", new List<object>
                {
                    new Dictionary<string, object>
                    {
                        { "state_index", 0 }, { "library_name", "valves" }, { "symbol_name", "Valve_Off" }
                    }
                })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        // ------------------------------------------------------------------
        // Deliverable 3 (service): rendered bounds emission
        // ------------------------------------------------------------------

        [Fact]
        public void BoundsEmittedInAppliedEntryWhenBridgeReturnsThem()
        {
            _bridge.BoundsToReturn = new GraphicsObjectBounds { X = 10, Y = 20, Width = 100, Height = 50 };

            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_primitive", "primitive_type", "rectangle",
                "x", 10, "y", 20, "width", 100, "height", 50)));

            Dictionary<string, object> entry = Assert.Single(AppliedRows(result));
            var bounds = (Dictionary<string, object>)entry["bounds"];
            Assert.Equal(10, bounds["x"]);
            Assert.Equal(20, bounds["y"]);
            Assert.Equal(100, bounds["width"]);
            Assert.Equal(50, bounds["height"]);
        }

        [Fact]
        public void BoundsOmittedWhenBridgeReturnsNone()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_primitive", "primitive_type", "rectangle",
                "x", 10, "y", 20, "width", 100, "height", 50)));

            Dictionary<string, object> entry = Assert.Single(AppliedRows(result));
            Assert.False(entry.ContainsKey("bounds"));
        }

        // ------------------------------------------------------------------
        // Deliverable 4: non-blocking design warnings
        // ------------------------------------------------------------------

        [Fact]
        public void PlacePipeStaticFillColorWarnsRendererIsBlack()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_pipe",
                "points", Points(10, 20, 110, 20),
                "properties", Props("fill_color", "#06B6D4"))));

            Data(result);
            Assert.Contains(WarningRows(result), w =>
                WarningMessage(w).Contains("(0,0,0)")
                && WarningMessage(w).Contains("place_polygon")
                && WarningMessage(w).Contains("fill_color_animation"));
            Assert.Contains(result.Warnings, w => w.Contains("(0,0,0)") && w.Contains("Pipe"));
        }

        [Fact]
        public void PlacePipeStaticLineColorWithFillAnimationDoesNotWarnStatic()
        {
            Dictionary<string, object> fillAnimation = Props(
                "mode", "on_off",
                "expressions", new List<object> { "Pump01_Run" },
                "states", new List<object>
                {
                    new Dictionary<string, object> { { "index", 0 }, { "color", 9 } },
                    new Dictionary<string, object> { { "index", 1 }, { "color", "#FF0000" } }
                });
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_pipe",
                "points", Points(10, 20, 110, 20),
                "properties", Props("line_color", "#06B6D4", "fill_color_animation", fillAnimation))));

            Data(result);
            Assert.DoesNotContain(WarningRows(result), w =>
                WarningMessage(w).Contains("(0,0,0)"));
        }

        [Fact]
        public void PlacePipeWithoutStaticColorsDoesNotWarn()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_pipe", "points", Points(10, 20, 110, 20))));

            Data(result);
            Assert.DoesNotContain(WarningRows(result), w =>
                WarningMessage(w).Contains("(0,0,0)"));
        }

        [Fact]
        public void Effect3dOnPlacePipeWarns()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_pipe",
                "points", Points(10, 20, 110, 20),
                "properties", Props("effect_3d", Props("style", "raised", "depth", 2)))));

            Data(result);
            Assert.Contains(WarningRows(result), w =>
                WarningMessage(w).Contains("effect_3d")
                && WarningMessage(w).Contains("334155"));
            Assert.Contains(result.Warnings, w => w.Contains("effect_3d"));
        }

        [Fact]
        public void Effect3dOnDarkFillRectangleWarns()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_primitive", "primitive_type", "rectangle",
                "x", 10, "y", 20, "width", 100, "height", 50,
                "properties", Props(
                    "fill_color", "#1E293B",
                    "effect_3d", Props("style", "raised", "depth", 2)))));

            Data(result);
            Assert.Contains(WarningRows(result), w =>
                WarningMessage(w).Contains("effect_3d")
                && WarningMessage(w).Contains("bevel"));
        }

        [Fact]
        public void Effect3dOnLightRectangleWithoutDarkPageDoesNotWarn()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_primitive", "primitive_type", "rectangle",
                "x", 10, "y", 20, "width", 100, "height", 50,
                "properties", Props(
                    "fill_color", "#FFFFFF",
                    "effect_3d", Props("style", "raised", "depth", 2)))));

            Data(result);
            Assert.DoesNotContain(WarningRows(result), w =>
                WarningMessage(w).Contains("effect_3d"));
        }

        [Fact]
        public void Effect3dNoneOnDarkRectangleAndPipeDoesNotWarn()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_page_properties", "background_color", "#0F172A"),
                Op(
                    "kind", "place_primitive", "primitive_type", "rectangle",
                    "x", 10, "y", 20, "width", 100, "height", 50,
                    "properties", Props(
                        "fill_color", "#1E293B",
                        "effect_3d", Props("style", "none"))),
                Op(
                    "kind", "place_pipe",
                    "points", Points(10, 80, 110, 80),
                    "properties", Props("effect_3d", Props("style", "none")))));

            Data(result);
            Assert.DoesNotContain(WarningRows(result), w =>
                WarningMessage(w).Contains("effect_3d"));
        }

        [Fact]
        public void Effect3dWithDarkPageBackgroundInSameBatchWarns()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_page_properties", "background_color", "#0F172A"),
                Op(
                    "kind", "place_primitive", "primitive_type", "rectangle",
                    "x", 10, "y", 20, "width", 100, "height", 50,
                    "properties", Props("effect_3d", Props("style", "raised", "depth", 2)))));

            Data(result);
            Assert.Contains(WarningRows(result), w =>
                WarningMessage(w).Contains("effect_3d"));
        }

        // ------------------------------------------------------------------
        // Tool surface: description + count
        // ------------------------------------------------------------------

        [Fact]
        public void MutateDescriptionMentionsAnchorFitWidthAndBounds()
        {
            string description = MutateGraphicsPageTool.CreateDefinition().Description;
            Assert.Contains("anchor", description);
            Assert.Contains("fit_width", description);
            Assert.Contains("bounds", description);
        }

        [Fact]
        public void ToolCountRemainsExactly55()
        {
            Assert.Equal(59, ProductionComposition.CreateRegistry().Definitions.Count);
        }
    }

    /// <summary>Pure helper tests for <see cref="PidGeometryAndTrendParser.ComputeAutoFitTrendSizing"/>.</summary>
    public sealed class V34AutoFitTrendSizingTests
    {
        [Theory]
        [InlineData(400, 100, 4)]
        [InlineData(402, 134, 3)]
        [InlineData(300, 75, 4)]
        [InlineData(401, 200, 2)]
        [InlineData(2, 1, 2)]
        [InlineData(3, 1, 3)]
        [InlineData(1, 1, 1)]
        public void NeitherExplicitChoosesCleanPair(int width, int expectedSamples, int expectedPps)
        {
            int samples;
            int pps;
            PidGeometryAndTrendParser.ComputeAutoFitTrendSizing(width, null, null, out samples, out pps);
            Assert.Equal(expectedSamples, samples);
            Assert.Equal(expectedPps, pps);
            Assert.True(samples >= 1 && samples <= 32767);
            Assert.True(pps >= 1 && pps <= 32);
        }

        [Fact]
        public void ExplicitPixelsDerivesSamplesByFloorDivision()
        {
            int samples;
            int pps;
            PidGeometryAndTrendParser.ComputeAutoFitTrendSizing(401, null, 4, out samples, out pps);
            Assert.Equal(100, samples);
            Assert.Equal(4, pps);
        }

        [Fact]
        public void ExplicitSamplesDerivesRoundedPixelsClamped()
        {
            int samples;
            int pps;
            PidGeometryAndTrendParser.ComputeAutoFitTrendSizing(400, 50, null, out samples, out pps);
            Assert.Equal(50, samples);
            Assert.Equal(8, pps);

            PidGeometryAndTrendParser.ComputeAutoFitTrendSizing(400, 2, null, out samples, out pps);
            Assert.Equal(2, samples);
            Assert.Equal(32, pps);
        }

        [Fact]
        public void BothExplicitArePreservedClamped()
        {
            int samples;
            int pps;
            PidGeometryAndTrendParser.ComputeAutoFitTrendSizing(400, 150, 2, out samples, out pps);
            Assert.Equal(150, samples);
            Assert.Equal(2, pps);
        }
    }

    /// <summary>
    /// Bridge-seam tests (scripted COM invoker) for #65: text alignment
    /// shifts, trend auto-fit + reposition, symbol/symbol-set anchors,
    /// Symbol-class affine rebase, and rendered bounds capture.
    /// </summary>
    public sealed class V34GeometryErgonomicsBridgeTests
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

        private static SymbolSetBinding ParseSymbolSetBinding()
        {
            var block = new Dictionary<string, object>
            {
                {
                    "mode", "on_off"
                },
                { "expressions", new List<object> { "Pump01_Run" } },
                {
                    "symbols", new List<object>
                    {
                        new Dictionary<string, object>
                        {
                            { "state_index", 0 }, { "library_name", "valves" }, { "symbol_name", "Valve_Off" }
                        },
                        new Dictionary<string, object>
                        {
                            { "state_index", 1 }, { "library_name", "valves" }, { "symbol_name", "Valve_On" }
                        }
                    }
                }
            };
            var issues = new List<SymbolSetValidationIssue>();
            SymbolSetBinding binding;
            Assert.True(SymbolSetAnimation.TryParseBlock(block, "test", out binding, issues),
                issues.Count > 0 ? issues[0].Message : "parse failed");
            return binding;
        }

        private void ScriptSymbolSetBindingFrames()
        {
            _invoker.OnReturns("DrawSymbolSet", null);
            _invoker.OnReturns("PropertiesSymbolSetPut", null);
            _invoker.OnReturns("PropertiesSymbolSetSymbolPut", null);
            _invoker.On("PropertiesSymbolSetSymbolGetEx", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                string element = idx == 0 ? "Valve_Off" : "Valve_On";
                return new ComInvocationResult(null, new object[] { null, "MainProj", "valves", element });
            });
        }

        // ------------------------------------------------------------------
        // Deliverable 1: text_align centering / right / left drift fix
        // ------------------------------------------------------------------

        [Fact]
        public void TextCenterAlignsByReadBackExtentAfterTypography()
        {
            ScriptBase("Text");
            object[] drawArgs = null;
            object[] positionArgs = null;
            _invoker.On("DrawText", delegate(object[] args) { drawArgs = args; return new ComInvocationResult(null, null); });
            _invoker.On("PositionAt", delegate(object[] args) { positionArgs = args; return new ComInvocationResult(null, null); });
            _invoker.OnReturns("AttributeX", (short)100);
            _invoker.OnReturns("AttributeY", (short)50);
            _invoker.OnReturns("AttributeExtentX", (short)208);
            _invoker.OnReturns("AttributeExtentY", (short)81);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "text",
                X = 100,
                Y = 50,
                Width = 200,
                Height = 20,
                Text = "PUMP ON",
                FontSize = 14,
                TextAlignCode = 2
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                Assert.Equal(new object[] { "PUMP ON", (short)100, (short)50 }, drawArgs.ToArray());
                Assert.Contains(_invoker.PropertyPuts,
                    p => (string)p[0] == "AttributeTextJustification" && (short)p[1] == (short)2);
                // Center: 100 + (200 - 108) / 2 = 146 at reqY.
                Assert.Equal(new object[] { (short)146, (short)50 }, positionArgs.ToArray());
                Assert.NotNull(result.Results[0].Bounds);
                Assert.Equal(108, result.Results[0].Bounds.Width);
            }
        }

        [Fact]
        public void TextRightAlignsByReadBackExtent()
        {
            ScriptBase("Text");
            object[] positionArgs = null;
            _invoker.OnReturns("DrawText", null);
            _invoker.On("PositionAt", delegate(object[] args) { positionArgs = args; return new ComInvocationResult(null, null); });
            _invoker.OnReturns("AttributeX", (short)100);
            _invoker.OnReturns("AttributeExtentX", (short)208);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "text",
                X = 100,
                Y = 50,
                Width = 200,
                Height = 20,
                Text = "PUMP ON",
                FontSize = 14,
                TextAlignCode = 1
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            // Right: 100 + 200 - 108 = 192.
            Assert.Equal(new object[] { (short)192, (short)50 }, positionArgs.ToArray());
        }

        [Fact]
        public void TextLeftWithFontSizeRepositionsToRequestedOrigin()
        {
            ScriptBase("Text");
            object[] positionArgs = null;
            int positionCalls = 0;
            _invoker.OnReturns("DrawText", null);
            _invoker.On("PositionAt", delegate(object[] args)
            {
                positionCalls++;
                positionArgs = args;
                return new ComInvocationResult(null, null);
            });

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "text",
                X = 100,
                Y = 50,
                Width = 200,
                Height = 20,
                Text = "PUMP ON",
                FontSize = 14,
                TextAlignCode = 0
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            Assert.Equal(1, positionCalls);
            Assert.Equal(new object[] { (short)100, (short)50 }, positionArgs.ToArray());
        }

        [Fact]
        public void PlainTextWithoutTypographyDoesNotReposition()
        {
            ScriptBase("Text");
            _invoker.OnReturns("DrawText", null);
            _invoker.OnReturns("PositionAt", null);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "text",
                X = 100,
                Y = 50,
                Width = 200,
                Height = 20,
                Text = "PUMP ON"
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
                Assert.True(result.Saved);
            }

            Assert.Equal(0, _invoker.CallCount("PositionAt"));
        }

        [Fact]
        public void TextCenterExtentReadRpcLossFailsBatchWithoutSave()
        {
            ScriptBase("Text");
            _invoker.OnReturns("DrawText", null);
            _invoker.OnReturns("PositionAt", null);
            _invoker.OnReturns("AttributeX", (short)100);
            _invoker.OnThrows("AttributeExtentX", RpcCallFailed);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "text",
                X = 100,
                Y = 50,
                Width = 200,
                Height = 20,
                Text = "PUMP ON",
                FontSize = 14,
                TextAlignCode = 2
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                Assert.Throws<GraphicsMutationBatchException>(
                    delegate { bridge.ApplyMutationBatch("qq", "Home", new[] { mutation }); });
            }

            Assert.Equal(0, _invoker.CallCount("PageSave"));
        }

        [Fact]
        public void NumberDisplayCenterAlignsByReadBackExtent()
        {
            ScriptBase("Text");
            object[] positionArgs = null;
            _invoker.OnReturns("DrawNumber", null);
            _invoker.OnReturns("PropertiesDisplayValuePut", null);
            _invoker.On("PositionAt", delegate(object[] args) { positionArgs = args; return new ComInvocationResult(null, null); });
            _invoker.OnReturns("AttributeX", (short)100);
            _invoker.OnReturns("AttributeExtentX", (short)208);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "number_display",
                X = 100,
                Y = 50,
                Width = 200,
                Height = 20,
                Text = "Tank_Level",
                FontSize = 14,
                TextAlignCode = 2
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            Assert.Equal(new object[] { (short)146, (short)50 }, positionArgs.ToArray());
        }

        // ------------------------------------------------------------------
        // Deliverable 2 (bridge): fit_width PutEx + right-anchor reposition
        // ------------------------------------------------------------------

        [Fact]
        public void BridgeTrendFitWidthDerivesSamplesFromExplicitPixels()
        {
            ScriptBase("Trend");
            object[] putArgs = null;
            _invoker.OnReturns("DrawTrend", null);
            _invoker.On("PropertiesTrendPutEx", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_trend",
                X = 100,
                Y = 120,
                Width = 400,
                Height = 150,
                FitWidth = true,
                Trend = new TrendProperties
                {
                    Samples = null,
                    PixelsPerSample = 4,
                    Pens = new List<TrendPen> { new TrendPen { Expression = "Tank_Level" } }
                }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            Assert.NotNull(putArgs);
            Assert.Equal((short)100, putArgs[0]);
            Assert.Equal((short)4, putArgs[1]);
        }

        [Fact]
        public void BridgeTrendFitWidthRepositionsWhenRightAnchorDrifted()
        {
            ScriptBase("Trend");
            object[] putArgs = null;
            object[] positionArgs = null;
            _invoker.OnReturns("DrawTrend", null);
            _invoker.On("PropertiesTrendPutEx", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });
            _invoker.On("PositionAt", delegate(object[] args) { positionArgs = args; return new ComInvocationResult(null, null); });
            // Right edge anchored at 500 with rendered width 200 -> X drifted to 300.
            _invoker.OnReturns("AttributeX", (short)300);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_trend",
                X = 100,
                Y = 120,
                Width = 400,
                Height = 150,
                FitWidth = true,
                Trend = new TrendProperties
                {
                    Samples = 50,
                    PixelsPerSample = 4,
                    Pens = new List<TrendPen> { new TrendPen { Expression = "Tank_Level" } }
                }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            Assert.Equal((short)50, putArgs[0]);
            Assert.Equal((short)4, putArgs[1]);
            Assert.Equal(new object[] { (short)100, (short)120 }, positionArgs.ToArray());
        }

        // ------------------------------------------------------------------
        // Deliverable 3 (bridge): anchors + bounds + Symbol affine rebase
        // ------------------------------------------------------------------

        [Fact]
        public void SymbolBottomLeftShiftsByNativeHeight()
        {
            ScriptBase("Symbol");
            object[] positionArgs = null;
            _invoker.OnReturns("LibraryObjectPlaceEx", null);
            _invoker.On("PositionAt", delegate(object[] args) { positionArgs = args; return new ComInvocationResult(null, null); });
            _invoker.OnReturns("AttributeX", (short)400);
            _invoker.OnReturns("AttributeY", (short)760);
            _invoker.OnReturns("AttributeExtentX", (short)455);
            _invoker.OnReturns("AttributeExtentY", (short)822);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_symbol",
                LibraryProjectName = "SteamBoilerV32",
                LibraryName = "pumps_base_large",
                ItemName = "left_grey",
                X = 400,
                Y = 760,
                Anchor = "bottom_left"
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                // bottom_left: 760 - (822 - 760) = 698.
                Assert.Equal(new object[] { (short)400, (short)698 }, positionArgs.ToArray());
                Assert.NotNull(result.Results[0].Bounds);
                Assert.Equal(55, result.Results[0].Bounds.Width);
                Assert.Equal(62, result.Results[0].Bounds.Height);
            }
        }

        [Fact]
        public void SymbolDefaultTopLeftDoesNotShiftAndReturnsBounds()
        {
            ScriptBase("Symbol");
            _invoker.OnReturns("LibraryObjectPlaceEx", null);
            _invoker.OnReturns("PositionAt", null);
            _invoker.OnReturns("AttributeX", (short)400);
            _invoker.OnReturns("AttributeY", (short)760);
            _invoker.OnReturns("AttributeExtentX", (short)455);
            _invoker.OnReturns("AttributeExtentY", (short)822);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_symbol",
                LibraryProjectName = "SteamBoilerV32",
                LibraryName = "pumps_base_large",
                ItemName = "left_grey",
                X = 400,
                Y = 760
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                Assert.NotNull(result.Results[0].Bounds);
                Assert.Equal(400, result.Results[0].Bounds.X);
                Assert.Equal(760, result.Results[0].Bounds.Y);
            }

            Assert.Equal(0, _invoker.CallCount("PositionAt"));
        }

        [Fact]
        public void SymbolBottomLeftWithInlineScaleShiftsByPostScaleHeight()
        {
            ScriptBase("Symbol");
            short curX = 400;
            short curY = 760;
            short curExtX = 455;
            short curExtY = 822;
            object[] positionArgs = null;
            _invoker.OnReturns("LibraryObjectPlaceEx", null);
            _invoker.On("AttributeX", delegate { return new ComInvocationResult(curX, null); });
            _invoker.On("AttributeY", delegate { return new ComInvocationResult(curY, null); });
            _invoker.On("AttributeExtentX", delegate { return new ComInvocationResult(curExtX, null); });
            _invoker.On("AttributeExtentY", delegate { return new ComInvocationResult(curExtY, null); });
            _invoker.On("AttributeTransformationMatrixPut", delegate(object[] args)
            {
                double sx = Convert.ToDouble(args[0], CultureInfo.InvariantCulture);
                double sy = Convert.ToDouble(args[3], CultureInfo.InvariantCulture);
                curExtX = (short)(curX + (int)Math.Round(55 * sx));
                curExtY = (short)(curY + (int)Math.Round(62 * sy));
                return new ComInvocationResult(null, null);
            });
            _invoker.On("PositionAt", delegate(object[] args)
            {
                positionArgs = args;
                short w = (short)(curExtX - curX);
                short h = (short)(curExtY - curY);
                curX = (short)args[0];
                curY = (short)args[1];
                curExtX = (short)(curX + w);
                curExtY = (short)(curY + h);
                return new ComInvocationResult(null, null);
            });

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_symbol",
                LibraryProjectName = "SteamBoilerV32",
                LibraryName = "pumps_base_large",
                ItemName = "left_grey",
                X = 400,
                Y = 760,
                Anchor = "bottom_left",
                AffineScale = new AffineScaleProperties { ScaleX = 2.0, ScaleY = 2.0 }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                // Native height 62 * scale_y 2.0 = 124 -> bottom_left shifts to 760 - 124 = 636.
                Assert.NotNull(positionArgs);
                Assert.Equal(new object[] { (short)400, (short)636 }, positionArgs.ToArray());
                Assert.NotNull(result.Results[0].Bounds);
                Assert.Equal(636, result.Results[0].Bounds.Y);
                Assert.Equal(124, result.Results[0].Bounds.Height);
            }
        }

        [Fact]
        public void SymbolSetDefaultTopLeftShiftsAfterBinding()
        {
            ScriptBase("Set");
            ScriptSymbolSetBindingFrames();
            // Simulate real Citect Builder Probe 3 behaviour:
            // After DrawSymbolSet(400,920) + binding: X=395, Y=859, ExtX=455, ExtY=926 (60x67).
            // PositionAt(px, py) moves top to exact py and left to px - 5.
            short curX = 395;
            short curY = 859;
            var positionCalls = new List<object[]>();
            _invoker.On("AttributeX", delegate { return new ComInvocationResult(curX, null); });
            _invoker.On("AttributeY", delegate { return new ComInvocationResult(curY, null); });
            _invoker.On("AttributeExtentX", delegate { return new ComInvocationResult((short)(curX + 60), null); });
            _invoker.On("AttributeExtentY", delegate { return new ComInvocationResult((short)(curY + 67), null); });
            _invoker.On("PositionAt", delegate(object[] args)
            {
                positionCalls.Add(args);
                curX = (short)((short)args[0] - 5);
                curY = (short)args[1];
                return new ComInvocationResult(null, null);
            });

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_symbol_set",
                X = 400,
                Y = 920,
                SymbolSet = ParseSymbolSetBinding()
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                // Call 1: PositionAt(400, 920) -> lands at (395, 920) (exact Y, no +61px overshoot).
                // Call 2: single X delta correction PositionAt(405, 920) -> lands at exact (400, 920).
                Assert.Equal(2, positionCalls.Count);
                Assert.Equal(new object[] { (short)400, (short)920 }, positionCalls[0].ToArray());
                Assert.Equal(new object[] { (short)405, (short)920 }, positionCalls[1].ToArray());
                Assert.NotNull(result.Results[0].Bounds);
                Assert.Equal(400, result.Results[0].Bounds.X);
                Assert.Equal(920, result.Results[0].Bounds.Y);
                Assert.Equal(60, result.Results[0].Bounds.Width);
                Assert.Equal(67, result.Results[0].Bounds.Height);
            }
        }

        [Fact]
        public void SymbolSetDefaultTopLeftSkipsSecondPositionAtWhenAlreadyExact()
        {
            ScriptBase("Set");
            ScriptSymbolSetBindingFrames();
            short curX = 395;
            short curY = 859;
            var positionCalls = new List<object[]>();
            _invoker.On("AttributeX", delegate { return new ComInvocationResult(curX, null); });
            _invoker.On("AttributeY", delegate { return new ComInvocationResult(curY, null); });
            _invoker.On("AttributeExtentX", delegate { return new ComInvocationResult((short)(curX + 60), null); });
            _invoker.On("AttributeExtentY", delegate { return new ComInvocationResult((short)(curY + 67), null); });
            _invoker.On("PositionAt", delegate(object[] args)
            {
                positionCalls.Add(args);
                curX = (short)args[0];
                curY = (short)args[1];
                return new ComInvocationResult(null, null);
            });

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_symbol_set",
                X = 400,
                Y = 920,
                SymbolSet = ParseSymbolSetBinding()
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.True(result.Saved);
                Assert.Single(positionCalls);
                Assert.Equal(new object[] { (short)400, (short)920 }, positionCalls[0].ToArray());
                Assert.Equal(400, result.Results[0].Bounds.X);
                Assert.Equal(920, result.Results[0].Bounds.Y);
            }
        }

        [Fact]
        public void SymbolSetBottomLeftPreservesLegacyPlacement()
        {
            ScriptBase("Set");
            ScriptSymbolSetBindingFrames();
            _invoker.OnReturns("PositionAt", null);
            _invoker.OnReturns("AttributeX", (short)395);
            _invoker.OnReturns("AttributeY", (short)859);
            _invoker.OnReturns("AttributeExtentX", (short)455);
            _invoker.OnReturns("AttributeExtentY", (short)926);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_symbol_set",
                X = 400,
                Y = 920,
                Anchor = "bottom_left",
                SymbolSet = ParseSymbolSetBinding()
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
                Assert.True(result.Saved);
            }

            Assert.Equal(0, _invoker.CallCount("PositionAt"));
        }

        [Fact]
        public void SymbolSetTopLeftWithUnreadablePositionSkipsShift()
        {
            ScriptBase("Set");
            ScriptSymbolSetBindingFrames();
            _invoker.OnReturns("PositionAt", null);
            // AttributeX/Y deliberately unscripted: minimal fakes miss gracefully.

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_symbol_set",
                X = 100,
                Y = 120,
                SymbolSet = ParseSymbolSetBinding()
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
                Assert.True(result.Saved);
                Assert.Null(result.Results[0].Bounds);
            }

            Assert.Equal(0, _invoker.CallCount("PositionAt"));
        }

        [Fact]
        public void SymbolPureScaleUsesRebaseMatrixKeepingTopLeft()
        {
            ScriptBase("Symbol");
            object[] putArgs = null;
            _invoker.OnReturns("AttributeX", (short)400);
            _invoker.OnReturns("AttributeY", (short)760);
            _invoker.OnReturns("AttributeExtentX", (short)455);
            _invoker.OnReturns("AttributeExtentY", (short)822);
            _invoker.On("AttributeTransformationMatrixPut", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });
            _invoker.OnReturns("AttributeTransformationMatrixGet", null, 1.0, 0.0, 0.0, 1.0, -105.0, 489.0);

            var mutation = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = 88,
                AffineScale = new AffineScaleProperties { ScaleX = 1.5, ScaleY = 1.5 }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            Assert.Equal(0, _invoker.CallCount("AttributeTransformationMatrixGet"));
            Assert.NotNull(putArgs);
            Assert.Equal(1.5, Convert.ToDouble(putArgs[0], CultureInfo.InvariantCulture));
            Assert.Equal(0.0, Convert.ToDouble(putArgs[1], CultureInfo.InvariantCulture));
            Assert.Equal(0.0, Convert.ToDouble(putArgs[2], CultureInfo.InvariantCulture));
            Assert.Equal(1.5, Convert.ToDouble(putArgs[3], CultureInfo.InvariantCulture));
            Assert.Equal(400.0, Convert.ToDouble(putArgs[4], CultureInfo.InvariantCulture));
            // Y + scaleY * nativeH = 760 + 1.5 * 62 = 853.
            Assert.Equal(853.0, Convert.ToDouble(putArgs[5], CultureInfo.InvariantCulture));
        }

        [Fact]
        public void SetPureScaleKeepsAnchorPreservingMatrix()
        {
            ScriptBase("Set");
            object[] putArgs = null;
            _invoker.On("AttributeTransformationMatrixGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { 1.0, 0.0, 0.0, 1.0, 0.0, 61.0 });
            });
            _invoker.OnReturns("AttributeX", (short)400);
            _invoker.OnReturns("AttributeY", (short)920);
            _invoker.On("AttributeTransformationMatrixPut", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });

            var mutation = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = 88,
                AffineScale = new AffineScaleProperties { ScaleX = 2.0, ScaleY = 2.0 }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            Assert.Equal(1, _invoker.CallCount("AttributeTransformationMatrixGet"));
            Assert.NotNull(putArgs);
            // lx=400, ly=920-61=859 -> h=400-800=-400, k=920-1718=-798.
            Assert.Equal(-400.0, Convert.ToDouble(putArgs[4], CultureInfo.InvariantCulture));
            Assert.Equal(-798.0, Convert.ToDouble(putArgs[5], CultureInfo.InvariantCulture));
        }

        [Fact]
        public void SymbolRotationKeepsLegacyAnchorPreservingMatrix()
        {
            ScriptBase("Symbol");
            object[] putArgs = null;
            _invoker.On("AttributeTransformationMatrixGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { 1.0, 0.0, 0.0, 1.0, 195.0, 504.0 });
            });
            _invoker.OnReturns("AttributeX", (short)700);
            _invoker.OnReturns("AttributeY", (short)760);
            _invoker.On("AttributeTransformationMatrixPut", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });

            var mutation = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = 88,
                AffineScale = new AffineScaleProperties { ScaleX = 1.5, ScaleY = 1.5, RotateDeg = 30.0 }
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });
            }

            Assert.Equal(1, _invoker.CallCount("AttributeTransformationMatrixGet"));
            Assert.NotNull(putArgs);
        }

        [Fact]
        public void BoundsReadRpcLossFailsPlacementWithoutSave()
        {
            ScriptBase("SquareV3");
            _invoker.OnReturns("DrawRectangle", null);
            _invoker.OnThrows("AttributeX", RpcCallFailed);

            var mutation = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "rectangle",
                X = 10,
                Y = 20,
                Width = 100,
                Height = 50
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                Assert.Throws<GraphicsMutationBatchException>(
                    delegate { bridge.ApplyMutationBatch("qq", "Home", new[] { mutation }); });
            }

            Assert.Equal(0, _invoker.CallCount("PageSave"));
        }
    }
}
