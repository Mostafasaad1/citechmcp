using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Environment;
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
    /// Ticket #54 (ADR-0021 §§7–9): layout / z-order / orientation /
    /// grouping, anchor-preserving affine scaling, and merge-safe
    /// <c>set_page_properties</c> + <c>inspect_graphics_page</c>
    /// page-appearance read-back. Service tests run against a minimal
    /// temp Project (Home.ctg only) + FakeGraphicsBuilderBridge; bridge
    /// tests run against the scripted FakeComInvoker. No live Builder.
    /// </summary>
    public sealed class LayoutGroupingAndPagePropsServiceTests : IDisposable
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

        public LayoutGroupingAndPagePropsServiceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpLayout54Tests-" + Guid.NewGuid().ToString("N"));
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
            _registry.Register(InspectGenieTool.CreateDefinition());
            _context = new ToolContext(_host, _bridge, null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory
            };
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        }

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private ToolResult Call(Dictionary<string, object> arguments)
        {
            return Call("mutate_graphics_page", arguments);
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

        private static List<Dictionary<string, object>> Rows(object value)
        {
            return ((List<object>)value).Cast<Dictionary<string, object>>().ToList();
        }

        private static Dictionary<string, object> Op(params object[] keysAndValues)
        {
            var op = new Dictionary<string, object>();
            for (int i = 0; i < keysAndValues.Length; i += 2) op[(string)keysAndValues[i]] = keysAndValues[i + 1];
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

        private static Dictionary<string, object> RectOp(string refName)
        {
            var op = Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 20, "width", 200, "height", 80);
            if (refName != null) op["ref"] = refName;
            return op;
        }

        // --------------------------------------------------------------
        // arrange_objects
        // --------------------------------------------------------------

        [Fact]
        public void ArrangeWithRefAndNumericTargetsResolvesAndCarriesActionSpec()
        {
            ToolResult result = Call(MutateArgs(
                RectOp("card"),
                Op("kind", "arrange_objects", "an", "$card", "z_order", "front"),
                Op("kind", "arrange_objects", "ans", new List<object> { 11, 12 }, "rotate_90", 2, "mirror_horizontal", true)));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["card"]);

            Assert.Equal(3, _bridge.AppliedMutations.Count);
            GraphicsPageMutation arrange1 = _bridge.AppliedMutations[1];
            Assert.Equal("arrange_objects", arrange1.Operation);
            Assert.Equal("card", arrange1.TargetRef);
            Assert.Equal(100, arrange1.AnimationNumber.Value);
            Assert.Equal("front", arrange1.Arrange.ZOrder);

            GraphicsPageMutation arrange2 = _bridge.AppliedMutations[2];
            Assert.Equal(2, arrange2.Arrange.Rotate90.Value);
            Assert.True(arrange2.Arrange.MirrorHorizontal.Value);
            Assert.Contains(11, arrange2.TargetAnimationNumbers);
            Assert.Contains(12, arrange2.TargetAnimationNumbers);
        }

        [Fact]
        public void ArrangeLockTrueSucceedsWithOneWayWarning()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "arrange_objects", "an", 11, "lock", true)));

            Data(result);
            Assert.True(_bridge.AppliedMutations[0].Arrange.Lock.Value);
            Assert.Contains(result.Warnings, w => w.Contains("LockObject") && w.Contains("one-way"));
            Assert.Contains(result.Warnings, w => w.Contains("Break-Lock-Mode"));
        }

        [Fact]
        public void ArrangeLockFalseFailsFastExplainingComCannotUnlock()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "arrange_objects", "an", 11, "lock", false)));

            Assert.Equal("validation_failed", ErrorCode(result));
            string messages = string.Join(" ", Rows(ErrorDetails(result)["issues"]).Select(i => Convert.ToString(i["message"])));
            Assert.Contains("unlock", messages.ToLowerInvariant());
            Assert.Contains("Break-Lock-Mode", messages);
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void ArrangeWithoutAnyActionFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "an", 11)));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ArrangeWithBothAnAndAnsFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "an", 11, "ans", new List<object> { 12 }, "z_order", "back")));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ArrangeWithNeitherAnNorAnsFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "z_order", "front")));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ArrangeEmptyAnsFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "ans", new List<object>(), "z_order", "front")));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Theory]
        [InlineData("sideways")]
        [InlineData("")]
        public void ArrangeInvalidZOrderFailsFast(string bad)
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "an", 11, "z_order", bad)));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(4)]
        [InlineData(-1)]
        public void ArrangeRotate90OutOfRangeFailsFast(int bad)
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "an", 11, "rotate_90", bad)));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void ArrangeUnknownRefFailsFastWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "an", "$ghost", "z_order", "front")));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void ArrangeUnknownFieldFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "arrange_objects", "an", 11, "z_order", "front", "sparkle", true)));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        // --------------------------------------------------------------
        // group_objects / ungroup_object
        // --------------------------------------------------------------

        [Fact]
        public void GroupWithRefsInlinePropertiesRegistersGroupRef()
        {
            ToolResult result = Call(MutateArgs(
                RectOp("a"),
                RectOp("b"),
                Op("kind", "group_objects", "ans", new List<object> { "$a", "$B" }, "ref", "grp",
                    "properties", new Dictionary<string, object> { { "fill_color", "#112233" } })));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["a"]);
            Assert.Equal(101, refs["b"]);
            Assert.Equal(102, refs["grp"]);

            GraphicsPageMutation group = _bridge.AppliedMutations[2];
            Assert.Equal("group_objects", group.Operation);
            Assert.Equal("grp", group.Ref);
            Assert.True(group.HasInlineProperties);
            Assert.Equal("#112233", group.FillColorValue.Hex);
            Assert.Equal(2, group.TargetRefs.Count);
        }

        [Fact]
        public void GroupWithSingleEntryFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "group_objects", "ans", new List<object> { 11 })));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void GroupWithDuplicateAnsFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "group_objects", "ans", new List<object> { 11, 11 })));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void UngroupByRefResolvesGroupTarget()
        {
            ToolResult result = Call(MutateArgs(
                RectOp("a"),
                RectOp("b"),
                Op("kind", "group_objects", "ans", new List<object> { "$a", "$b" }, "ref", "grp"),
                Op("kind", "ungroup_object", "an", "$grp")));

            Data(result);
            GraphicsPageMutation ungroup = _bridge.AppliedMutations[3];
            Assert.Equal("ungroup_object", ungroup.Operation);
            Assert.Equal("grp", ungroup.TargetRef);
            Assert.Equal(102, ungroup.AnimationNumber.Value);
        }

        [Fact]
        public void UngroupWithoutAnFailsFast()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "ungroup_object")));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        // --------------------------------------------------------------
        // scale_x / scale_y / rotate_deg
        // --------------------------------------------------------------

        [Fact]
        public void SetPropertiesScaleAndRotateAreTyped()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_properties", "an", 11,
                    "properties", new Dictionary<string, object> { { "scale_x", 2.0 }, { "rotate_deg", 90.0 } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.AffineScale);
            Assert.Equal(2.0, applied.AffineScale.ScaleX.Value);
            Assert.Null(applied.AffineScale.ScaleY);
            Assert.Equal(90.0, applied.AffineScale.RotateDeg.Value);
        }

        [Fact]
        public void SetPropertiesScaleBoundaryValuesAreAccepted()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_properties", "an", 11,
                    "properties", new Dictionary<string, object> { { "scale_x", 0.05 }, { "scale_y", 20 }, { "rotate_deg", -360 } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal(0.05, applied.AffineScale.ScaleX.Value);
            Assert.Equal(20.0, applied.AffineScale.ScaleY.Value);
            Assert.Equal(-360.0, applied.AffineScale.RotateDeg.Value);
        }

        [Theory]
        [InlineData("scale_x", 0.04)]
        [InlineData("scale_x", 20.01)]
        [InlineData("scale_y", 0)]
        [InlineData("rotate_deg", 360.01)]
        [InlineData("rotate_deg", -361)]
        public void SetPropertiesScaleOutOfRangeFailsFast(string key, object bad)
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_properties", "an", 11,
                    "properties", new Dictionary<string, object> { { key, bad } })));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void SetPropertiesScaleNonNumericFailsFast()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_properties", "an", 11,
                    "properties", new Dictionary<string, object> { { "scale_x", "abc" } })));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void InlineScaleOnPlacementIsTyped()
        {
            Dictionary<string, object> op = RectOp(null);
            op["properties"] = new Dictionary<string, object> { { "scale_y", 0.5 } };
            ToolResult result = Call(MutateArgs(op));
            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal(0.5, applied.AffineScale.ScaleY.Value);
        }

        // --------------------------------------------------------------
        // set_page_properties
        // --------------------------------------------------------------

        private static Dictionary<string, object> PagePropsOp(params object[] extra)
        {
            var op = new Dictionary<string, object> { { "kind", "set_page_properties" } };
            for (int i = 0; i < extra.Length; i += 2) op[(string)extra[i]] = extra[i + 1];
            return op;
        }

        [Fact]
        public void SetPagePropertiesFullSpecIsTypedAndWarnsOnUnresolvedEvent()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp(
                "background_color", "#0F172A",
                "width", 1920,
                "height", 1080,
                "resolution", "hd1080",
                "titlebar", true,
                "title", "Overview",
                "description", "Main screen",
                "area", 12,
                "scan_time", "1000",
                "log_device", "LOG1",
                "previous_page", "Prev",
                "next_page", "Next",
                "cluster", "ClusterA",
                "cluster_inherit", false,
                "page_events", new Dictionary<string, object>
                {
                    { "on_entry", "GhostTag_Run" },
                    { "on_exit", null }
                })));

            Dictionary<string, object> data = Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("set_page_properties", applied.Operation);
            Assert.NotNull(applied.PageProperties);
            Assert.Equal("#0F172A", applied.PageProperties.BackgroundColor.Hex);
            Assert.Equal(1920, applied.PageProperties.Width.Value);
            Assert.Equal(1080, applied.PageProperties.Height.Value);
            Assert.Equal(7, applied.PageProperties.Resolution.Value);
            Assert.True(applied.PageProperties.Titlebar.Value);
            Assert.Equal("Overview", applied.PageProperties.Title);
            Assert.Equal("12", applied.PageProperties.Area);
            Assert.Equal("1000", applied.PageProperties.ScanTime);
            Assert.Equal("ClusterA", applied.PageProperties.Cluster);
            Assert.False(applied.PageProperties.ClusterInherit.Value);
            Assert.Equal("GhostTag_Run", applied.PageProperties.PageEvents.OnEntry);
            Assert.True(applied.PageProperties.PageEvents.HasOnExit);
            Assert.Null(applied.PageProperties.PageEvents.OnExit);

            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Contains(warnings, w => Convert.ToString(w["reference"]) == "GhostTag_Run"
                && Convert.ToString(w["field"]).StartsWith("page_events"));
        }

        [Fact]
        public void SetPagePropertiesFlashingBackgroundAndNumericResolutionAccepted()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp(
                "background_color", new Dictionary<string, object> { { "color", "#112233" }, { "flash_color", "#445566" } },
                "resolution", 2)));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.PageProperties.BackgroundColor.IsFlashing);
            Assert.Equal("#445566", applied.PageProperties.BackgroundColor.FlashHex);
            Assert.Equal(2, applied.PageProperties.Resolution.Value);
        }

        [Fact]
        public void SetPagePropertiesWithoutAnyFieldFailsFast()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp()));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void SetPagePropertiesUnknownKeyFailsFast()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp("sparkle", 1)));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Theory]
        [InlineData("width", 0)]
        [InlineData("width", 32768)]
        [InlineData("height", 0)]
        [InlineData("resolution", 8)]
        [InlineData("resolution", "4k")]
        [InlineData("area", 0)]
        [InlineData("area", 256)]
        [InlineData("area", "abc")]
        [InlineData("scan_time", 60001)]
        [InlineData("scan_time", "abc")]
        public void SetPagePropertiesInvalidScalarValuesFailFast(string key, object bad)
        {
            ToolResult result = Call(MutateArgs(PagePropsOp(key, bad)));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void SetPagePropertiesPaletteBackgroundFailsFast()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp("background_color", 5)));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void SetPagePropertiesMalformedBackgroundFailsFast()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp("background_color", "#12")));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void SetPagePropertiesUnknownPageEventKeyFailsFast()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp(
                "page_events", new Dictionary<string, object> { { "on_click", "X" } })));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void SetPagePropertiesNonStringPageEventFailsFast()
        {
            ToolResult result = Call(MutateArgs(PagePropsOp(
                "page_events", new Dictionary<string, object> { { "on_entry", 42 } })));
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        // --------------------------------------------------------------
        // inspect page_appearance
        // --------------------------------------------------------------

        [Fact]
        public void InspectEmitsPageAppearanceWhenBridgeReturnsIt()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject { ProjectName = MainProject, PageName = "Home", AnimationNumber = 11, ObjectType = "SquareV3" }
            };
            _bridge.PageAppearanceToReturn = new PageAppearanceInfo
            {
                ProjectName = MainProject,
                Style = "Standard",
                Template = "blank",
                Resolution = 7,
                Titlebar = true,
                Width = 1920,
                Height = 1080,
                BackgroundColor = GraphicsColorValue.FromHex("#0F172A", "#FF0000"),
                Title = "Overview",
                Area = "3",
                ClusterInherit = true,
                PageEvents = new PageEventsProperties { OnEntry = "entryExpr" }
            };

            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Dictionary<string, object> data = Data(result);
            var appearance = (Dictionary<string, object>)data["page_appearance"];
            Assert.Equal("#0F172A", appearance["background_color"]);
            Assert.Equal("#FF0000", appearance["background_flash_color_hex"]);
            Assert.Equal(1920, appearance["width"]);
            Assert.Equal(1080, appearance["height"]);
            Assert.Equal(7, appearance["resolution"]);
            Assert.Equal("hd1080", appearance["resolution_name"]);
            Assert.True((bool)appearance["titlebar"]);
            Assert.Equal("Standard", appearance["style"]);
            Assert.Equal("blank", appearance["template"]);
            Assert.Equal("Overview", appearance["title"]);
            Assert.Equal("3", appearance["area"]);
            Assert.True((bool)appearance["cluster_inherit"]);
            var events = (Dictionary<string, object>)appearance["page_events"];
            Assert.Equal("entryExpr", events["on_entry"]);
            Assert.False(events.ContainsKey("on_exit"));
        }

        [Fact]
        public void InspectOmitsPageAppearanceWhenBridgeReturnsNull()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject { ProjectName = MainProject, PageName = "Home", AnimationNumber = 11, ObjectType = "SquareV3" }
            };

            ToolResult result = Call("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.False(data.ContainsKey("page_appearance"));
        }

        [Fact]
        public void ToolCountStays57AndDescriptionsDocumentLayoutAndPageProps()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(65, registry.Definitions.Count);
            ToolDefinition mutate = null;
            ToolDefinition inspect = null;
            foreach (ToolDefinition definition in registry.Definitions)
            {
                if (definition.Name == "mutate_graphics_page") mutate = definition;
                if (definition.Name == "inspect_graphics_page") inspect = definition;
            }

            Assert.NotNull(mutate);
            Assert.Contains("arrange_objects", mutate.Description);
            Assert.Contains("group_objects", mutate.Description);
            Assert.Contains("set_page_properties", mutate.Description);
            Assert.Contains("scale_x", mutate.Description);
            Assert.Contains("LockObject", mutate.Description);
            Assert.NotNull(inspect);
            Assert.Contains("page_appearance", inspect.Description);
        }
    }

    /// <summary>Pure affine matrix math (ADR-0021 §8, spike-locked).</summary>
    public sealed class AffineTransformMathTests
    {
        [Fact]
        public void PureScalingAboutPageAnchor()
        {
            AffineMatrix m = AffineTransformMath.ComputeAnchorPreserving(2.0, 3.0, 0.0, 1, 0, 0, 1, 0, 0, 100, 200);
            Assert.Equal(2.0, m.A); Assert.Equal(0.0, m.B); Assert.Equal(0.0, m.C); Assert.Equal(3.0, m.D);
            Assert.Equal(-100.0, m.H); Assert.Equal(-400.0, m.K);
        }

        [Fact]
        public void Rotate90ClockwiseMatchesSpikeMatrix()
        {
            AffineMatrix m = AffineTransformMath.ComputeAnchorPreserving(1.0, 1.0, 90.0, 1, 0, 0, 1, 0, 0, 100, 200);
            Assert.Equal(0.0, m.A, 10); Assert.Equal(1.0, m.B, 10);
            Assert.Equal(-1.0, m.C, 10); Assert.Equal(0.0, m.D, 10);
            Assert.Equal(300.0, m.H, 10); Assert.Equal(100.0, m.K, 10);
        }

        [Fact]
        public void CompositeSymbolLocalOriginIsPreserved()
        {
            // quick_launch_pad-like: H0=20,K0=1, anchor (100,100), 2x uniform.
            AffineMatrix m = AffineTransformMath.ComputeAnchorPreserving(2.0, 2.0, 0.0, 1, 0, 0, 1, 20, 1, 100, 100);
            Assert.Equal(-60.0, m.H);
            Assert.Equal(-98.0, m.K);
        }

        [Fact]
        public void RotateWithNonUniformScale()
        {
            AffineMatrix m = AffineTransformMath.ComputeAnchorPreserving(2.0, 0.5, 90.0, 1, 0, 0, 1, 0, 0, 100, 200);
            Assert.Equal(0.0, m.A, 10); Assert.Equal(2.0, m.B, 10);
            Assert.Equal(-0.5, m.C, 10); Assert.Equal(0.0, m.D, 10);
            // H = 100 - (0*100 + -0.5*200) = 200 ; K = 200 - (2*100 + 0) = 0
            Assert.Equal(200.0, m.H, 10); Assert.Equal(0.0, m.K, 10);
        }

        [Fact]
        public void IdentityScaleKeepsTranslationWhenNoOffset()
        {
            AffineMatrix m = AffineTransformMath.ComputeAnchorPreserving(1.0, 1.0, 0.0, 1, 0, 0, 1, 0, 0, 100, 200);
            Assert.Equal(0.0, m.H); Assert.Equal(0.0, m.K);
        }
    }

    /// <summary>Bridge-seam tests (scripted COM invoker) for #54 execution.</summary>
    public sealed class LayoutGroupingAndPagePropsBridgeTests
    {
        private const int DispEException = unchecked((int)0x80020009);
        private const int RpcCallFailed = unchecked((int)0x800706BE);

        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment();
        private readonly FakeComInvoker _invoker = new FakeComInvoker();

        private GraphicsBuilderBridge CreateBridge()
        {
            return new GraphicsBuilderBridge(
                _host, null, _invoker, new StaComQueue(), null,
                delegate { return null; }, null, null, null, null, null, null, TimeSpan.Zero);
        }

        private void ScriptBase(int verifyAn)
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", (short)verifyAn);
            _invoker.OnReturns("AttributeClass", "SquareV3");
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        [Fact]
        public void BridgeArrangeExecutesZOrderRotateAndMirrorPerTarget()
        {
            ScriptBase(11);
            var selects = new List<object>();
            _invoker.On("PageSelectObject", delegate(object[] args) { selects.Add(args[0]); return new ComInvocationResult(null, null); });
            _invoker.OnReturns("PositionBringToFront", null);
            _invoker.OnReturns("PositionRotate", null);
            _invoker.OnReturns("PositionMirrorHorizontal", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "arrange_objects",
                        AnimationNumber = 11,
                        Arrange = new ArrangeObjectsSpec { ZOrder = "front", Rotate90 = 2, MirrorHorizontal = true }
                    }
                });

                Assert.Equal(new object[] { (short)11 }, selects.ToArray());
                Assert.Equal(1, _invoker.CallCount("PositionBringToFront"));
                Assert.Equal(2, _invoker.CallCount("PositionRotate"));
                Assert.Equal(1, _invoker.CallCount("PositionMirrorHorizontal"));
                Assert.Equal(11, result.Results[0].AnimationNumber.Value);
            }
        }

        [Fact]
        public void BridgeArrangeSendBackForwardBackwardAndMirrorVertical()
        {
            ScriptBase(11);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PositionSendToBack", null);
            _invoker.OnReturns("PositionBringForwards", null);
            _invoker.OnReturns("PositionSendBackwards", null);
            _invoker.OnReturns("PositionMirrorVertical", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation { Operation = "arrange_objects", AnimationNumber = 11, Arrange = new ArrangeObjectsSpec { ZOrder = "back" } },
                    new GraphicsPageMutation { Operation = "arrange_objects", AnimationNumber = 11, Arrange = new ArrangeObjectsSpec { ZOrder = "forward" } },
                    new GraphicsPageMutation { Operation = "arrange_objects", AnimationNumber = 11, Arrange = new ArrangeObjectsSpec { ZOrder = "backward", MirrorVertical = true } }
                });
            }

            Assert.Equal(1, _invoker.CallCount("PositionSendToBack"));
            Assert.Equal(1, _invoker.CallCount("PositionBringForwards"));
            Assert.Equal(1, _invoker.CallCount("PositionSendBackwards"));
            Assert.Equal(1, _invoker.CallCount("PositionMirrorVertical"));
        }

        [Fact]
        public void BridgeArrangeLockCallsLockObjectWarnsAndSkipsVerifyPresence()
        {
            // Verify enumeration returns a different AN (locked object is
            // hollow/invisible per spike §7); lock targets are exempt.
            ScriptBase(99);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("LockObject", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "arrange_objects",
                        AnimationNumber = 11,
                        Arrange = new ArrangeObjectsSpec { Lock = true }
                    }
                });

                Assert.Equal(1, _invoker.CallCount("LockObject"));
                Assert.Contains(result.Results[0].Warnings, w => w.Contains("LockObject") && w.Contains("one-way"));
            }
        }

        [Fact]
        public void BridgeArrangeLockFalseFailsBeforeAnyPositionCall()
        {
            ScriptBase(11);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("LockObject", null);
            _invoker.OnReturns("PositionBringToFront", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(delegate
                {
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "arrange_objects",
                            AnimationNumber = 11,
                            Arrange = new ArrangeObjectsSpec { Lock = false, ZOrder = "front" }
                        }
                    });
                });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Contains("unlock", ex.FailureMessage.ToLowerInvariant());
                Assert.Equal(0, _invoker.CallCount("PositionBringToFront"));
                Assert.Equal(0, _invoker.CallCount("LockObject"));
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeGroupSelectsAddsGroupsAndRegistersRef()
        {
            ScriptBase(77);
            var selects = new List<object>();
            var adds = new List<object>();
            _invoker.On("PageSelectObject", delegate(object[] args) { selects.Add(args[0]); return new ComInvocationResult(null, null); });
            _invoker.On("PageSelectObjectAdd", delegate(object[] args) { adds.Add(args[0]); return new ComInvocationResult(null, null); });
            _invoker.OnReturns("PageGroupSelectedObjects", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "group_objects",
                        Ref = "grp",
                        TargetAnimationNumbers = new List<int> { 101, 102 },
                        TargetRefs = new List<object> { 101, 102 }
                    }
                });

                Assert.Equal(new object[] { (short)101 }, selects.ToArray());
                Assert.Equal(new object[] { (short)102 }, adds.ToArray());
                Assert.Equal(1, _invoker.CallCount("PageGroupSelectedObjects"));
                Assert.Equal(77, result.Results[0].AnimationNumber.Value);
                Assert.Equal("Group", result.Results[0].ObjectType);
                Assert.Equal(77, result.ResolvedRefs["grp"]);
            }
        }

        [Fact]
        public void BridgeUngroupNonGroupFailsValidationWithoutUngroupCall()
        {
            ScriptBase(11);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("AttributeClass", "SquareV3");
            _invoker.OnReturns("PageUngroupSelectedObject", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(delegate
                {
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation { Operation = "ungroup_object", AnimationNumber = 11 }
                    });
                });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PageUngroupSelectedObject"));
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeUngroupGroupSucceeds()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("AttributeClass", "Group");
            _invoker.OnReturns("PageUngroupSelectedObject", null);
            _invoker.OnThrows("PageSelectFirstObjectEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation { Operation = "ungroup_object", AnimationNumber = 11 }
                });
                Assert.Equal(1, _invoker.CallCount("PageUngroupSelectedObject"));
                Assert.Equal(11, result.Results[0].AnimationNumber.Value);
            }
        }

        [Fact]
        public void BridgeAffineReadsMatrixAndAnchorThenPutsPreservingCompositeOrigin()
        {
            ScriptBase(11);
            _invoker.OnReturns("PageSelectObject", null);
            object[] putArgs = null;
            _invoker.On("AttributeTransformationMatrixGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { 1.0, 0.0, 0.0, 1.0, 20.0, 1.0 });
            });
            _invoker.OnReturns("AttributeX", (short)100);
            _invoker.OnReturns("AttributeY", (short)100);
            _invoker.On("AttributeTransformationMatrixPut", delegate(object[] args)
            {
                putArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        AffineScale = new AffineScaleProperties { ScaleX = 2.0, ScaleY = 2.0 }
                    }
                });
            }

            Assert.NotNull(putArgs);
            Assert.Equal(2.0, Convert.ToDouble(putArgs[0]));
            Assert.Equal(0.0, Convert.ToDouble(putArgs[1]));
            Assert.Equal(0.0, Convert.ToDouble(putArgs[2]));
            Assert.Equal(2.0, Convert.ToDouble(putArgs[3]));
            Assert.Equal(-60.0, Convert.ToDouble(putArgs[4]));
            Assert.Equal(-98.0, Convert.ToDouble(putArgs[5]));
            Assert.Equal(1, _invoker.CallCount("AttributeTransformationMatrixGet"));
        }

        [Fact]
        public void BridgeSetPagePropertiesMergesAppearanceAndEventsPreservingLinkedFields()
        {
            ScriptBase(11);
            object[] setExArgs = null;
            object[] putExArgs = null;
            _invoker.On("PageAppearanceGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "MainProj", "Standard", "blank", (short)2, true, (short)800, (short)580, 0x6095CA, 0x6095CA });
            });
            _invoker.On("PageAppearanceSetEx", delegate(object[] args) { setExArgs = args; return new ComInvocationResult(null, null); });
            _invoker.On("PageEventsGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "oldEntry", "oldExit", "", "", "", "" });
            });
            _invoker.On("PageEventsPutEx", delegate(object[] args) { putExArgs = args; return new ComInvocationResult(null, null); });

            var events = new PageEventsProperties { OnEntry = "newEntry" };
            events.OnExit = null; // explicit clear

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_page_properties",
                        PageProperties = new PagePropertiesSpec
                        {
                            BackgroundColor = GraphicsColorValue.FromHex("#0F172A"),
                            Width = 1920,
                            Title = "Overview",
                            PageEvents = events
                        }
                    }
                });
            }

            Assert.NotNull(setExArgs);
            Assert.Equal("Standard", setExArgs[0]);
            Assert.Equal("blank", setExArgs[1]);
            Assert.Equal((short)2, setExArgs[2]);
            Assert.Equal(true, setExArgs[3]);
            Assert.Equal((short)1920, setExArgs[4]);
            Assert.Equal((short)580, setExArgs[5]);
            Assert.Equal(0x0F172A, setExArgs[6]);
            Assert.Equal(0x0F172A, setExArgs[7]);

            Assert.Equal("newEntry", putExArgs[0]);
            Assert.Equal("", putExArgs[1]);

            Assert.Contains(_invoker.PropertyPuts, p => (string)p[0] == "PageTitle" && (string)p[1] == "Overview");
            Assert.DoesNotContain(_invoker.PropertyPuts, p => (string)p[0] == "PageDescription");
        }

        [Fact]
        public void BridgeSetPagePropertiesEventsOnlySkipsAppearance()
        {
            ScriptBase(11);
            _invoker.On("PageEventsGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "", "", "oldWhile", "", "", "" });
            });
            object[] putExArgs = null;
            _invoker.On("PageEventsPutEx", delegate(object[] args) { putExArgs = args; return new ComInvocationResult(null, null); });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_page_properties",
                        PageProperties = new PagePropertiesSpec
                        {
                            PageEvents = new PageEventsProperties { WhileShown = "shownExpr" }
                        }
                    }
                });
            }

            Assert.Equal(0, _invoker.CallCount("PageAppearanceGetEx"));
            Assert.Equal(0, _invoker.CallCount("PageAppearanceSetEx"));
            Assert.Equal("shownExpr", putExArgs[2]);
        }

        [Fact]
        public void BridgeAffineRpcSessionLossFailsBatchWithoutSave()
        {
            ScriptBase(11);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnThrows("AttributeTransformationMatrixGet", RpcCallFailed);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(delegate
                {
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            AffineScale = new AffineScaleProperties { ScaleX = 2.0 }
                        }
                    });
                });
                Assert.Equal(ToolErrorCode.InternalError, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeGroupInlinePropertiesApplyToNewGroup()
        {
            ScriptBase(77);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageSelectObjectAdd", null);
            _invoker.OnReturns("PageGroupSelectedObjects", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "group_objects",
                        Ref = "grp",
                        TargetAnimationNumbers = new List<int> { 101, 102 },
                        TargetRefs = new List<object> { 101, 102 },
                        HasInlineProperties = true,
                        FillColorValue = GraphicsColorValue.FromHex("#112233"),
                        InlineProperties = new Dictionary<string, object> { { "fill_color", "#112233" } },
                        Properties = new Dictionary<string, object> { { "fill_color", "#112233" } }
                    }
                });
                Assert.Equal(77, result.Results[0].AnimationNumber.Value);
                Assert.Contains(_invoker.PropertyPuts,
                    p => (string)p[0] == "AttributeFillOnColourEx" && (int)p[1] == 0x00112233);
            }
        }

        [Fact]
        public void BridgeBatchVerifyExemptsGroupedChildrenAbsentAfterSave()
        {
            // Ticket #55 live evidence: grouping consumes the child
            // objects into the new Group — after PageSave the
            // re-enumeration lists the Group AN (103) but NOT the grouped
            // child ANs (101/102). The post-save verify must exempt
            // same-batch grouped children (the Group AN itself stays
            // presence-checked); without the exemption this batch rolled
            // back live at 'verify' with AN 101 missing.
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageSelectObjectAdd", null);
            _invoker.OnReturns("PageGroupSelectedObjects", null);
            _invoker.OnReturns("DrawRectangle", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeClass", "SquareV3");
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
            _invoker.On("AttributeAN", delegate(object[] args)
            {
                int draws = _invoker.CallCount("DrawRectangle");
                int groups = _invoker.CallCount("PageGroupSelectedObjects");
                short value = groups > 0 ? (short)103 : draws <= 1 ? (short)101 : (short)102;
                return new ComInvocationResult((object)value, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "place_primitive", PrimitiveType = "rectangle", Ref = "a",
                        X = 10, Y = 20, Width = 100, Height = 50
                    },
                    new GraphicsPageMutation
                    {
                        Operation = "place_primitive", PrimitiveType = "rectangle", Ref = "b",
                        X = 200, Y = 20, Width = 100, Height = 50
                    },
                    new GraphicsPageMutation
                    {
                        Operation = "group_objects", Ref = "grp",
                        TargetRefs = new List<object> { "a", "b" }
                    }
                });

                Assert.Equal(3, result.Results.Count);
                Assert.Equal(101, result.Results[0].AnimationNumber.Value);
                Assert.Equal(102, result.Results[1].AnimationNumber.Value);
                Assert.Equal(103, result.Results[2].AnimationNumber.Value);
                Assert.Equal(103, result.ResolvedRefs["grp"]);
            }
        }

        [Fact]
        public void BridgeInlineAffineAppliesAfterPlacement()
        {
            ScriptBase(88);
            _invoker.OnReturns("DrawRectangle", null);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.On("AttributeTransformationMatrixGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { 1.0, 0.0, 0.0, 1.0, 0.0, 0.0 });
            });
            _invoker.OnReturns("AttributeX", (short)50);
            _invoker.OnReturns("AttributeY", (short)60);
            object[] putArgs = null;
            _invoker.On("AttributeTransformationMatrixPut", delegate(object[] args) { putArgs = args; return new ComInvocationResult(null, null); });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "place_primitive",
                        PrimitiveType = "rectangle",
                        X = 50, Y = 60, Width = 100, Height = 50,
                        AffineScale = new AffineScaleProperties { ScaleX = 2.0, ScaleY = 2.0 }
                    }
                });
            }

            Assert.NotNull(putArgs);
            Assert.Equal(-50.0, Convert.ToDouble(putArgs[4]));
            Assert.Equal(-60.0, Convert.ToDouble(putArgs[5]));
        }

        [Fact]
        public void BridgeBagShapedArrangeAndPagePropertiesResolve()
        {
            ScriptBase(11);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PositionBringToFront", null);
            _invoker.OnReturns("LockObject", null);
            object[] setExArgs = null;
            object[] putExArgs = null;
            _invoker.On("PageAppearanceGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "MainProj", "StyleA", "tpl", (short)2, false, (short)800, (short)600, 0x111111, 0x111111 });
            });
            _invoker.On("PageAppearanceSetEx", delegate(object[] args) { setExArgs = args; return new ComInvocationResult(null, null); });
            _invoker.On("PageEventsGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "", "oldExit", "", "", "", "" });
            });
            _invoker.On("PageEventsPutEx", delegate(object[] args) { putExArgs = args; return new ComInvocationResult(null, null); });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "arrange_objects",
                        AnimationNumber = 11,
                        Properties = new Dictionary<string, object> { { "z_order", "front" }, { "lock", true } }
                    },
                    new GraphicsPageMutation
                    {
                        Operation = "set_page_properties",
                        Properties = new Dictionary<string, object>
                        {
                            { "background_color", "#223344" },
                            { "width", 1024 },
                            { "page_events", new Dictionary<string, object> { { "on_entry", "entryExpr" } } }
                        }
                    }
                });
                Assert.Contains(result.Results[0].Warnings, w => w.Contains("LockObject"));
            }

            Assert.Equal(1, _invoker.CallCount("PositionBringToFront"));
            Assert.Equal(1, _invoker.CallCount("LockObject"));
            Assert.Equal("StyleA", setExArgs[0]);
            Assert.Equal("tpl", setExArgs[1]);
            Assert.Equal((short)1024, setExArgs[4]);
            Assert.Equal(0x223344, setExArgs[6]);
            Assert.Equal("entryExpr", putExArgs[0]);
            Assert.Equal("oldExit", putExArgs[1]);
        }

        [Fact]
        public void BridgeReadPageAppearanceReturnsMergedReadBack()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.On("PageAppearanceGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "MainProj", "Standard", "blank", (short)7, true, (short)1920, (short)1080, 0x0F172A, 0xFF0000 });
            });
            _invoker.OnReturns("PageTitle", "Overview");
            _invoker.OnReturns("PageDescription", "");
            _invoker.OnReturns("PageArea", "3");
            _invoker.OnReturns("PageScanTime", "500");
            _invoker.OnReturns("PageLogDevice", "");
            _invoker.OnReturns("PagePrevious", "");
            _invoker.OnReturns("PageNext", "NextPage");
            _invoker.OnReturns("PageClusterName", "");
            _invoker.OnReturns("PageClusterInherit", true);
            _invoker.On("PageEventsGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { "entryExpr", "", "", "", "", "" });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                PageAppearanceInfo info = bridge.ReadPageAppearance("qq", "Home");
                Assert.NotNull(info);
                Assert.Equal("Standard", info.Style);
                Assert.Equal("blank", info.Template);
                Assert.Equal(7, info.Resolution.Value);
                Assert.True(info.Titlebar.Value);
                Assert.Equal(1920, info.Width.Value);
                Assert.Equal("#0F172A", info.BackgroundColor.Hex);
                Assert.Equal("#FF0000", info.BackgroundColor.FlashHex);
                Assert.Equal("Overview", info.Title);
                Assert.Equal("3", info.Area);
                Assert.Equal("NextPage", info.NextPage);
                Assert.True(info.ClusterInherit.Value);
                Assert.Equal("entryExpr", info.PageEvents.OnEntry);
            }
        }

        [Fact]
        public void BridgeReadPageAppearanceReturnsNullWhenGetExFailsNonRpc()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnThrows("PageAppearanceGetEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                PageAppearanceInfo info = bridge.ReadPageAppearance("qq", "Home");
                Assert.Null(info);
            }
        }
    }
}
