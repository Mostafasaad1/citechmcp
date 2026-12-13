using System;
using System.Collections.Generic;
using System.IO;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Regression tests locking all 8 findings from the V3.1 final codebase review:
    /// 1. High #1: SafeReadClassOnSta &amp; display_value catch rethrow RPC session loss (0x800706BA/0x800706BE) so RunSta resets the dead RCW.
    /// 2. High #2: ApplyAnimationClearsOnSta enforces compatibility before clearing #46 categories (validation_failed, zero COM clear calls).
    /// 3. High #3: Line/Pipe classes read back TrueColor LineOnColorEx/LineOffColorEx when legacy palette returns -1.
    /// 4. Medium #4: ApplyStaticColorOnSta gates AttributeSetFill=true to SquareV3/CircleV2 (not Text/Button/Line).
    /// 5. Medium #5: Partial access updates merge omitted general fields from PropertiesAccessGeneralGetEx while explicit null clears to "".
    /// 6. Medium #6: Mixed place_genie + place_symbol_set batches run offline Symbol validation BEFORE ProbeGenieSchema (zero Builder calls).
    /// 7. Low #7: Genie objects never probe PropertiesFillColourGet or PropertiesFillLevelGetEx during EnumeratePageObjects.
    /// 8. Low #8: SymbolSetAnimation.TryParseBlock / ParseSymbols reject unknown keys.
    /// </summary>
    public sealed class V31ReviewFixesTests
    {
        private const int DispEException = unchecked((int)0x80020009);
        private const int RpcServerUnavailable = unchecked((int)0x800706BA);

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

        private void ScriptSetPropertiesBase(string objectClass)
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("AttributeClass", objectClass);
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", (short)11);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        private void ScriptSingleObjectPage(string objectClass, short an)
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
            _invoker.OnReturns("AttributeAN", an);
            _invoker.OnReturns("AttributeClass", objectClass);
        }

        // 1. High #1: RPC session loss in SafeReadClassOnSta propagates and resets the dead RCW.
        [Fact]
        public void RpcSessionLossInSafeReadClassOnSta_PropagatesAsInternalErrorAndResetsSession()
        {
            ScriptSetPropertiesBase("Text");
            _invoker.OnThrows("AttributeClass", RpcServerUnavailable);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(() =>
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            DisplayStates = new DisplayStatesProperties
                            {
                                ModeCode = 0,
                                Expressions = new List<string> { "Pump_Run" },
                                States = new List<DisplayStateEntry>
                                {
                                    new DisplayStateEntry { Index = 0, Text = "STOPPED" },
                                    new DisplayStateEntry { Index = 1, Text = "RUNNING" }
                                }
                            }
                        }
                    }));

                // Must surface as RPC session loss (InternalError), NOT ValidationFailed ("class '(unknown)'").
                Assert.Equal(ToolErrorCode.InternalError, ex.FailureCode);

                // Dead RCW was cleared: a subsequent VerifyActiveProject rebinds cleanly once Builder is healthy.
                _host.GraphicsBuilderRunning = true;
                _invoker.OnReturns("AttributeClass", "Text");
                Assert.True(bridge.VerifyActiveProject("qq"));
            }
        }

        // 1b. High #1: RPC session loss during legacy display_value Put propagates instead of turning into ValidationFailed.
        [Fact]
        public void RpcSessionLossInLegacyDisplayValuePut_PropagatesAsInternalErrorNotValidationFailed()
        {
            ScriptSetPropertiesBase("Text");
            _invoker.OnThrows("PropertiesDisplayValuePut", RpcServerUnavailable);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(() =>
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            Properties = new Dictionary<string, object>
                            {
                                { "display_value", "Tank_Level" },
                                { "display_value_type", "numeric" }
                            }
                        }
                    }));

                Assert.Equal(ToolErrorCode.InternalError, ex.FailureCode);
            }
        }

        // 2. High #2: Clearing display_states on SquareV3 fails validation_failed with zero COM clear calls.
        [Fact]
        public void ClearingDisplayStatesOnNonText_FailsValidationFailedWithZeroClearCalls()
        {
            ScriptSetPropertiesBase("SquareV3");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(() =>
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            ClearedProperties = new[] { GraphicsAnimationCompatibility.CategoryDisplayStates }
                        }
                    }));

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PropertiesDisplayValueTextGet"));
                Assert.Equal(0, _invoker.CallCount("PropertiesDisplayValueTextPut"));
                Assert.Equal(0, _invoker.CallCount("PropertiesDisplayValuePut"));
            }
        }

        // 2b. High #2: Clearing fill_level on Text fails validation_failed with zero FillLevel clear calls.
        [Fact]
        public void ClearingFillLevelOnText_FailsValidationFailedWithZeroClearCalls()
        {
            ScriptSetPropertiesBase("Text");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(() =>
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            ClearedProperties = new[] { GraphicsAnimationCompatibility.CategoryFillLevel }
                        }
                    }));

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, _invoker.CallCount("PropertiesFillLevelPutEx"));
            }
        }

        // 3. High #3: Pipe and Line objects read back TrueColor LineOnColorEx/LineOffColorEx when legacy palette is -1.
        [Theory]
        [InlineData("Line")]
        [InlineData("Pipe")]
        public void EnumerateLineOrPipe_ReadsBackTrueColorLineExWhenLegacyPaletteIsMinusOne(string objectClass)
        {
            ScriptSingleObjectPage(objectClass, 21);
            _invoker.OnReturns("AttributeLineColour", (short)-1);
            _invoker.OnReturns("AttributeLineOnColourEx", 0x00FF8000);
            _invoker.OnReturns("AttributeLineOffColourEx", 0x00FF8000);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Equal(0x00FF8000, obj.LineOnColorEx);
                Assert.Equal(0x00FF8000, obj.LineOffColorEx);
                Assert.NotNull(obj.LineColorValue);
                Assert.Equal("#FF8000", obj.LineColorValue.Hex);
                Assert.False(obj.LineColorValue.IsFlashing);
            }
        }

        // 4. Medium #4: TrueColor fill_color puts AttributeSetFill=true only on SquareV3/CircleV2, never on Text/Line/Button.
        [Theory]
        [InlineData("Text", false)]
        [InlineData("Button", false)]
        [InlineData("Line", false)]
        [InlineData("SquareV3", true)]
        [InlineData("CircleV2", true)]
        public void StaticTrueColorFill_GatesAttributeSetFillToSquareAndCircle(string objectClass, bool expectSetFill)
        {
            ScriptSetPropertiesBase(objectClass);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorValue = GraphicsColorValue.FromHex("#112233")
                    }
                });

                bool sawSetFill = _invoker.PropertyPuts.Exists(
                    put => (string)put[0] == "AttributeSetFill" && object.Equals(put[1], true));
                Assert.Equal(expectSetFill, sawSetFill);
            }
        }

        // 5. Medium #5: Partial access update merges omitted general fields from GetEx while explicit null clears to "".
        [Fact]
        public void PartialAccessUpdate_PreservesOmittedGeneralFieldsAndClearsExplicitNull()
        {
            ScriptSetPropertiesBase("SquareV3");
            _invoker.On("PropertiesAccessGeneralGetEx", delegate
            {
                return new ComInvocationResult(null, new object[] { "Pump1", "Existing desc", "Old tip", "2", "4", "LogDev1" });
            });
            object[] capturedPut = null;
            _invoker.On("PropertiesAccessGeneralPutEx", delegate(object[] args)
            {
                capturedPut = args;
                return new ComInvocationResult(null, null);
            });

            AccessSpec spec;
            string error;
            Assert.True(TransformTouchAccessParser.TryParseAccess(
                new Dictionary<string, object>
                {
                    { "tooltip", "Main pump" },
                    { "description", null }
                },
                out spec,
                out error));

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        Access = spec
                    }
                });

                Assert.NotNull(capturedPut);
                Assert.Equal("Pump1", capturedPut[0]);     // omitted -> preserved from GetEx
                Assert.Equal("", capturedPut[1]);          // explicit null -> cleared to ""
                Assert.Equal("Main pump", capturedPut[2]); // supplied -> updated
                Assert.Equal("2", capturedPut[3]);         // omitted -> preserved
                Assert.Equal("4", capturedPut[4]);         // omitted -> preserved
                Assert.Equal("LogDev1", capturedPut[5]);   // omitted -> preserved
            }
        }

        // 6. Medium #6: Mixed place_genie + place_symbol_set (missing symbol) fails offline with zero Builder calls.
        [Fact]
        public void MixedPlaceGenieAndInvalidPlaceSymbolSet_FailsOfflineBeforeProbingGenieSchema()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "CitechMcpV31Rev6-" + Guid.NewGuid().ToString("N"));
            try
            {
                string userRoot = Path.Combine(tempRoot, "User");
                string projDir = Path.Combine(userRoot, "MainProj");
                Directory.CreateDirectory(projDir);
                File.WriteAllBytes(Path.Combine(projDir, "Home.ctg"), new byte[] { 1, 2, 3 });

                var host = new FakeCitectHostEnvironment
                {
                    CitectHome = Path.Combine(tempRoot, "Install"),
                    UserRoot = userRoot
                };
                host.Projects["MainProj"] = projDir;

                var bridge = new FakeGraphicsBuilderBridge();
                var registry = new ToolRegistry();
                registry.Register(MutateGraphicsPageTool.CreateDefinition());
                var context = new ToolContext(host, bridge, null)
                {
                    LocksDirectoryOverride = Path.Combine(tempRoot, "locks"),
                    BackupsDirectoryOverride = Path.Combine(tempRoot, "backups")
                };

                ToolResult result = registry.Dispatch(
                    MutateGraphicsPageTool.ToolName,
                    new Dictionary<string, object>
                    {
                        { "project_name", "MainProj" },
                        { "page_name", "Home" },
                        {
                            "operations", new List<object>
                            {
                                new Dictionary<string, object>
                                {
                                    { "kind", "place_genie" },
                                    { "library_name", "VALVES" },
                                    { "genie_name", "valve1" },
                                    { "x", 10 },
                                    { "y", 20 },
                                    { "substitutions", new Dictionary<string, object> { { "Tag", "V1" } } }
                                },
                                new Dictionary<string, object>
                                {
                                    { "kind", "place_symbol_set" },
                                    { "x", 50 },
                                    { "y", 60 },
                                    { "mode", "on_off" },
                                    { "expressions", new List<object> { "Pump_Run" } },
                                    {
                                        "symbols", new List<object>
                                        {
                                            new Dictionary<string, object>
                                            {
                                                { "state_index", 0 },
                                                { "library_name", "no_such_lib" },
                                                { "symbol_name", "no_such_sym" }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    },
                    context);

                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Assert.Equal(0, bridge.ProbeCallCount);
                Assert.Equal(0, bridge.BatchCallCount);
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        }

        // 7. Low #7: Genie objects never probe PropertiesFillColourGet or PropertiesFillLevelGetEx during inspection.
        [Fact]
        public void EnumerateGenie_NeverProbesFillColorAnimationOrFillLevel()
        {
            ScriptSingleObjectPage("Genie", 10);
            _invoker.On("LibraryObjectName", delegate
            {
                return new ComInvocationResult(null, new object[] { null, "BOILER", "Smoke", (short)1 });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Equal("Genie", obj.ObjectType);
                Assert.Equal(0, _invoker.CallCount("PropertiesFillColourGet"));
                Assert.Equal(0, _invoker.CallCount("PropertiesFillLevelGetEx"));
                Assert.Null(obj.FillColorAnimation);
                Assert.Null(obj.FillLevel);
            }
        }

        // 8. Low #8: SymbolSetAnimation.TryParseBlock and ParseSymbols reject unknown keys.
        [Fact]
        public void SymbolSetTryParseBlock_RejectsUnknownBlockAndFrameKeys()
        {
            var blockIssues = new List<SymbolSetValidationIssue>();
            SymbolSetBinding binding;
            bool okBlock = SymbolSetAnimation.TryParseBlock(
                new Dictionary<string, object>
                {
                    { "mode", "on_off" },
                    { "expressions", new List<object> { "Pump_Run" } },
                    {
                        "symbols", new List<object>
                        {
                            new Dictionary<string, object>
                            {
                                { "state_index", 0 },
                                { "library_name", "pumps" },
                                { "symbol_name", "pump_off" }
                            }
                        }
                    },
                    { "typo_field", 123 }
                },
                "properties.symbol_set",
                out binding,
                blockIssues);

            Assert.False(okBlock);
            Assert.Contains(blockIssues, i => i.Message.Contains("typo_field"));

            var frameIssues = new List<SymbolSetValidationIssue>();
            bool okFrame = SymbolSetAnimation.TryParseBlock(
                new Dictionary<string, object>
                {
                    { "mode", "on_off" },
                    { "expressions", new List<object> { "Pump_Run" } },
                    {
                        "symbols", new List<object>
                        {
                            new Dictionary<string, object>
                            {
                                { "state_index", 0 },
                                { "library_name", "pumps" },
                                { "symbol_name", "pump_off" },
                                { "extra_frame_key", true }
                            }
                        }
                    }
                },
                "properties.symbol_set",
                out binding,
                frameIssues);

            Assert.False(okFrame);
            Assert.Contains(frameIssues, i => i.Message.Contains("extra_frame_key"));
        }
    }
}
