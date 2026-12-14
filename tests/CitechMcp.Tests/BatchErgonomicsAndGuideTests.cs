using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
    /// Ticket #51 (ADR-0021 batch ergonomics): intra-batch $ref handles,
    /// inline placement properties, and the built-in HMI design guide
    /// resource. Service tests run against a minimal temp Project
    /// (Home.ctg only) + FakeGraphicsBuilderBridge; bridge tests run
    /// against the scripted FakeComInvoker. No live Builder contact.
    /// </summary>
    public sealed class BatchErgonomicsServiceTests : IDisposable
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

        public BatchErgonomicsServiceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpBatchErgoTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            string mainDir = Path.Combine(_userRoot, MainProject);
            Directory.CreateDirectory(mainDir);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);
            File.WriteAllBytes(Path.Combine(mainDir, "Home.ctg"), (byte[])OriginalPageBytes.Clone());
            File.WriteAllBytes(Path.Combine(mainDir, "mylib.ctl"), new byte[] { 9, 9 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = mainDir;

            _bridge = new FakeGraphicsBuilderBridge();
            _bridge.GenieSchemas["Motor1"] = new GenieSchema
            {
                GenieName = "Motor1",
                LibraryName = "mylib",
                SourceProject = MainProject,
                SubstitutionParameters = new List<string> { "Tag", "MotorTag" },
                Parameters = new List<GenieParameter>
                {
                    new GenieParameter { Name = "Tag", DefaultValue = string.Empty },
                    new GenieParameter { Name = "MotorTag", DefaultValue = "Pump01" }
                }
            };

            _registry = new ToolRegistry();
            _registry.Register(MutateGraphicsPageTool.CreateDefinition());
            _registry.Register(InspectGenieTool.CreateDefinition());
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

        private static List<Dictionary<string, object>> Rows(object value)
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

        private static Dictionary<string, object> RectOp(string refName)
        {
            var op = Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 20, "width", 200, "height", 80);
            if (refName != null) op["ref"] = refName;
            return op;
        }

        [Fact]
        public void RefDefinedThenReferencedInSetAndDeleteResolvesAndReturnsRefsEnvelope()
        {
            ToolResult result = Call(MutateArgs(
                RectOp("card"),
                Op("kind", "place_primitive", "primitive_type", "text", "x", 30, "y", 40, "text", "Hello", "ref", "title"),
                Op("kind", "set_properties", "an", "$card",
                    "properties", new Dictionary<string, object> { { "fill_color", 5 } }),
                Op("kind", "delete_objects", "ans", new List<object> { "$TITLE", 42 })));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["card"]);
            Assert.Equal(101, refs["title"]);

            List<Dictionary<string, object>> applied = Rows(data["applied"]);
            Assert.Equal(100, applied[2]["an"]);
            Assert.Equal(new object[] { 101, 42 }, ((List<object>)applied[3]["ans"]).ToArray());

            Assert.Equal(4, _bridge.AppliedMutations.Count);
            Assert.Equal("card", _bridge.AppliedMutations[0].Ref);
            Assert.Equal("card", _bridge.AppliedMutations[2].TargetRef);
            Assert.Equal(100, _bridge.AppliedMutations[2].AnimationNumber.Value);
            Assert.Contains(_bridge.AppliedMutations[3].TargetRefs,
                entry => string.Equals(Convert.ToString(entry), "title", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(42, _bridge.AppliedMutations[3].TargetRefs);
        }

        [Fact]
        public void NoRefsUsedEnvelopeOmitsRefsKeyPreservingExistingShape()
        {
            ToolResult result = Call(MutateArgs(RectOp(null)));

            Dictionary<string, object> data = Data(result);
            Assert.False(data.ContainsKey("refs"));
            Assert.Equal("MainProj", data["project_name"]);
            Assert.Equal("Home", data["page_name"]);
            Assert.Single(Rows(data["applied"]));
        }

        [Fact]
        public void DuplicateRefCaseInsensitiveFailsFastWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(RectOp("card"), RectOp("Card")));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Contains(Rows(ErrorDetails(result)["issues"]),
                issue => Convert.ToString(issue["field"]) == "ref");
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Empty(_bridge.AppliedMutations);
        }

        [Fact]
        public void ForwardRefFailsFastWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_properties", "an", "$later",
                    "properties", new Dictionary<string, object> { { "fill_color", 5 } }),
                RectOp("later")));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void UnknownRefFailsFastWithZeroBuilderCalls()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "delete_objects", "ans", new List<object> { "$ghost" })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("$card")]
        [InlineData("123abc")]
        [InlineData("a b")]
        [InlineData("a$b")]
        [InlineData("card!")]
        public void InvalidRefDefinitionsFailFast(string badRef)
        {
            ToolResult result = Call(MutateArgs(RectOp(badRef)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void OverlongRefDefinitionFailsFast()
        {
            string badRef = new string('a', 65);
            ToolResult result = Call(MutateArgs(RectOp(badRef)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Theory]
        [InlineData("$")]
        [InlineData("$123")]
        [InlineData("$card!")]
        [InlineData("card")]
        public void MalformedTargetRefInSetPropertiesFailsFast(string badAn)
        {
            ToolResult result = Call(MutateArgs(
                RectOp("card"),
                Op("kind", "set_properties", "an", badAn,
                    "properties", new Dictionary<string, object> { { "fill_color", 5 } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Theory]
        [InlineData("$")]
        [InlineData("$9lives")]
        public void MalformedTargetRefInDeleteAnsFailsFast(string badEntry)
        {
            ToolResult result = Call(MutateArgs(
                RectOp("card"),
                Op("kind", "delete_objects", "ans", new List<object> { badEntry })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void RefOnNonPlacementOperationIsRejected()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "set_properties", "an", 11, "ref", "card",
                    "properties", new Dictionary<string, object> { { "fill_color", 5 } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void InlinePropertiesOnPrimitiveAreTypedMirroredAndFlagged()
        {
            Dictionary<string, object> op = RectOp("card");
            op["properties"] = new Dictionary<string, object>
            {
                { "fill_color", "#a0b1c2" },
                { "line_color", 7 },
                { "display_value", "GhostTag + 1" }
            };

            ToolResult result = Call(MutateArgs(op));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["card"]);
            // ADR-0004 wiring warning pipeline runs for inline expressions.
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Contains(warnings, w => Convert.ToString(w["reference"]) == "GhostTag");

            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.HasInlineProperties);
            Assert.Equal("#A0B1C2", applied.FillColorValue.Hex);
            Assert.Equal(7, applied.LineColorValue.PaletteIndex);
            Assert.Equal("#A0B1C2", applied.InlineProperties["fill_color"]);
            Assert.Equal("#A0B1C2", applied.Properties["fill_color"]);
            Assert.Equal(100, applied.AnimationNumber.Value);
        }

        [Fact]
        public void InlineClearedAnimationIsTrackedInlineAndMirrored()
        {
            Dictionary<string, object> op = RectOp(null);
            op["properties"] = new Dictionary<string, object>
            {
                { "movement", null },
                { "fill_color", 5 }
            };

            ToolResult result = Call(MutateArgs(op));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.HasInlineProperties);
            Assert.Contains("movement", applied.InlineClearedProperties);
            Assert.Contains(applied.ClearedProperties,
                key => string.Equals(key, "movement", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(5, applied.Properties["fill_color"]);
        }

        [Theory]
        [InlineData("x")]
        [InlineData("y")]
        [InlineData("X")]
        public void InlineXYIsRejectedWithZeroBuilderCalls(string axis)
        {
            Dictionary<string, object> op = RectOp(null);
            op["properties"] = new Dictionary<string, object> { { axis, 99 } };

            ToolResult result = Call(MutateArgs(op));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void InlineUnknownPropertyKeyIsRejected()
        {
            Dictionary<string, object> op = RectOp(null);
            op["properties"] = new Dictionary<string, object> { { "sparkle", 1 } };

            ToolResult result = Call(MutateArgs(op));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Theory]
        [InlineData("nope")]
        [InlineData(42)]
        public void InlineNonObjectPropertiesIsRejected(object badProperties)
        {
            Dictionary<string, object> op = RectOp(null);
            op["properties"] = badProperties;

            ToolResult result = Call(MutateArgs(op));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void InlineTouchAndTouchCicodeAreMutuallyExclusive()
        {
            Dictionary<string, object> op = RectOp(null);
            op["properties"] = new Dictionary<string, object>
            {
                { "touch_cicode", "Pump01_Run" },
                {
                    "touch", new Dictionary<string, object>
                    {
                        { "down", new Dictionary<string, object> { { "expression", "Pump01_Run" } } }
                    }
                }
            };

            ToolResult result = Call(MutateArgs(op));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void InlineDisplayStatesAndDisplayValueAreMutuallyExclusive()
        {
            Dictionary<string, object> op = Op(
                "kind", "place_primitive", "primitive_type", "text", "x", 10, "y", 10, "text", "Hi");
            op["properties"] = new Dictionary<string, object>
            {
                { "display_value", "Tank_Level" },
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", new List<object> { "Tank_Level" } },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", 0 }, { "text", "Off" } },
                                new Dictionary<string, object> { { "index", 1 }, { "text", "On" } }
                            }
                        }
                    }
                }
            };

            ToolResult result = Call(MutateArgs(op));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void InlineDisplayValueOnNumberDisplayWarnsForUnresolvedTag()
        {
            Dictionary<string, object> op = Op(
                "kind", "place_primitive", "primitive_type", "number_display", "x", 10, "y", 10);
            op["properties"] = new Dictionary<string, object> { { "display_value", "GhostTag" } };

            ToolResult result = Call(MutateArgs(op));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Contains(warnings, w =>
                Convert.ToString(w["reference"]) == "GhostTag"
                && Convert.ToString(w["field"]) == "display_value");
        }

        [Fact]
        public void InlineSymbolSetInsidePlaceSymbolSetIsRejected()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_symbol_set", "x", 10, "y", 10,
                "mode", "on_off",
                "expressions", new List<object> { "Pump01_Run" },
                "symbols", new List<object>
                {
                    new Dictionary<string, object> { { "state_index", 0 }, { "library_name", "mylib" }, { "symbol_name", "S0" } },
                    new Dictionary<string, object> { { "state_index", 1 }, { "library_name", "mylib" }, { "symbol_name", "S1" } }
                },
                "properties", new Dictionary<string, object>
                {
                    {
                        "symbol_set", new Dictionary<string, object>
                        {
                            { "mode", "on_off" },
                            { "expressions", new List<object> { "Pump01_Run" } },
                            { "symbols", new List<object>() }
                        }
                    }
                })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void InlinePropertiesOnPlaceSymbolAreAccepted()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_symbol", "library_name", "mylib", "symbol_name", "PumpSymbol",
                "x", 10, "y", 20, "ref", "pump",
                "properties", new Dictionary<string, object> { { "fill_color", "#112233" } })));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["pump"]);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.HasInlineProperties);
            Assert.Equal("#112233", applied.FillColorValue.Hex);
        }

        [Fact]
        public void InlinePropertiesOnPlaceGenieAreAcceptedWithRef()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_genie", "library_name", "mylib", "genie_name", "Motor1",
                "x", 120, "y", 80, "ref", "motor1",
                "substitutions", new Dictionary<string, object> { { "MotorTag", "Anything" } },
                "properties", new Dictionary<string, object> { { "visibility", "Anything > 0" } })));

            Dictionary<string, object> data = Data(result);
            var refs = (Dictionary<string, object>)data["refs"];
            Assert.Equal(100, refs["motor1"]);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("motor1", applied.Ref);
            Assert.True(applied.HasInlineProperties);
            Assert.Equal("Anything > 0", applied.InlineProperties["visibility"]);
        }

        [Fact]
        public void ToolCountStays57AndMutateDescriptionDocumentsBatchErgonomics()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(64, registry.Definitions.Count);
            ToolDefinition mutate = null;
            foreach (ToolDefinition definition in registry.Definitions)
            {
                if (definition.Name == "mutate_graphics_page") mutate = definition;
            }

            Assert.NotNull(mutate);
            Assert.Contains("$ref", mutate.Description);
            Assert.Contains("inline", mutate.Description.ToLowerInvariant());
            Assert.Contains("ref", mutate.Description);
        }
    }

    /// <summary>Bridge-seam tests (scripted COM invoker) for #51 execution.</summary>
    public sealed class BatchErgonomicsBridgeTests
    {
        private const int DispEException = unchecked((int)0x80020009);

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

        private void ScriptBase()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", (short)88);
            _invoker.OnReturns("AttributeClass", "SquareV3");
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        [Fact]
        public void BridgeResolvesRefForSetPropertiesAndAppliesInlineTrueColorAfterPlacement()
        {
            ScriptBase();
            var selects = new List<object>();
            _invoker.On("DrawRectangle", delegate(object[] args) { return new ComInvocationResult(null, null); });
            _invoker.On("PageSelectObject", delegate(object[] args)
            {
                selects.Add(args[0]);
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "place_primitive",
                        PrimitiveType = "rectangle",
                        X = 50,
                        Y = 60,
                        Width = 200,
                        Height = 80,
                        Ref = "card",
                        HasInlineProperties = true,
                        FillColorValue = GraphicsColorValue.FromHex("#112233"),
                        InlineProperties = new Dictionary<string, object> { { "fill_color", "#112233" } },
                        Properties = new Dictionary<string, object>
                        {
                            { "x", 50 }, { "y", 60 }, { "width", 200 }, { "height", 80 },
                            { "primitive_type", "rectangle" }, { "fill_color", "#112233" }
                        }
                    },
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        TargetRef = "card",
                        Properties = new Dictionary<string, object> { { "visibility", "Pump01_Run" } }
                    }
                });

                Assert.True(result.Saved);
                Assert.Equal(88, result.ResolvedRefs["card"]);
                Assert.Equal(88, result.Results[1].AnimationNumber.Value);
                // Inline application selects the placed AN, then set_properties selects the resolved ref AN.
                Assert.Equal(new object[] { (short)88, (short)88 }, selects.ToArray());
                Assert.Contains(_invoker.PropertyPuts,
                    p => (string)p[0] == "AttributeFillOnColourEx" && (int)p[1] == 0x00112233);
                Assert.Contains(_invoker.PropertyPuts,
                    p => (string)p[0] == "AttributeSetFill" && (bool)p[1]);
                Assert.Contains(_invoker.PropertyPuts,
                    p => (string)p[0] == "PropertyVisibility" && (string)p[1] == "Pump01_Run");
            }
        }

        [Fact]
        public void BridgeInlineIncompatibleAnimationReportsPlacedANAndFailsBatch()
        {
            ScriptBase();
            _invoker.OnReturns("DrawRectangle", null);

            var placed = new GraphicsPageMutation
            {
                Operation = "place_primitive",
                PrimitiveType = "rectangle",
                X = 50,
                Y = 60,
                Width = 200,
                Height = 80,
                Ref = "card",
                HasInlineProperties = true,
                DisplayStates = new DisplayStatesProperties
                {
                    Mode = "on_off",
                    Expressions = new List<string> { "Tank_Level" },
                    States = new List<DisplayStateEntry>
                    {
                        new DisplayStateEntry { Index = 0, Text = "Off" },
                        new DisplayStateEntry { Index = 1, Text = "On" }
                    }
                },
                InlineProperties = new Dictionary<string, object> { { "display_states", "inline" } },
                Properties = new Dictionary<string, object>()
            };

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate { bridge.ApplyMutationBatch("qq", "Home", new[] { placed }); });
                Assert.Contains("AN 88", ex.FailureMessage);
                Assert.Empty(ex.AppliedOperationIndexes);
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeUnresolvedTargetRefFailsValidationFailed()
        {
            ScriptBase();
            _invoker.OnReturns("PageDeleteObject", null);
            _invoker.OnReturns("PageSelectObject", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate
                    {
                        bridge.ApplyMutationBatch("qq", "Home", new[]
                        {
                            new GraphicsPageMutation
                            {
                                Operation = "delete_objects",
                                TargetRefs = new List<object> { "ghost" }
                            }
                        });
                    });
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PageDeleteObject"));
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }
    }

    /// <summary>Built-in HMI design guide provider tests (#51).</summary>
    public sealed class HmiDesignGuideTests
    {
        [Fact]
        public void GuideIdentityIsStable()
        {
            Assert.Equal("citech://guides/hmi-design", HmiDesignGuide.Uri);
            Assert.Equal("CitechMCP HMI Design Guide", HmiDesignGuide.Name);
            Assert.Equal("text/markdown", HmiDesignGuide.MimeType);
            Assert.True(HmiDesignGuide.IsGuideUri("citech://guides/hmi-design"));
            Assert.True(HmiDesignGuide.IsGuideUri("citech://guides/hmi-design "));
            Assert.False(HmiDesignGuide.IsGuideUri("citech://guides/other"));
            Assert.False(HmiDesignGuide.IsGuideUri("citech://projects/ProjA/hmi-guidelines"));
            Assert.False(HmiDesignGuide.IsGuideUri(null));
            Assert.False(HmiDesignGuide.IsGuideUri(""));
        }

        [Fact]
        public void EmbeddedGuideCarriesRequiredTokensAndMatchesRepoDoc()
        {
            // Issue #58: the old 194-line monolith became a thin router/index
            // (citech://guides/hmi-design -> docs/agents/guides/index.md);
            // the concrete tokens now live in the five focused guides and
            // are verified across the GuideCatalog union.
            string content;
            Assert.True(HmiDesignGuide.TryReadContent(out content));
            Assert.False(string.IsNullOrWhiteSpace(content));
            Assert.Equal(content, HmiDesignGuide.GetContent());
            Assert.Equal(content, GuideCatalog.GetContent(HmiDesignGuide.Uri));

            string[] indexRequired =
            {
                "ISA-101", "1920x1080", "1536x864",
                "citech://guides/scada-bootstrap", "citech://guides/hmi-layout-theme",
                "citech://guides/pid-graphics", "citech://guides/instrumentation-trends-alarms",
                "citech://guides/visual-qa", "hmi-guidelines.md", "override"
            };
            foreach (string token in indexRequired)
            {
                Assert.Contains(token, content);
            }

            string union = string.Join("\n", GuideCatalog.All.Select(g => g.GetContent()).ToArray());
            string[] required =
            {
                "#0F172A", "#1E293B", "#334155",
                "#F8FAFC", "#94A3B8", "#D4D8DC", "#E5E9EC", "#64748B",
                "#22C55E", "#06B6D4", "#F59E0B", "#DC2626", "#FACC15",
                "16px", "24px", "display_format", "Z-order",
                "preview_graphics_page(mode: \"full\")", "inspect_graphics_page",
                "$ref", "set_page_properties",
                "PGBUTTON.DBF", "fonts.DBF", "SA_Button", "###.#"
            };
            foreach (string token in required)
            {
                Assert.Contains(token, union);
            }

            string repoDoc = ReadRepoGuide();
            Assert.Equal(repoDoc, content);

            string pointer = ReadRepoPointer();
            Assert.Contains("docs/agents/guides/index.md", pointer);
        }

        private static string FindRepoFile(params string[] segments)
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = directory;
                foreach (string segment in segments)
                {
                    candidate = Path.Combine(candidate, segment);
                }

                if (File.Exists(candidate))
                {
                    return File.ReadAllText(candidate, Encoding.UTF8);
                }

                DirectoryInfo parent = Directory.GetParent(directory);
                directory = parent != null ? parent.FullName : null;
            }

            throw new Xunit.Sdk.XunitException(
                "docs/agents/guides/index.md not found above test output directory.");
        }

        private static string ReadRepoGuide()
        {
            return FindRepoFile("docs", "agents", "guides", "index.md");
        }

        private static string ReadRepoPointer()
        {
            return FindRepoFile("docs", "agents", "hmi-design-guide.md");
        }
    }
}
