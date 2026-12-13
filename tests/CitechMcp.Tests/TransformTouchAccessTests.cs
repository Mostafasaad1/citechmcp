using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #47: transformations (movement/scaling/rotation), interactive
    /// sliders, multi-action touch (down/up/repeat) with legacy touch_cicode
    /// compatibility, and access metadata — parser, mutation dispatch,
    /// bridge COM mapping, and inspect read-back. Offline only: fake COM
    /// invoker + fake bridge, temp project directories.
    /// </summary>
    public sealed class TransformTouchAccessTests : IDisposable
    {
        private const int DispEException = unchecked((int)0x80020009);
        private const string MainProject = "MainProj";

        private readonly string _root;
        private readonly string _projectDir;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public TransformTouchAccessTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpTransformTouchAccessTests-" + Guid.NewGuid().ToString("N"));
            _projectDir = Path.Combine(_root, "User", MainProject);
            Directory.CreateDirectory(_projectDir);
            File.WriteAllBytes(Path.Combine(_projectDir, "Home.ctg"), new byte[] { 1, 2, 3, 4, 5 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = Path.Combine(_root, "User"),
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = _projectDir;

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(MutateGraphicsPageTool.CreateDefinition());
            _registry.Register(InspectGraphicsPageTool.CreateDefinition());
            _context = new ToolContext(_host, _bridge, null)
            {
                LocksDirectoryOverride = Path.Combine(_root, "locks"),
                BackupsDirectoryOverride = Path.Combine(_root, "backups")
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
                // Best-effort test cleanup only.
            }
        }

        private static Dictionary<string, object> Obj(params object[] keysAndValues)
        {
            var dict = new Dictionary<string, object>();
            for (int i = 0; i < keysAndValues.Length; i += 2)
            {
                dict[(string)keysAndValues[i]] = keysAndValues[i + 1];
            }

            return dict;
        }

        private ToolResult Mutate(Dictionary<string, object> properties)
        {
            var op = Obj("kind", "set_properties", "an", 11, "properties", properties);
            var args = new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" },
                { "operations", new List<object> { op } }
            };
            return _registry.Dispatch("mutate_graphics_page", args, _context);
        }

        private static Dictionary<string, object> Data(ToolResult result)
        {
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            return (Dictionary<string, object>)result.Data;
        }

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok);
            return result.Error.Code.ToWireString();
        }

        // --------------------------------------------------------------
        // Locked codes (ADR-0020 §1)
        // --------------------------------------------------------------

        [Fact]
        public void LockedTransformationAndTouchActionCodes()
        {
            Assert.Equal(0, TransformationActions.MovementHorizontal);
            Assert.Equal(1, TransformationActions.MovementVertical);
            Assert.Equal(2, TransformationActions.MovementRotational);
            Assert.Equal(3, TransformationActions.ScalingHorizontal);
            Assert.Equal(4, TransformationActions.ScalingVertical);
            Assert.Equal(5, TransformationActions.SliderHorizontal);
            Assert.Equal(6, TransformationActions.SliderVertical);
            Assert.Equal(7, TransformationActions.SliderRotational);
            Assert.Equal(0, TouchActions.Up);
            Assert.Equal(1, TouchActions.Down);
            Assert.Equal(2, TouchActions.Repeat);
            Assert.Equal(0, AccessDisableStyles.Embossed);
            Assert.Equal(1, AccessDisableStyles.Grayed);
            Assert.Equal(2, AccessDisableStyles.Hidden);
            int code;
            Assert.True(AccessDisableStyles.TryParseStyle("grayed", out code));
            Assert.Equal(1, code);
            Assert.False(AccessDisableStyles.TryParseStyle("blink", out code));
        }

        // --------------------------------------------------------------
        // Parser tests
        // --------------------------------------------------------------

        [Fact]
        public void ParserMovementValidAndAxisNullClears()
        {
            MovementAnimationSpec spec;
            string error;
            Assert.True(TransformTouchAccessParser.TryParseMovement(
                Obj("horizontal", Obj("expression", "MoveX", "range_enabled", true, "range_min", 1.5, "range_max", 9.5, "offset_min", -5, "offset_max", 5),
                    "vertical", null),
                out spec, out error));
            Assert.NotNull(spec.Horizontal);
            Assert.Equal("MoveX", spec.Horizontal.Expression);
            Assert.Equal(true, spec.Horizontal.RangeEnabled);
            Assert.Equal(1.5, spec.Horizontal.RangeMin);
            Assert.Equal(-5, spec.Horizontal.OffsetMin);
            Assert.Null(spec.Vertical);
            Assert.True(spec.VerticalCleared);
        }

        [Fact]
        public void ParserRejectsMovementEmptyUnknownCentreAndBadOffsets()
        {
            MovementAnimationSpec spec;
            string error;
            Assert.False(TransformTouchAccessParser.TryParseMovement(Obj(), out spec, out error));
            Assert.False(TransformTouchAccessParser.TryParseMovement(
                Obj("diagonal", Obj("expression", "X")), out spec, out error));
            Assert.False(TransformTouchAccessParser.TryParseMovement(
                Obj("horizontal", Obj("expression", "X", "custom_centre", true)), out spec, out error));
            Assert.False(TransformTouchAccessParser.TryParseMovement(
                Obj("horizontal", Obj("expression", "X", "offset_min", 32768)), out spec, out error));
            Assert.Contains("offset_min", error);
            Assert.False(TransformTouchAccessParser.TryParseMovement(
                Obj("horizontal", Obj("expression", "X", "offset_max", -32769)), out spec, out error));
            Assert.False(TransformTouchAccessParser.TryParseMovement(
                Obj("horizontal", Obj("expression", "  ")), out spec, out error));
            Assert.False(TransformTouchAccessParser.TryParseMovement(
                Obj("horizontal", Obj("range_min", 1.0)), out spec, out error));
        }

        [Fact]
        public void ParserScalingAndRotationAcceptCentreFields()
        {
            ScalingAnimationSpec scaling;
            string error;
            Assert.True(TransformTouchAccessParser.TryParseScaling(
                Obj("horizontal", Obj("expression", "ScaleX", "custom_centre", true, "centre_offset_right", 12, "centre_offset_down", -3)),
                out scaling, out error));
            Assert.Equal(12, scaling.Horizontal.CentreOffsetRight);
            Assert.Equal(-3, scaling.Horizontal.CentreOffsetDown);

            TransformationAxisSpec rotation;
            Assert.True(TransformTouchAccessParser.TryParseRotation(
                Obj("expression", "RotAngle", "range_enabled", false, "centre_offset_right", 32767),
                out rotation, out error));
            Assert.Equal("RotAngle", rotation.Expression);
            Assert.Equal(32767, rotation.CentreOffsetRight);
            Assert.False(TransformTouchAccessParser.TryParseRotation(
                Obj("expression", ""), out rotation, out error));
        }

        [Fact]
        public void ParserSliderUsesContinuousUpdateAndRotationalCentre()
        {
            SliderAnimationSpec slider;
            string error;
            Assert.True(TransformTouchAccessParser.TryParseSlider(
                Obj("horizontal", Obj("expression", "SlideX", "continuous_update", true, "offset_min", 0, "offset_max", 100),
                    "rotational", Obj("expression", "SlideR", "custom_centre", true, "centre_offset_down", 7)),
                out slider, out error));
            Assert.Equal(true, slider.Horizontal.ContinuousUpdate);
            Assert.Equal(7, slider.Rotational.CentreOffsetDown);
            Assert.False(TransformTouchAccessParser.TryParseSlider(
                Obj("horizontal", Obj("expression", "X", "range_enabled", true)), out slider, out error));
            Assert.False(TransformTouchAccessParser.TryParseSlider(
                Obj("vertical", Obj("expression", "X", "centre_offset_right", 1)), out slider, out error));
            Assert.False(TransformTouchAccessParser.TryParseSlider(Obj(), out slider, out error));
        }

        [Fact]
        public void ParserTouchValidClearsAndRepeatRateRange()
        {
            MultiTouchSpec touch;
            string error;
            Assert.True(TransformTouchAccessParser.TryParseTouch(
                Obj("down", Obj("expression", "DownExpr", "log_message", "pressed"),
                    "up", Obj("expression", "UpExpr"),
                    "repeat", null),
                out touch, out error));
            Assert.Equal("DownExpr", touch.Down.Expression);
            Assert.Equal("pressed", touch.Down.LogMessage);
            Assert.Equal(1000, touch.Down.EffectiveRepeatRate);
            Assert.Equal("UpExpr", touch.Up.Expression);
            Assert.True(touch.RepeatCleared);
            Assert.False(TransformTouchAccessParser.TryParseTouch(
                Obj("down", Obj("expression", "X", "repeat_rate", 0)), out touch, out error));
            Assert.False(TransformTouchAccessParser.TryParseTouch(
                Obj("down", Obj("expression", "X", "repeat_rate", 32001)), out touch, out error));
            Assert.False(TransformTouchAccessParser.TryParseTouch(Obj(), out touch, out error));
            Assert.False(TransformTouchAccessParser.TryParseTouch(
                Obj("sideways", Obj("expression", "X")), out touch, out error));
        }

        [Fact]
        public void ParserAccessGeneralDisableAndClears()
        {
            AccessSpec access;
            string error;
            Assert.True(TransformTouchAccessParser.TryParseAccess(
                Obj("name", "Pump01", "area", 6, "privilege", "Operator", "tooltip", "Main pump",
                    "disable", Obj("expression", "Locked", "insufficient_privilege", true, "style", "grayed")),
                out access, out error));
            Assert.Equal("Pump01", access.Name);
            Assert.Equal("6", access.Area);
            Assert.Equal("Operator", access.Privilege);
            Assert.True(access.HasGeneralFields);
            Assert.NotNull(access.Disable);
            Assert.Equal("grayed", access.Disable.Style);
            Assert.True(access.HasDisable);

            Assert.True(TransformTouchAccessParser.TryParseAccess(
                Obj("disable", null), out access, out error));
            Assert.False(access.HasGeneralFields);
            Assert.True(access.DisableCleared);

            Assert.False(TransformTouchAccessParser.TryParseAccess(
                Obj("disable", Obj("expression", "X", "style", "blink")), out access, out error));
            Assert.False(TransformTouchAccessParser.TryParseAccess(
                Obj("unknown_field", "x"), out access, out error));
            Assert.False(TransformTouchAccessParser.TryParseAccess(Obj(), out access, out error));
        }

        // --------------------------------------------------------------
        // Mutation service dispatch
        // --------------------------------------------------------------

        [Fact]
        public void MutateTransformationsAreAppliedAsTypedDtos()
        {
            ToolResult result = Mutate(Obj(
                "movement", Obj("horizontal", Obj("expression", "MoveX", "offset_min", -10)),
                "scaling", Obj("vertical", Obj("expression", "ScaleY", "centre_offset_down", 4)),
                "rotation", Obj("expression", "RotAngle"),
                "slider", Obj("rotational", Obj("expression", "SlideR", "continuous_update", true))));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.Movement);
            Assert.Equal("MoveX", applied.Movement.Horizontal.Expression);
            Assert.NotNull(applied.Scaling);
            Assert.Equal(4, applied.Scaling.Vertical.CentreOffsetDown);
            Assert.NotNull(applied.Rotation);
            Assert.Equal("RotAngle", applied.Rotation.Expression);
            Assert.NotNull(applied.Slider);
            Assert.Equal(true, applied.Slider.Rotational.ContinuousUpdate);
        }

        [Fact]
        public void MutateTouchAndAccessAreAppliedAsTypedDtos()
        {
            ToolResult result = Mutate(Obj(
                "touch", Obj("down", Obj("expression", "DownExpr"), "repeat", Obj("expression", "RepExpr", "repeat_rate", 250)),
                "access", Obj("name", "Pump01", "disable", Obj("expression", "Locked", "style", "hidden"))));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.Touch);
            Assert.Equal("DownExpr", applied.Touch.Down.Expression);
            Assert.Equal(250, applied.Touch.Repeat.RepeatRate);
            Assert.NotNull(applied.Access);
            Assert.Equal("Pump01", applied.Access.Name);
            Assert.Equal("hidden", applied.Access.Disable.Style);
        }

        [Fact]
        public void MutateTouchCicodeAndTouchAreMutuallyExclusiveWithZeroBridgeCalls()
        {
            ToolResult result = Mutate(Obj(
                "touch_cicode", "LegacyExpr",
                "touch", Obj("down", Obj("expression", "DownExpr"))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.AppliedMutations);
        }

        [Fact]
        public void MutateTouchCicodeAndNullTouchAreMutuallyExclusive()
        {
            ToolResult result = Mutate(Obj("touch_cicode", "LegacyExpr", "touch", null));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void MutateLegacyTouchCicodeAloneStillWorks()
        {
            ToolResult result = Mutate(Obj("touch_cicode", "LegacyExpr"));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("LegacyExpr", applied.Properties["touch_cicode"]);
            Assert.Null(applied.Touch);
        }

        [Fact]
        public void MutateInvalidOffsetFailsPreValidationWithZeroBridgeCalls()
        {
            ToolResult result = Mutate(Obj(
                "movement", Obj("horizontal", Obj("expression", "MoveX", "offset_min", 40000))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.AppliedMutations);
        }

        [Fact]
        public void MutateUnresolvedSliderExpressionEmitsNonBlockingWarning()
        {
            ToolResult result = Mutate(Obj(
                "slider", Obj("horizontal", Obj("expression", "GhostTag"))));

            Dictionary<string, object> data = Data(result);
            var warnings = data["warnings"] as System.Collections.IEnumerable;
            Assert.NotNull(warnings);
            bool found = false;
            foreach (object warning in warnings)
            {
                var row = warning as Dictionary<string, object>;
                if (row != null && row.ContainsKey("field") && row.ContainsKey("reference")
                    && string.Equals(Convert.ToString(row["reference"]), "GhostTag", StringComparison.Ordinal)
                    && string.Equals(Convert.ToString(row["field"]), "slider.horizontal", StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                }
            }

            Assert.True(found, "expected an unresolved_reference warning for slider.horizontal/GhostTag");
        }

        // --------------------------------------------------------------
        // Bridge write mapping (fake COM)
        // --------------------------------------------------------------

        private sealed class BridgeHarness : IDisposable
        {
            public readonly FakeComInvoker Invoker = new FakeComInvoker();
            public readonly List<object[]> TransformationPuts = new List<object[]>();
            public readonly List<object[]> TouchPuts = new List<object[]>();
            public readonly List<object[]> AccessPuts = new List<object[]>();
            public readonly GraphicsBuilderBridge Bridge;

            public BridgeHarness()
            {
                Invoker.OnReturns("ProjectSelected", "qq");
                Invoker.OnReturns("PageName", "Home");
                Invoker.OnReturns("PageSelectObject", null);
                Invoker.OnReturns("AttributeClass", "SquareV3");
                Invoker.OnReturns("PageSave", null);
                Invoker.OnReturns("PageSelectFirstObjectEx", null);
                Invoker.OnReturns("AttributeAN", (short)11);
                Invoker.OnThrows("PageSelectNextObjectEx", DispEException);
                Invoker.On("PropertiesTransformationPut", delegate(object[] args)
                {
                    TransformationPuts.Add(args);
                    return new ComInvocationResult(null, null);
                });
                Invoker.On("PropertiesInputTouchPut", delegate(object[] args)
                {
                    TouchPuts.Add(args);
                    return new ComInvocationResult(null, null);
                });
                Invoker.On("PropertiesAccessGeneralPutEx", delegate(object[] args)
                {
                    AccessPuts.Add(new object[] { "PropertiesAccessGeneralPutEx" }.Concat(args).ToArray());
                    return new ComInvocationResult(null, null);
                });
                Invoker.On("PropertiesAccessGeneralPut", delegate(object[] args)
                {
                    AccessPuts.Add(new object[] { "PropertiesAccessGeneralPut" }.Concat(args).ToArray());
                    return new ComInvocationResult(null, null);
                });
                Invoker.On("PropertiesAccessDisablePut", delegate(object[] args)
                {
                    AccessPuts.Add(new object[] { "PropertiesAccessDisablePut" }.Concat(args).ToArray());
                    return new ComInvocationResult(null, null);
                });
                Bridge = new GraphicsBuilderBridge(
                    new FakeCitectHostEnvironment(), null, Invoker, new StaComQueue(), null,
                    delegate { return null; }, null, null, null, null, null, null, TimeSpan.Zero);
            }

            public void Dispose()
            {
                Bridge.Dispose();
            }
        }

        private static GraphicsPageMutation SetProps()
        {
            return new GraphicsPageMutation { Operation = "set_properties", AnimationNumber = 11 };
        }

        [Fact]
        public void BridgeTransformationPutsUseLockedActionCodesAndNeverCentreExpress()
        {
            using (var harness = new BridgeHarness())
            {
                GraphicsPageMutation mutation = SetProps();
                mutation.Movement = new MovementAnimationSpec
                {
                    Horizontal = new TransformationAxisSpec
                    {
                        Expression = "MoveX", RangeEnabled = true, RangeMin = 1.5, RangeMax = 9.5,
                        OffsetMin = -5, OffsetMax = 5
                    }
                };
                mutation.Scaling = new ScalingAnimationSpec
                {
                    Vertical = new TransformationAxisSpec
                    {
                        Expression = "ScaleY", CustomCentre = true, CentreOffsetRight = 0, CentreOffsetDown = 4
                    }
                };
                mutation.Rotation = new TransformationAxisSpec { Expression = "RotAngle", CentreOffsetRight = 10, CentreOffsetDown = -3 };
                mutation.Slider = new SliderAnimationSpec
                {
                    Rotational = new TransformationAxisSpec { Expression = "SlideR", ContinuousUpdate = true, CentreOffsetDown = 7 }
                };

                harness.Bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.Equal(4, harness.TransformationPuts.Count);
                object[] move = harness.TransformationPuts[0];
                Assert.Equal((short)0, move[0]);
                Assert.Equal("MoveX", move[1]);
                Assert.Equal(true, move[2]);
                Assert.Equal(1.5, move[3]);
                Assert.Equal(9.5, move[4]);
                Assert.Equal((short)-5, move[5]);
                Assert.Equal((short)5, move[6]);

                object[] scale = harness.TransformationPuts[1];
                Assert.Equal((short)4, scale[0]);
                Assert.Equal(true, scale[7]);
                Assert.Equal((short)4, scale[9]);

                object[] rot = harness.TransformationPuts[2];
                Assert.Equal((short)2, rot[0]);
                Assert.Equal((short)10, rot[8]);
                Assert.Equal((short)-3, rot[9]);

                object[] slide = harness.TransformationPuts[3];
                Assert.Equal((short)7, slide[0]);
                Assert.Equal(true, slide[2]);
                Assert.Equal((short)7, slide[9]);

                Assert.Equal(0, harness.Invoker.CallCount("PropertiesTransCentreOffsetExpressPut"));
            }
        }

        [Fact]
        public void BridgeClearsUseSpikeLockedEmptyExpressionSequences()
        {
            using (var harness = new BridgeHarness())
            {
                GraphicsPageMutation mutation = SetProps();
                mutation.ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "movement", "touch", "access"
                };

                harness.Bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.Equal(2, harness.TransformationPuts.Count);
                Assert.Equal((short)0, harness.TransformationPuts[0][0]);
                Assert.Equal("", harness.TransformationPuts[0][1]);
                Assert.Equal(false, harness.TransformationPuts[0][2]);
                Assert.Equal(0.0, harness.TransformationPuts[0][3]);
                Assert.Equal((short)1, harness.TransformationPuts[1][0]);

                Assert.Equal(3, harness.TouchPuts.Count);
                Assert.Equal((short)0, harness.TouchPuts[0][0]);
                Assert.Equal((short)1, harness.TouchPuts[1][0]);
                Assert.Equal((short)2, harness.TouchPuts[2][0]);
                Assert.Equal("", harness.TouchPuts[0][1]);
                Assert.Equal("", harness.TouchPuts[0][2]);
                Assert.Equal((short)1000, harness.TouchPuts[0][3]);

                Assert.Contains(harness.AccessPuts, p => (string)p[0] == "PropertiesAccessGeneralPut"
                    && (string)p[1] == "" && (string)p[2] == "" && (string)p[3] == ""
                    && (short)p[4] == 0 && (short)p[5] == 0 && (string)p[6] == "");
                Assert.Contains(harness.AccessPuts, p => (string)p[0] == "PropertiesAccessDisablePut"
                    && (string)p[1] == "" && (bool)p[2] == false && (short)p[3] == 0);
                Assert.Equal(0, harness.Invoker.CallCount("PropertiesAccessGeneralPutEx"));
            }
        }

        [Fact]
        public void BridgeMultiTouchPutsDownUpRepeatWithRates()
        {
            using (var harness = new BridgeHarness())
            {
                GraphicsPageMutation mutation = SetProps();
                mutation.Touch = new MultiTouchSpec
                {
                    Down = new TouchActionSpec { Expression = "DownExpr", LogMessage = "pressed" },
                    Up = new TouchActionSpec { Expression = "UpExpr", RepeatRate = 250 },
                    RepeatCleared = true
                };

                harness.Bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.Equal(3, harness.TouchPuts.Count);
                Assert.Equal((short)1, harness.TouchPuts[0][0]);
                Assert.Equal("pressed", harness.TouchPuts[0][2]);
                Assert.Equal((short)1000, harness.TouchPuts[0][3]);
                Assert.Equal((short)0, harness.TouchPuts[1][0]);
                Assert.Equal((short)250, harness.TouchPuts[1][3]);
                Assert.Equal((short)2, harness.TouchPuts[2][0]);
                Assert.Equal("", harness.TouchPuts[2][1]);
            }
        }

        [Fact]
        public void BridgeLegacyTouchCicodeBagStillPutsDownAction()
        {
            using (var harness = new BridgeHarness())
            {
                GraphicsPageMutation mutation = SetProps();
                mutation.Properties = new Dictionary<string, object> { { "touch_cicode", "LegacyExpr" } };

                harness.Bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.Single(harness.TouchPuts);
                Assert.Equal((short)1, harness.TouchPuts[0][0]);
                Assert.Equal("LegacyExpr", harness.TouchPuts[0][1]);
                Assert.Equal((short)1000, harness.TouchPuts[0][3]);
            }
        }

        [Fact]
        public void BridgeAccessPartialUpdatesCallOnlySuppliedLanes()
        {
            using (var harness = new BridgeHarness())
            {
                GraphicsPageMutation mutation = SetProps();
                mutation.Access = new AccessSpec { Name = "Pump01", Area = "6" };

                harness.Bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.Single(harness.AccessPuts);
                object[] put = harness.AccessPuts[0];
                Assert.Equal("PropertiesAccessGeneralPutEx", put[0]);
                Assert.Equal("Pump01", put[1]);
                Assert.Equal("", put[2]);
                Assert.Equal("6", put[4]);
                Assert.Equal(0, harness.Invoker.CallCount("PropertiesAccessDisablePut"));
            }

            using (var harness = new BridgeHarness())
            {
                GraphicsPageMutation mutation = SetProps();
                mutation.Access = new AccessSpec
                {
                    Disable = new AccessDisableSpec { Expression = "Locked", InsufficientPrivilege = true, Style = "grayed" }
                };

                harness.Bridge.ApplyMutationBatch("qq", "Home", new[] { mutation });

                Assert.Single(harness.AccessPuts);
                object[] put = harness.AccessPuts[0];
                Assert.Equal("PropertiesAccessDisablePut", put[0]);
                Assert.Equal("Locked", put[1]);
                Assert.Equal(true, put[2]);
                Assert.Equal((short)1, put[3]);
                Assert.Equal(0, harness.Invoker.CallCount("PropertiesAccessGeneralPutEx"));
            }
        }

        // --------------------------------------------------------------
        // Bridge inspect read-back (fake COM)
        // --------------------------------------------------------------

        private static void ScriptSingleObject(FakeComInvoker invoker, string objectClass)
        {
            invoker.OnReturns("ProjectSelected", "qq");
            invoker.OnReturns("PageName", "Home");
            invoker.OnReturns("PageSelectFirstObjectEx", null);
            invoker.OnReturns("AttributeAN", (short)11);
            invoker.OnReturns("AttributeClass", objectClass);
            invoker.OnThrows("PageSelectNextObjectEx", DispEException);
            invoker.OnReturns("AttributeX", (short)10);
            invoker.OnReturns("AttributeY", (short)20);
            invoker.OnReturns("AttributeExtentX", (short)110);
            invoker.OnReturns("AttributeExtentY", (short)70);
        }

        private static ComInvocationResult TransformationOuts(object[] args)
        {
            short action = (short)args[0];
            object[] outs = new object[] { null, "", false, 0.0, 0.0, (short)0, (short)0, false, (short)0, (short)0 };
            if (action == 0) outs = new object[] { null, "MoveX", true, 1.5, 9.5, (short)-5, (short)5, false, (short)0, (short)0 };
            else if (action == 2) outs = new object[] { null, "RotAngle", false, 0.0, 0.0, (short)0, (short)0, true, (short)10, (short)-3 };
            else if (action == 5) outs = new object[] { null, "SlideX", true, 0.0, 0.0, (short)0, (short)100, false, (short)0, (short)0 };
            return new ComInvocationResult(null, outs);
        }

        [Fact]
        public void BridgeInspectReadsTransformationsTouchAndAccess()
        {
            var invoker = new FakeComInvoker();
            ScriptSingleObject(invoker, "SquareV3");
            invoker.On("PropertiesTransformationGet", delegate(object[] args) { return TransformationOuts(args); });
            invoker.On("PropertiesInputTouchGet", delegate(object[] args)
            {
                short action = (short)args[0];
                if (action == 1) return new ComInvocationResult(null, new object[] { null, "DownExpr", "pressed", (short)0 });
                if (action == 0) return new ComInvocationResult(null, new object[] { null, "UpExpr", "", (short)0 });
                return new ComInvocationResult(null, new object[] { null, "", "", (short)0 });
            });
            invoker.On("PropertiesAccessGeneralGetEx", delegate
            {
                return new ComInvocationResult(null, new object[] { "Pump01", "desc", "tip", "6", "2", "logdev" });
            });
            invoker.On("PropertiesAccessDisableGet", delegate
            {
                return new ComInvocationResult(null, new object[] { "Locked", true, (short)2 });
            });

            using (var bridge = new GraphicsBuilderBridge(
                new FakeCitectHostEnvironment(), null, invoker, new StaComQueue(), null,
                delegate { return null; }, null, null, null, null, null, null, TimeSpan.Zero))
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.NotNull(obj.Movement);
                Assert.Equal("MoveX", obj.Movement.Horizontal.Expression);
                Assert.Equal(true, obj.Movement.Horizontal.RangeEnabled);
                Assert.Equal(1.5, obj.Movement.Horizontal.RangeMin);
                Assert.Null(obj.Movement.Vertical);
                Assert.Null(obj.Scaling);
                Assert.NotNull(obj.Rotation);
                Assert.Equal("RotAngle", obj.Rotation.Expression);
                Assert.Equal(10, obj.Rotation.CentreOffsetRight);
                Assert.NotNull(obj.Slider);
                Assert.Equal("SlideX", obj.Slider.Horizontal.Expression);
                Assert.Equal(true, obj.Slider.Horizontal.ContinuousUpdate);

                Assert.NotNull(obj.Touch);
                Assert.Equal(1, obj.Touch.Action);
                Assert.Equal("DownExpr", obj.Touch.Expression);
                Assert.NotNull(obj.TouchActions);
                Assert.Equal("DownExpr", obj.TouchActions.Down.Expression);
                Assert.Equal("UpExpr", obj.TouchActions.Up.Expression);
                Assert.Null(obj.TouchActions.Repeat);

                Assert.NotNull(obj.Access);
                Assert.Equal("Pump01", obj.Access.Name);
                Assert.Equal("6", obj.Access.Area);
                Assert.NotNull(obj.Access.Disable);
                Assert.Equal("Locked", obj.Access.Disable.Expression);
                Assert.Equal(true, obj.Access.Disable.InsufficientPrivilege);
                Assert.Equal("hidden", obj.Access.Disable.Style);
            }
        }

        [Fact]
        public void BridgeInspectEmptyAccessAndUnsupportedTransformationsStayNull()
        {
            var invoker = new FakeComInvoker();
            ScriptSingleObject(invoker, "SquareV3");
            invoker.OnThrows("PropertiesTransformationGet", DispEException);
            invoker.On("PropertiesAccessGeneralGetEx", delegate
            {
                return new ComInvocationResult(null, new object[] { "", "", "", "0", "0", "" });
            });
            invoker.On("PropertiesAccessDisableGet", delegate
            {
                return new ComInvocationResult(null, new object[] { "", false, (short)0 });
            });

            using (var bridge = new GraphicsBuilderBridge(
                new FakeCitectHostEnvironment(), null, invoker, new StaComQueue(), null,
                delegate { return null; }, null, null, null, null, null, null, TimeSpan.Zero))
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Null(obj.Movement);
                Assert.Null(obj.Scaling);
                Assert.Null(obj.Rotation);
                Assert.Null(obj.Slider);
                Assert.Null(obj.Access);
                Assert.Equal(8, invoker.CallCount("PropertiesTransformationGet"));
            }
        }

        // --------------------------------------------------------------
        // Inspect mapping (library service)
        // --------------------------------------------------------------

        private ToolResult Inspect()
        {
            var args = new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            };
            return _registry.Dispatch("inspect_graphics_page", args, _context);
        }

        private static Dictionary<string, object> FirstObject(ToolResult result)
        {
            Dictionary<string, object> data = Data(result);
            var objects = (List<object>)data["objects"];
            return (Dictionary<string, object>)Assert.Single(objects);
        }

        [Fact]
        public void InspectEmitsTransformTouchAndAccessShapes()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    AnimationNumber = 11,
                    ObjectType = "SquareV3",
                    Movement = new MovementAnimationSpec
                    {
                        Horizontal = new TransformationAxisSpec
                        {
                            Expression = "MoveX", RangeEnabled = true, RangeMin = 1.5, RangeMax = 9.5,
                            OffsetMin = -5, OffsetMax = 5
                        }
                    },
                    Rotation = new TransformationAxisSpec { Expression = "RotAngle", CustomCentre = true, CentreOffsetRight = 10 },
                    Slider = new SliderAnimationSpec
                    {
                        Horizontal = new TransformationAxisSpec { Expression = "SlideX", ContinuousUpdate = true, OffsetMax = 100 }
                    },
                    Touch = new TouchProperties { Action = 1, Expression = "DownExpr", LogMessage = "pressed", RepeatRate = 0 },
                    TouchActions = new MultiTouchSpec
                    {
                        Down = new TouchActionSpec { Expression = "DownExpr", LogMessage = "pressed", RepeatRate = 0 },
                        Up = new TouchActionSpec { Expression = "UpExpr" }
                    },
                    Access = new AccessSpec
                    {
                        Name = "Pump01",
                        Area = "6",
                        Privilege = "0",
                        Disable = new AccessDisableSpec { Expression = "Locked", InsufficientPrivilege = true, Style = "hidden" }
                    }
                }
            };

            Dictionary<string, object> entry = FirstObject(Inspect());

            var movement = (Dictionary<string, object>)entry["movement"];
            var horizontal = (Dictionary<string, object>)movement["horizontal"];
            Assert.Equal("MoveX", horizontal["expression"]);
            Assert.Equal(true, horizontal["range_enabled"]);
            Assert.Equal(1.5, horizontal["range_min"]);
            Assert.False(movement.ContainsKey("vertical"));

            var rotation = (Dictionary<string, object>)entry["rotation"];
            Assert.Equal("RotAngle", rotation["expression"]);
            Assert.Equal(10, rotation["centre_offset_right"]);

            var slider = (Dictionary<string, object>)entry["slider"];
            var slideHorizontal = (Dictionary<string, object>)slider["horizontal"];
            Assert.Equal(true, slideHorizontal["continuous_update"]);
            Assert.False(slideHorizontal.ContainsKey("range_enabled"));

            var touch = (Dictionary<string, object>)entry["touch"];
            Assert.Equal(1, touch["action"]);
            Assert.Equal("DownExpr", touch["expression"]);
            Assert.False(touch.ContainsKey("repeat_rate"));
            var down = (Dictionary<string, object>)touch["down"];
            Assert.Equal("pressed", down["log_message"]);
            var up = (Dictionary<string, object>)touch["up"];
            Assert.Equal("UpExpr", up["expression"]);
            Assert.False(touch.ContainsKey("repeat"));

            var access = (Dictionary<string, object>)entry["access"];
            Assert.Equal("Pump01", access["name"]);
            Assert.Equal("6", access["area"]);
            Assert.False(access.ContainsKey("privilege"));
            var disable = (Dictionary<string, object>)access["disable"];
            Assert.Equal("Locked", disable["expression"]);
            Assert.Equal(true, disable["insufficient_privilege"]);
            Assert.Equal("hidden", disable["style"]);
        }

        [Fact]
        public void InspectUnanimatedObjectOmitsTransformTouchAndAccess()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    AnimationNumber = 12,
                    ObjectType = "SquareV3",
                    Movement = new MovementAnimationSpec
                    {
                        Horizontal = new TransformationAxisSpec { Expression = "" }
                    },
                    Access = new AccessSpec
                    {
                        Name = "",
                        Area = "0",
                        Disable = new AccessDisableSpec { Expression = "", InsufficientPrivilege = false, Style = "embossed" }
                    }
                }
            };

            Dictionary<string, object> entry = FirstObject(Inspect());

            Assert.False(entry.ContainsKey("movement"));
            Assert.False(entry.ContainsKey("scaling"));
            Assert.False(entry.ContainsKey("rotation"));
            Assert.False(entry.ContainsKey("slider"));
            Assert.False(entry.ContainsKey("touch"));
            Assert.False(entry.ContainsKey("access"));
        }

        [Fact]
        public void InspectLegacyTouchOnlyShapeIsPreserved()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    AnimationNumber = 13,
                    ObjectType = "Text",
                    Touch = new TouchProperties { Action = 1, Expression = "LegacyExpr", RepeatRate = 1000 }
                }
            };

            Dictionary<string, object> entry = FirstObject(Inspect());

            var touch = (Dictionary<string, object>)entry["touch"];
            Assert.Equal(1, touch["action"]);
            Assert.Equal("LegacyExpr", touch["expression"]);
            Assert.Equal(1000, touch["repeat_rate"]);
            Assert.False(touch.ContainsKey("down"));
        }
    }
}
