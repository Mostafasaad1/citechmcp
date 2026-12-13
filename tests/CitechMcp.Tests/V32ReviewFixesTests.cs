using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Regression tests locking all 8 findings from the V3.2 final codebase review:
    /// 1. High #1: ApplyStaticColorOnSta &amp; ApplyFillColorAnimationOnSta enable AttributeSetFill on Pipe and closed PolyLineV2 (not open PolyLineV2); explicit filled:false still wins.
    /// 2. Medium #2: ApplyAffineScaleOnSta wraps non-RPC COM rejections as validation_failed (while rethrowing RPC session loss), and AffineTransformMath.ComputeAnchorPreserving inverts pre-Put linear matrix for chained unsaved transforms.
    /// 3. Medium #3: HmiDesignGuide documents the PGBUTTON.DBF logical-font compile rule, uses Citect ###.# format syntax (not %.1f), and drops internal ticket numbers.
    /// 4. Medium #4: Post-save verification exempts ANs created/grouped and then deleted/ungrouped/locked later in the same batch.
    /// 5. Low #5: ReadPageAppearance calls ThrowIfModalDialog before touching COM.
    /// 6. Low #6: place_trend with inline properties: { trend: null } fails validation offline instead of wiping newly placed pens.
    /// 7. Low #7: TrendPen.Index is validated (0..7, distinct) and written into its requested COM pen slot in PropertiesTrendPutEx.
    /// 8. Low #8: DisplayTypeFromBag inspects mutation.DisplayFormat directly as well as properties["display_format"].
    /// </summary>
    public sealed class V32ReviewFixesTests
    {
        private const int DispEException = unchecked((int)0x80020009);
        private const int RpcCallFailed = unchecked((int)0x800706BE);

        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment();
        private readonly FakeComInvoker _invoker = new FakeComInvoker();

        private GraphicsBuilderBridge CreateBridge(Func<ModalDialogInfo> modalProbe = null)
        {
            return new GraphicsBuilderBridge(
                _host,
                null,
                _invoker,
                new StaComQueue(),
                null,
                modalProbe ?? (delegate { return null; }),
                null,
                null,
                null,
                null,
                null,
                null,
                TimeSpan.Zero);
        }

        private void ScriptSetPropertiesBase(string objectClass, short an = 11)
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("AttributeClass", objectClass);
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", an);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        // ------------------------------------------------------------------
        // 1. High #1: Pipe & closed PolyLineV2 auto-enable AttributeSetFill
        // ------------------------------------------------------------------

        [Theory]
        [InlineData("Pipe", null, true)]
        [InlineData("PolyLineV2", 0, true)]
        [InlineData("PolyLineV2", 1, false)]
        [InlineData("Text", null, false)]
        public void StaticTrueColorFill_EnablesAttributeSetFillForPipeAndClosedPolygonOnly(
            string objectClass, int? polygonOpen, bool expectSetFill)
        {
            ScriptSetPropertiesBase(objectClass);
            if (polygonOpen.HasValue)
            {
                _invoker.OnReturns("AttributePolygonOpen", (short)polygonOpen.Value);
            }

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorValue = GraphicsColorValue.FromHex("#06B6D4")
                    }
                });

                bool sawSetFill = _invoker.PropertyPuts.Exists(
                    put => (string)put[0] == "AttributeSetFill" && object.Equals(put[1], true));
                Assert.Equal(expectSetFill, sawSetFill);
            }
        }

        [Fact]
        public void StaticTrueColorFillOnPipe_ExplicitFilledFalseStillWins()
        {
            ScriptSetPropertiesBase("Pipe");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorValue = GraphicsColorValue.FromHex("#06B6D4"),
                        Filled = false
                    }
                });

                List<object[]> setFillPuts = _invoker.PropertyPuts.FindAll(
                    put => (string)put[0] == "AttributeSetFill");
                Assert.True(setFillPuts.Count >= 2);
                Assert.Equal((short)0, setFillPuts[setFillPuts.Count - 1][1]);
            }
        }

        [Theory]
        [InlineData("Pipe", null, true)]
        [InlineData("PolyLineV2", 0, true)]
        [InlineData("PolyLineV2", 1, false)]
        public void FillColorAnimation_EnablesAttributeSetFillForPipeAndClosedPolygonOnly(
            string objectClass, int? polygonOpen, bool expectSetFill)
        {
            ScriptSetPropertiesBase(objectClass);
            if (polygonOpen.HasValue)
            {
                _invoker.OnReturns("AttributePolygonOpen", (short)polygonOpen.Value);
            }
            _invoker.OnReturns("PropertiesFillColourPut", null);
            _invoker.OnReturns("PropertiesFillColourColourPutEx", null);

            FillColorAnimationProperties anim;
            string error;
            Assert.True(FillAndDisplayAnimationParser.TryParseFillColorAnimation(
                new Dictionary<string, object>
                {
                    { "mode", "on_off" },
                    { "expressions", new object[] { "Pump_Run" } },
                    { "states", new object[]
                        {
                            new Dictionary<string, object> { { "index", 0 }, { "color", "#64748B" } },
                            new Dictionary<string, object> { { "index", 1 }, { "color", "#22C55E" } }
                        }
                    }
                }, out anim, out error));

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorAnimation = anim
                    }
                });

                bool sawSetFill = _invoker.PropertyPuts.Exists(
                    put => (string)put[0] == "AttributeSetFill" && object.Equals(put[1], true));
                Assert.Equal(expectSetFill, sawSetFill);
            }
        }

        // ------------------------------------------------------------------
        // 2. Medium #2: Affine COM validation_failed + chained unsaved math
        // ------------------------------------------------------------------

        [Fact]
        public void ComputeAnchorPreserving_ChainedUnsavedScaleAndRotation_PreservesExactPageAnchor()
        {
            // Step 1: 2x uniform scale on fresh object (M0 = I, h0 = 0, k0 = 0) at anchor (100, 200).
            AffineMatrix m1 = AffineTransformMath.ComputeAnchorPreserving(
                2.0, 2.0, 0.0, 1, 0, 0, 1, 0, 0, 100, 200);
            Assert.Equal(-100.0, m1.H, 10);
            Assert.Equal(-200.0, m1.K, 10);

            // Step 2: second unsaved transform in the same batch (pre-Put matrix is m1, anchor still 100, 200).
            AffineMatrix m2 = AffineTransformMath.ComputeAnchorPreserving(
                3.0, 3.0, 0.0, m1.A, m1.B, m1.C, m1.D, m1.H, m1.K, 100, 200);
            Assert.Equal(3.0, m2.A, 10);
            Assert.Equal(3.0, m2.D, 10);
            Assert.Equal(-200.0, m2.H, 10);
            Assert.Equal(-400.0, m2.K, 10);

            // Step 3: chained 90 deg rotation then 1.5x scale on composite symbol (local origin offset 20, 1).
            AffineMatrix rot = AffineTransformMath.ComputeAnchorPreserving(
                1.0, 1.0, 90.0, 1, 0, 0, 1, 20, 1, 100, 100);
            AffineMatrix thenScale = AffineTransformMath.ComputeAnchorPreserving(
                1.5, 1.5, 0.0, rot.A, rot.B, rot.C, rot.D, rot.H, rot.K, 100, 100);
            // Local anchor is (80, 99); 1.5 * (80, 99) + (H, K) must map back to (100, 100).
            Assert.Equal(100.0, thenScale.A * 80.0 + thenScale.C * 99.0 + thenScale.H, 9);
            Assert.Equal(100.0, thenScale.B * 80.0 + thenScale.D * 99.0 + thenScale.K, 9);
        }

        [Fact]
        public void ApplyAffineScaleOnSta_NonRpcComFailure_MapsToValidationFailed()
        {
            ScriptSetPropertiesBase("Button");
            _invoker.On("AttributeTransformationMatrixGet", delegate
            {
                return new ComInvocationResult(null, new object[] { 1.0, 0.0, 0.0, 1.0, 0.0, 0.0 });
            });
            _invoker.OnReturns("AttributeX", (short)100);
            _invoker.OnReturns("AttributeY", (short)100);
            _invoker.OnThrows("AttributeTransformationMatrixPut", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(() =>
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            AffineScale = new AffineScaleProperties { ScaleX = 2.0, ScaleY = 2.0 }
                        }
                    }));

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Contains("AttributeTransformationMatrixPut", ex.Message);
            }
        }

        [Fact]
        public void ApplyAffineScaleOnSta_RpcSessionLoss_PropagatesNotValidationFailed()
        {
            ScriptSetPropertiesBase("SquareV3");
            _invoker.OnThrows("AttributeTransformationMatrixGet", RpcCallFailed);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(() =>
                    bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            AffineScale = new AffineScaleProperties { ScaleX = 2.0 }
                        }
                    }));

                Assert.NotEqual(ToolErrorCode.ValidationFailed, ex.FailureCode);
            }
        }

        // ------------------------------------------------------------------
        // 3. Medium #3: HMI Design Guide updates
        // ------------------------------------------------------------------

        [Fact]
        public void HmiDesignGuide_DocumentsButtonLogicalFontAndCitectFormatAndDropsTicketNumbers()
        {
            // Issue #58: the monolith split into the modular GuideCatalog;
            // the logical-font rule lives in scada-bootstrap/hmi-layout-theme
            // and the Citect numeric format in hmi-layout-theme. Verify the
            // legacy tokens across the catalog union (index included).
            string md = string.Join("\n", GuideCatalog.All.Select(g => g.GetContent()).ToArray());
            Assert.Contains("PGBUTTON.DBF", md);
            Assert.Contains("fonts.DBF", md);
            Assert.Contains("SA_Button", md);
            Assert.Contains("###.#", md);
            Assert.DoesNotContain("%.1f", md);
            Assert.DoesNotContain("tickets #53/#54", md);

            Assert.Contains("PGBUTTON.DBF", GuideCatalog.GetContent("citech://guides/scada-bootstrap"));
            Assert.Contains("SA_Button", GuideCatalog.GetContent("citech://guides/scada-bootstrap"));
            Assert.Contains("###.#", GuideCatalog.GetContent("citech://guides/hmi-layout-theme"));
        }

        // ------------------------------------------------------------------
        // 4. Medium #4: Post-save verify allows create/group -> delete/ungroup in same batch
        // ------------------------------------------------------------------

        [Fact]
        public void PostSaveVerify_GroupThenUngroupInSameBatch_DoesNotFalseRollback()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageSelectObjectAdd", null);
            _invoker.OnReturns("PageGroupSelectedObjects", null);
            _invoker.OnReturns("PageUngroupSelectedObject", null);
            _invoker.OnReturns("AttributeClass", "Group");
            _invoker.OnReturns("PageSave", null);

            // Enumeration helper:
            //   1. After PageGroupSelectedObjects: AttributeAN returns 26 (the new group)
            //   2. Post-save verify: only children 11 and 12 remain; 26 is gone.
            int anCalls = 0;
            _invoker.On("AttributeAN", delegate
            {
                anCalls++;
                if (anCalls == 1) return new ComInvocationResult((short)26, null);
                if (anCalls == 2) return new ComInvocationResult((short)11, null);
                return new ComInvocationResult((short)12, null);
            });
            int nextCalls = 0;
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.On("PageSelectNextObjectEx", delegate
            {
                nextCalls++;
                if (nextCalls == 1) return new ComInvocationResult(null, null);
                throw new ComInvocationException("PageSelectNextObjectEx", DispEException, "end");
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult batch = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "group_objects",
                        Ref = "grp",
                        TargetAnimationNumbers = new List<int> { 11, 12 }
                    },
                    new GraphicsPageMutation
                    {
                        Operation = "ungroup_object",
                        TargetRef = "grp"
                    }
                });

                Assert.True(batch.Saved);
                Assert.Equal(26, batch.ResolvedRefs["grp"]);
            }
        }

        [Fact]
        public void PostSaveVerify_PlaceThenDeleteInSameBatch_DoesNotFalseRollback()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("DrawRectangle", null);
            _invoker.OnReturns("AttributeClass", "SquareV3");
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageDeleteObject", null);
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("AttributeAN", (short)30);
            // Post-save verify: page is empty (AN 30 was deleted).
            _invoker.OnThrows("PageSelectFirstObjectEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult batch = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "place_primitive",
                        Ref = "tmp",
                        PrimitiveType = "rectangle",
                        X = 10,
                        Y = 10,
                        Width = 40,
                        Height = 40
                    },
                    new GraphicsPageMutation
                    {
                        Operation = "delete_objects",
                        TargetRefs = new object[] { "tmp" }
                    }
                });

                Assert.True(batch.Saved);
                Assert.Equal(30, batch.ResolvedRefs["tmp"]);
            }
        }

        // ------------------------------------------------------------------
        // 5. Low #5: ReadPageAppearance modal dialog fail-fast
        // ------------------------------------------------------------------

        [Fact]
        public void ReadPageAppearance_WithModalDialog_FailsFastBeforeInvokingCom()
        {
            var dialog = new ModalDialogInfo { Title = "Citect Graphics Builder", Text = "Blocking dialog" };
            using (GraphicsBuilderBridge bridge = CreateBridge(modalProbe: delegate { return dialog; }))
            {
                ToolException ex = Assert.Throws<ToolException>(() =>
                    bridge.ReadPageAppearance("qq", "Home"));
                Assert.Equal(ToolErrorCode.BuilderModalDialog, ex.Code);
                Assert.Empty(_invoker.Calls);
            }
        }

        // ------------------------------------------------------------------
        // 6. Low #6: place_trend with inline properties: { trend: null } rejected offline
        // ------------------------------------------------------------------

        [Fact]
        public void PlaceTrend_InlineTrendNull_RejectedOfflineBeforeBridge()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "citechmcp-v32-rev-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var fixture = new MutateFixture(tempDir);
                ToolResult result = fixture.Dispatch(new Dictionary<string, object>
                {
                    { "project_name", "Demo" },
                    { "page_name", "Main" },
                    { "operations", new object[]
                        {
                            new Dictionary<string, object>
                            {
                                { "op", "place_trend" },
                                { "x", 40 },
                                { "y", 40 },
                                { "width", 400 },
                                { "height", 200 },
                                { "pens", new object[] { new Dictionary<string, object> { { "expression", "Tank_Level" } } } },
                                { "properties", new Dictionary<string, object> { { "trend", null } } }
                            }
                        }
                    }
                });

                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Assert.Equal(0, fixture.Bridge.BatchCallCount);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        // ------------------------------------------------------------------
        // 7. Low #7: TrendPen.Index validated (0..7, distinct) and written to requested COM slot
        // ------------------------------------------------------------------

        [Theory]
        [InlineData(-1)]
        [InlineData(8)]
        public void TryParseTrendPens_RejectsOutOfRangeIndex(int badIndex)
        {
            List<TrendPen> pens;
            string error;
            bool ok = PidGeometryAndTrendParser.TryParseTrendPens(
                new object[]
                {
                    new Dictionary<string, object> { { "index", badIndex }, { "expression", "Tank_Level" } }
                },
                "pens",
                out pens,
                out error);

            Assert.False(ok);
            Assert.Contains("index", error);
        }

        [Fact]
        public void TryParseTrendPens_RejectsDuplicateSlotIndex()
        {
            List<TrendPen> pens;
            string error;
            bool ok = PidGeometryAndTrendParser.TryParseTrendPens(
                new object[]
                {
                    new Dictionary<string, object> { { "index", 2 }, { "expression", "TagA" } },
                    new Dictionary<string, object> { { "index", 2 }, { "expression", "TagB" } }
                },
                "pens",
                out pens,
                out error);

            Assert.False(ok);
            Assert.Contains("duplicates", error);
        }

        [Fact]
        public void ApplyTrendPutExOnSta_WritesPensIntoRequestedComSlots()
        {
            ScriptSetPropertiesBase("Trend");
            object[] capturedPut = null;
            _invoker.On("PropertiesTrendPutEx", delegate(object[] args)
            {
                capturedPut = args;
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
                        Trend = new TrendProperties
                        {
                            Samples = 200,
                            PixelsPerSample = 2,
                            Pens = new List<TrendPen>
                            {
                                new TrendPen { Index = 0, HasExplicitIndex = true, Expression = "Tank_Level", Color = GraphicsColorValue.FromHex("#06B6D4") },
                                new TrendPen { Index = 2, HasExplicitIndex = true, Expression = "Reactor_Temp", Color = GraphicsColorValue.FromHex("#22C55E") }
                            }
                        }
                    }
                });

                Assert.NotNull(capturedPut);
                Assert.Equal(26, capturedPut.Length);
                Assert.Equal("Tank_Level", capturedPut[2]);     // slot 0 expr
                Assert.Equal(string.Empty, capturedPut[5]);     // slot 1 empty
                Assert.Equal(0, capturedPut[6]);                // slot 1 onRgb
                Assert.Equal("Reactor_Temp", capturedPut[8]);   // slot 2 expr
                Assert.Equal(0x0022C55E, capturedPut[9]);       // slot 2 onRgb
            }
        }

        // ------------------------------------------------------------------
        // 8. Low #8: DisplayTypeFromBag checks mutation.DisplayFormat directly
        // ------------------------------------------------------------------

        [Fact]
        public void DisplayValueWithDirectDtoDisplayFormatOnText_SelectsNumericType3()
        {
            ScriptSetPropertiesBase("Text");
            object[] capturedDisplayPut = null;
            _invoker.On("PropertiesDisplayValuePut", delegate(object[] args)
            {
                capturedDisplayPut = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("PropertiesDisplayValueTextPut", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        DisplayFormat = "###.#",
                        Properties = new Dictionary<string, object>
                        {
                            { "display_value", "Tank_Level" }
                        }
                    }
                });

                Assert.NotNull(capturedDisplayPut);
                Assert.Equal((short)3, capturedDisplayPut[0]);
                Assert.Equal("Tank_Level", capturedDisplayPut[1]);
            }
        }

        private sealed class MutateFixture
        {
            public FakeGraphicsBuilderBridge Bridge { get; }
            private readonly ToolRegistry _registry;
            private readonly ToolContext _context;

            public MutateFixture(string root)
            {
                string userRoot = Path.Combine(root, "User");
                string projectDir = Path.Combine(userRoot, "Demo");
                string locksDir = Path.Combine(root, "locks");
                string backupsDir = Path.Combine(root, "backups");
                Directory.CreateDirectory(projectDir);
                Directory.CreateDirectory(locksDir);
                Directory.CreateDirectory(backupsDir);
                File.WriteAllBytes(Path.Combine(projectDir, "Main.ctg"), new byte[] { 1, 2, 3, 4 });

                var host = new FakeCitectHostEnvironment
                {
                    CitectHome = Path.Combine(root, "Install"),
                    UserRoot = userRoot,
                    StudioRunning = false,
                    GraphicsBuilderRunning = false
                };
                host.Projects["Demo"] = projectDir;

                Bridge = new FakeGraphicsBuilderBridge();
                _registry = new ToolRegistry();
                _registry.Register(MutateGraphicsPageTool.CreateDefinition());
                _context = new ToolContext(host, Bridge, null)
                {
                    LocksDirectoryOverride = locksDir,
                    BackupsDirectoryOverride = backupsDir
                };
            }

            public ToolResult Dispatch(Dictionary<string, object> args)
            {
                return _registry.Dispatch("mutate_graphics_page", args, _context);
            }
        }
    }
}
