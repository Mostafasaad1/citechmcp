using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Projects;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Graphics Builder bridge logic through the injectable
    /// <see cref="IComInvoker"/> seam: attach/verify with
    /// <c>builder_project_mismatch</c>, <b>AN</b> enumeration, <b>Genie</b>
    /// schema probing (+cache), compile pass/fail + modal fail-fast,
    /// single-STA-thread marshaling, and timeout → unverified →
    /// re-verify. No real Builder is launched.
    /// </summary>
    public sealed class GraphicsBuilderBridgeTests
    {
        private const int DispEException = unchecked((int)0x80020009);
        private const int RpcCallFailed = unchecked((int)0x800706BE);

        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment();
        private readonly FakeComInvoker _invoker = new FakeComInvoker();

        private GraphicsBuilderBridge CreateBridge(Func<ModalDialogInfo> modalProbe = null, TimeSpan? pageTimeout = null)
        {
            return new GraphicsBuilderBridge(
                _host,
                null,
                _invoker,
                new StaComQueue(),
                null,
                modalProbe ?? (delegate { return null; }),
                null,
                pageTimeout,
                null,
                null,
                null,
                null,
                TimeSpan.Zero);
        }

        [Fact]
        public void CompilerWait_NeverSeen_CompletesAfterGraceWindow()
        {
            DateTime now = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
            bool completed = GraphicsBuilderBridge.WaitForCompilerExit(
                TimeSpan.FromSeconds(30),
                delegate { return false; },
                delegate { return now; },
                delegate { now = now.AddMilliseconds(500); },
                delegate { });

            Assert.True(completed);
            Assert.True(now.Subtract(new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc)) > TimeSpan.FromSeconds(2));
        }

        [Fact]
        public void CompilerWait_SeenThenExits_Completes()
        {
            DateTime now = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
            int polls = 0;
            bool completed = GraphicsBuilderBridge.WaitForCompilerExit(
                TimeSpan.FromSeconds(30),
                delegate { polls++; return polls <= 2; },
                delegate { return now; },
                delegate { now = now.AddMilliseconds(250); },
                delegate { });

            Assert.True(completed);
            Assert.True(polls >= 3);
        }

        [Fact]
        public void CompilerWait_SeenNeverExits_TimesOutIncomplete()
        {
            DateTime now = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
            bool completed = GraphicsBuilderBridge.WaitForCompilerExit(
                TimeSpan.FromSeconds(3),
                delegate { return true; },
                delegate { return now; },
                delegate { now = now.AddMilliseconds(500); },
                delegate { });

            Assert.False(completed);
        }

        [Fact]
        public void ExtractTemplatesFromBinaryCtt_ResolvesHd768Dash4kUserAndPlainNames()
        {
            // Medium #3 regression: the binary directory parse runs
            // FIRST, so names the token regex misses (@HD768, @-4K,
            // @User, plain) resolve from a real .ctt directory.
            byte[] bytes = SyntheticCitectLibrary.BuildLibraryBytes(
                "blank@HD768", "blank@-4K", "custom@User", "plainTemplate");

            List<string> extracted = GraphicsBuilderBridge.ExtractTemplatesFromCttBytes(bytes);

            Assert.Contains("blank@HD768", extracted);
            Assert.Contains("blank@-4K", extracted);
            Assert.Contains("custom@User", extracted);
            Assert.Contains("plainTemplate", extracted);
            Assert.Equal("blank@HD768", GraphicsBuilderBridge.SelectPreferredTemplate(extracted));
        }

        [Fact]
        public void ExtractTemplatesFromHeaderlessBytes_FallsBackToTokenRegex()
        {
            // Headerless synthetic bytes (no 09 00 0C 00 magic) still
            // fall back to the token regex lane.
            byte[] bytes = Encoding.ASCII.GetBytes(
                "\0faceplate@-HD1080\0blank@HD1080\0");

            List<string> extracted = GraphicsBuilderBridge.ExtractTemplatesFromCttBytes(bytes);

            Assert.Contains("faceplate@-HD1080", extracted);
            Assert.Contains("blank@HD1080", extracted);
        }

        [Fact]
        public void StyleOnlyCreate_ResolvesBinaryCttDirectoryTemplatesOffDisk()
        {
            // Medium #3 disk lane: style-only resolve reads the .ctt
            // directory via the shared reader (not the regex body scan).
            string directory = Path.Combine(Path.GetTempPath(), "CitechMcpBridgeCttTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllBytes(
                    Path.Combine(directory, "mystyle.ctt"),
                    SyntheticCitectLibrary.BuildLibraryBytes("custom@User", "blank@HD768", "plainTemplate"));
                _host.Projects["StyleProj"] = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.OnThrows("LibraryFirstObject", DispEException);

                object[] pageNewArgs = null;
                _invoker.On("PageNew", delegate(object[] args)
                {
                    pageNewArgs = args;
                    return new ComInvocationResult(null, null);
                });
                _invoker.OnReturns("PageSaveAs", null);
                _invoker.OnReturns("PageName", "Home");

                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    bridge.CreateGraphicsPage("qq", "Home", "StyleProj", "mystyle", null);

                    Assert.NotNull(pageNewArgs);
                    Assert.Equal("blank@HD768", pageNewArgs[2]);
                }
            }
            finally
            {
                try { Directory.Delete(directory, true); } catch { }
            }
        }

        [Fact]
        public void AttachSucceedsWhenSelectedProjectMatches()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");

                Assert.True(bridge.SessionVerified);
                Assert.True(bridge.VerifyActiveProject("QQ"));
                Assert.False(bridge.VerifyActiveProject("Example"));
            }
        }

        /// <summary>
        /// ADR 0010 / ticket #17 Phase M: a successful attach writes
        /// <c>OptionDisplayPropertiesOnNew=false</c> exactly once per
        /// bound session (property-put), so new-object property-sheet
        /// modals stay suppressed; a second attach in the same session
        /// must not re-put.
        /// </summary>
        [Fact]
        public void AttachSuppressesPropertyDialogsOncePerSession()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");
                bridge.AttachOrLaunch("qq");

                Assert.Single(_invoker.PropertyPuts.FindAll(
                    put => (string)put[0] == "OptionDisplayPropertiesOnNew" && (bool)put[1] == false));
            }
        }

        [Fact]
        public void AttachMismatchThrowsBuilderProjectMismatch()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.AttachOrLaunch("qq"));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Contains("Example", ex.Message);
            }
        }

        /// <summary>
        /// Phase H tolerance: Builder reports the PROJECT.CIT internal
        /// name, which for a pre-existing starter clone differs from
        /// the registry/folder name. Attach must succeed on either
        /// match (here: internal name only), without ProjectSelect.
        /// </summary>
        [Fact]
        public void AttachSucceedsWhenSelectedMatchesProjectCitInternalName()
        {
            string directory = CreateProjectCitDirectory("InternalNameX");
            try
            {
                _host.Projects["ProjX"] = directory;
                _invoker.OnReturns("ProjectSelected", "InternalNameX");
                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    bridge.AttachOrLaunch("ProjX");

                    Assert.True(bridge.SessionVerified);
                    Assert.Equal(0, _invoker.CallCount("ProjectSelect"));
                    Assert.True(bridge.VerifyActiveProject("ProjX"));
                }
            }
            finally
            {
                DeleteDirectoryQuietly(directory);
            }
        }

        [Fact]
        public void AttachStillFailsWhenNeitherRegistryNorInternalNameMatches()
        {
            string directory = CreateProjectCitDirectory("InternalNameX");
            try
            {
                _host.Projects["ProjX"] = directory;
                _invoker.OnReturns("ProjectSelected", "OtherProj");
                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    ToolException ex = Assert.Throws<ToolException>(() => bridge.AttachOrLaunch("ProjX"));
                    Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                }
            }
            finally
            {
                DeleteDirectoryQuietly(directory);
            }
        }

        private static string CreateProjectCitDirectory(string internalName)
        {
            string directory = Path.Combine(
                Path.GetTempPath(), "CitechMcpBridgeCitTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(
                Path.Combine(directory, ProjectCitReader.ProjectCitFileName),
                TestCfbBuilder.BuildProjectCit(internalName));
            return directory;
        }

        private static void DeleteDirectoryQuietly(string directory)
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch { }
        }

        [Fact]
        public void AttachLaunchesAndSelectsWhenNoInstanceIsRunning()
        {
            _host.GraphicsBuilderRunning = false;
            _invoker.BindThrows = true;
            string selected = null;
            _invoker.On("ProjectSelected", delegate { return new ComInvocationResult(selected, null); });
            _invoker.On("ProjectSelect", delegate(object[] args)
            {
                selected = (string)args[0];
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");

                Assert.True(_invoker.Launched);
                Assert.Equal(1, _invoker.CallCount("ProjectSelect"));
                Assert.True(bridge.SessionVerified);
            }
        }

        /// <summary>
        /// Live regression (2026-12-12): a bridge-launched Builder that
        /// cold-opens the first target already (LASTDATABASE match, no
        /// ProjectSelect needed) must still consume the one allowed
        /// launch-time select — otherwise a later different-Project
        /// attach switches selection and poisons every following call.
        /// </summary>
        [Fact]
        public void AttachConsumesLaunchSelectWhenColdLaunchAlreadyMatches()
        {
            _host.GraphicsBuilderRunning = false;
            _invoker.BindThrows = true;
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");

                Assert.True(_invoker.Launched);
                Assert.Equal(0, _invoker.CallCount("ProjectSelect"));
                Assert.True(bridge.SessionVerified);

                ToolException ex = Assert.Throws<ToolException>(() => bridge.AttachOrLaunch("OtherProj"));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void AttachDoesNotSelectWhenInstanceWasAlreadyRunning()
        {
            _host.GraphicsBuilderRunning = true;
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");
                Assert.False(_invoker.Launched);
                Assert.Equal(0, _invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void EnumeratePageObjectsReturnsStableAnsAndClasses()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnSequence("PageSelectFirstObjectEx", FakeComInvoker.Returns(null));
            _invoker.OnSequence("AttributeAN", FakeComInvoker.Returns((short)11), FakeComInvoker.Returns((short)12));
            _invoker.OnSequence("AttributeClass", FakeComInvoker.Returns("Genie"), FakeComInvoker.Returns("Primitive"));
            _invoker.OnSequence("PageSelectNextObjectEx", FakeComInvoker.Returns(null), FakeComInvoker.Throws(DispEException));

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                IReadOnlyList<GraphicsPageObject> objects = bridge.EnumeratePageObjects("qq", "Home");

                Assert.Equal(2, objects.Count);
                Assert.Equal(11, objects[0].AnimationNumber);
                Assert.Equal("Genie", objects[0].ObjectType);
                Assert.Equal(12, objects[1].AnimationNumber);
                Assert.Equal("Primitive", objects[1].ObjectType);
                Assert.Equal("qq", objects[0].ProjectName);
                Assert.Equal("Home", objects[0].PageName);
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
            }
        }

        private void ScriptSingleObjectPage(string objectClass, short an)
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", an);
            _invoker.OnReturns("AttributeClass", objectClass);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        private void ScriptGeometry(short x, short y, short extentX, short extentY)
        {
            _invoker.OnReturns("AttributeX", x);
            _invoker.OnReturns("AttributeY", y);
            _invoker.OnReturns("AttributeExtentX", extentX);
            _invoker.OnReturns("AttributeExtentY", extentY);
        }

        private static void AssertNoTextFamilyCalls(FakeComInvoker invoker)
        {
            Assert.Equal(0, invoker.CallCount("AttributeText"));
            Assert.Equal(0, invoker.CallCount("AttributeTextColour"));
            Assert.Equal(0, invoker.CallCount("AttributeTextFont"));
            Assert.Equal(0, invoker.CallCount("AttributeTextFontSize"));
            Assert.Equal(0, invoker.CallCount("AttributeTextOnColourEx"));
            Assert.Equal(0, invoker.CallCount("AttributeTextOffColourEx"));
            Assert.Equal(0, invoker.CallCount("PropertiesDisplayValueGet"));
        }

        [Fact]
        public void EnumerateTextObjectReturnsRichReadBack()
        {
            ScriptSingleObjectPage("Text", 4);
            ScriptGeometry(100, 120, 300, 220);
            _invoker.OnReturns("AttributeFillColour", (short)77);
            _invoker.OnReturns("AttributeLineColour", (short)88);
            _invoker.OnReturns("PropertyVisibility", "visExpr");
            _invoker.OnReturns("AlarmIndicatorGetEnabled", true);
            _invoker.OnReturns("AlarmIndicatorGetExpr", "alarmExpr");
            _invoker.OnReturns("AlarmIndicatorGetFrameColor", 123);
            _invoker.OnReturns("AlarmIndicatorGetBorderWidth", (short)2);
            _invoker.OnReturns("AlarmIndicatorGetBorderPadding", (short)3);
            _invoker.OnReturns("AlarmIndicatorGetBorderIsInside", true);
            _invoker.OnReturns("AlarmIndicatorGetFlagEnabled", false);
            _invoker.OnReturns("AlarmIndicatorGetFlagLocation", (short)5);
            _invoker.OnReturns("AlarmIndicatorGetEquipHierarchy", (short)1);
            _invoker.OnReturns("AlarmIndicatorGetInclude", true);
            _invoker.OnReturns("AttributeText", "Spike24Txt");
            _invoker.OnReturns("AttributeTextColour", (short)99);
            _invoker.OnReturns("AttributeTextFont", "Arial");
            _invoker.OnReturns("AttributeTextFontSize", (short)11);
            _invoker.OnReturns("AttributeTextOnColourEx", 111);
            _invoker.OnReturns("AttributeTextOffColourEx", 222);
            _invoker.On("PropertiesDisplayValueGet", delegate
            {
                return new ComInvocationResult(null, new object[] { (short)3, "dispExpr", "", "", "", "" });
            });
            _invoker.On("PropertiesInputTouchGet", delegate
            {
                return new ComInvocationResult(null, new object[] { null, "touchExpr", "logMsg", (short)1000 });
            });
            _invoker.On("PropertiesAccessGeneralGet", delegate
            {
                return new ComInvocationResult(null, new object[] { "objName", "desc", "tip", (short)1, (short)2, "logDev" });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                IReadOnlyList<GraphicsPageObject> objects = bridge.EnumeratePageObjects("qq", "Home");

                GraphicsPageObject obj = Assert.Single(objects);
                Assert.Equal(4, obj.AnimationNumber);
                Assert.Equal("Text", obj.ObjectType);
                Assert.Equal(100, obj.X);
                Assert.Equal(120, obj.Y);
                Assert.Equal(200, obj.Width);
                Assert.Equal(100, obj.Height);
                Assert.Equal(77, obj.FillColor);
                Assert.Equal(88, obj.LineColor);
                Assert.Equal("visExpr", obj.Visibility);
                Assert.NotNull(obj.AlarmIndicator);
                Assert.Equal(true, obj.AlarmIndicator.Enabled);
                Assert.Equal("alarmExpr", obj.AlarmIndicator.Expr);
                Assert.Equal(123, obj.AlarmIndicator.FrameColor);
                Assert.Equal(2, obj.AlarmIndicator.BorderWidth);
                Assert.Equal(3, obj.AlarmIndicator.BorderPadding);
                Assert.Equal(true, obj.AlarmIndicator.BorderIsInside);
                Assert.Equal(false, obj.AlarmIndicator.FlagEnabled);
                Assert.Equal(5, obj.AlarmIndicator.FlagLocation);
                Assert.Equal(1, obj.AlarmIndicator.EquipHierarchy);
                Assert.Equal(true, obj.AlarmIndicator.Include);
                Assert.Equal("Spike24Txt", obj.Text);
                Assert.Equal(99, obj.TextColor);
                Assert.Equal("Arial", obj.TextFont);
                Assert.Equal(11, obj.TextFontSize);
                Assert.Equal(111, obj.TextOnColorEx);
                Assert.Equal(222, obj.TextOffColorEx);
                Assert.NotNull(obj.DisplayValue);
                Assert.Equal(3, obj.DisplayValue.Type);
                Assert.Equal(new List<string> { "dispExpr", "", "", "", "" }, obj.DisplayValue.Values);
                Assert.NotNull(obj.Touch);
                Assert.Equal(1, obj.Touch.Action);
                Assert.Equal("touchExpr", obj.Touch.Expression);
                Assert.Equal("logMsg", obj.Touch.LogMessage);
                Assert.Equal(1000, obj.Touch.RepeatRate);
                Assert.NotNull(obj.AccessGeneral);
                Assert.Equal("objName", obj.AccessGeneral.Name);
                Assert.Equal("desc", obj.AccessGeneral.Description);
                Assert.Equal("tip", obj.AccessGeneral.Tooltip);
                Assert.Equal(1, obj.AccessGeneral.Area);
                Assert.Equal(2, obj.AccessGeneral.Privilege);
                Assert.Equal("logDev", obj.AccessGeneral.LogDevice);
            }
        }

        [Fact]
        public void EnumerateSquareV3ReturnsGeometryAndGradientWithoutTextReads()
        {
            ScriptSingleObjectPage("SquareV3", 6);
            ScriptGeometry(420, 120, 581, 201);
            _invoker.OnReturns("AttributeFillColour", (short)10);
            _invoker.OnReturns("AttributeLineColour", (short)20);
            _invoker.OnReturns("AttributeFillOnColourEx", 1000);
            _invoker.OnReturns("AttributeFillOffColourEx", 2000);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Equal(420, obj.X);
                Assert.Equal(120, obj.Y);
                Assert.Equal(161, obj.Width);
                Assert.Equal(81, obj.Height);
                Assert.Equal(10, obj.FillColor);
                Assert.Equal(20, obj.LineColor);
                Assert.Equal(1000, obj.FillOnColorEx);
                Assert.Equal(2000, obj.FillOffColorEx);
                Assert.Null(obj.Text);
                Assert.Null(obj.DisplayValue);
                AssertNoTextFamilyCalls(_invoker);
            }
        }

        [Fact]
        public void EnumerateButtonReturnsButtonSubObjectWithoutTextReads()
        {
            ScriptSingleObjectPage("Button", 8);
            ScriptGeometry(50, 60, 250, 140);
            _invoker.OnReturns("AttributeFillColour", (short)5);
            _invoker.OnReturns("AttributeLineColour", (short)6);
            _invoker.On("PropertiesButtonGet", delegate
            {
                return new ComInvocationResult(null, new object[] { (short)0, "Start", "", "", "" });
            });
            _invoker.On("PropertiesButtonGetEx", delegate
            {
                return new ComInvocationResult(null, new object[] { (short)0, "Start", "", "", "", false });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.NotNull(obj.Button);
                Assert.Equal(0, obj.Button.Type);
                Assert.Equal("Start", obj.Button.Text);
                Assert.Equal("", obj.Button.TextFont);
                Assert.Equal("", obj.Button.Library);
                Assert.Equal("", obj.Button.SymbolName);
                Assert.Equal(false, obj.Button.CustomFillColor);
                AssertNoTextFamilyCalls(_invoker);
            }
        }

        [Fact]
        public void EnumerateGenieReturnsLibraryIdentityWithoutPrimitiveReads()
        {
            ScriptSingleObjectPage("Genie", 10);
            ScriptGeometry(193, 165, 393, 265);
            _invoker.OnReturns("AttributeFillColour", (short)7);
            _invoker.OnReturns("AttributeLineColour", (short)8);
            _invoker.On("LibraryObjectName", delegate
            {
                return new ComInvocationResult(null, new object[] { null, "BOILER", "Smoke", (short)1 });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Equal("BOILER", obj.GenieLibrary);
                Assert.Equal("Smoke", obj.GenieName);
                Assert.Equal(1, obj.GenieKind);
                Assert.Equal(200, obj.Width);
                Assert.Equal(7, obj.FillColor);
                Assert.Null(obj.Visibility);
                Assert.Null(obj.AlarmIndicator);
                Assert.Null(obj.Touch);
                Assert.Null(obj.AccessGeneral);
                Assert.Equal(0, _invoker.CallCount("PropertyVisibility"));
                Assert.Equal(0, _invoker.CallCount("AlarmIndicatorGetEnabled"));
                Assert.Equal(0, _invoker.CallCount("AlarmIndicatorGetExpr"));
                Assert.Equal(0, _invoker.CallCount("PropertiesInputTouchGet"));
                Assert.Equal(0, _invoker.CallCount("PropertiesAccessGeneralGet"));
                Assert.Equal(0, _invoker.CallCount("PropertiesButtonGet"));
                AssertNoTextFamilyCalls(_invoker);
            }
        }

        [Fact]
        public void EnumerateRichReadDispEOmitsOnlyThatField()
        {
            ScriptSingleObjectPage("SquareV3", 6);
            ScriptGeometry(10, 20, 110, 70);
            _invoker.OnThrows("AttributeFillColour", DispEException);
            _invoker.OnReturns("AttributeLineColour", (short)88);
            _invoker.OnReturns("AttributeFillOnColourEx", 1000);
            _invoker.OnReturns("AttributeFillOffColourEx", 2000);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Null(obj.FillColor);
                Assert.Equal(88, obj.LineColor);
                Assert.Equal(10, obj.X);
                Assert.Equal(100, obj.Width);
                Assert.Equal(1000, obj.FillOnColorEx);
                Assert.Equal(2000, obj.FillOffColorEx);
            }
        }

        [Fact]
        public void EnumerateRichReadRpcFailureFailsInternalErrorAndMarksUnverified()
        {
            ScriptSingleObjectPage("Text", 4);
            ScriptGeometry(100, 120, 300, 220);
            _invoker.OnReturns("AttributeFillColour", (short)77);
            _invoker.OnReturns("AttributeLineColour", (short)88);
            _invoker.OnThrows("AttributeTextFont", RpcCallFailed);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Equal("internal_error", ex.Code.ToWireString());
                Assert.Contains("RPC", ex.Message);
                Assert.Contains("0x800706BE", ex.Message);
                Dictionary<string, object> details = (Dictionary<string, object>)ex.Details;
                Assert.Equal("AttributeTextFont", details["member"]);
                Assert.Equal("0x800706BE", details["hresult"]);
                Assert.False(bridge.SessionVerified);

                int selectedBefore = _invoker.CallCount("ProjectSelected");
                bridge.AttachOrLaunch("qq");
                Assert.True(bridge.SessionVerified);
                Assert.True(_invoker.CallCount("ProjectSelected") > selectedBefore);
            }
        }

        [Fact]
        public void EnumeratePageObjectsOpensPageWhenNotActive()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            string active = "Other";
            _invoker.On("PageName", delegate { return new ComInvocationResult(active, null); });
            _invoker.On("PageOpen", delegate(object[] args)
            {
                active = (string)args[1];
                return new ComInvocationResult(null, null);
            });
            _invoker.OnThrows("PageSelectFirstObjectEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                IReadOnlyList<GraphicsPageObject> objects = bridge.EnumeratePageObjects("qq", "Home");

                Assert.Empty(objects);
                Assert.Equal(1, _invoker.CallCount("PageOpen"));
                Assert.True(bridge.VerifyActivePage("qq", "Home"));
            }
        }

        [Fact]
        public void EnumeratePageObjectsOnWrongProjectFailsMismatchWithoutOpening()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.EnumeratePageObjects("qq", "Home"));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
                Assert.Equal(0, _invoker.CallCount("PageSelectFirstObjectEx"));
            }
        }

        [Fact]
        public void ProbeGenieSchemaReturnsPropertiesAndCaches()
        {
            string directory = CreateTempProjectDir("mylib.ctl");
            try
            {
                _host.Projects["qq"] = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.OnThrows("ProjectFirstInclude", DispEException);
                _invoker.OnSequence("LibraryObjectFirstPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { null, null, null, "Tag", "" }); });
                _invoker.OnSequence("LibraryObjectNextPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { "Privilege", "" }); },
                    FakeComInvoker.Throws(DispEException));

                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    GenieSchema schema = bridge.ProbeGenieSchema("qq", "Motor1");

                    Assert.Equal("Motor1", schema.GenieName);
                    Assert.Equal(new[] { "Tag", "Privilege" }, schema.SubstitutionParameters);

                    GenieSchema second = bridge.ProbeGenieSchema("qq", "Motor1");
                    Assert.Same(schema, second);
                    Assert.Equal(1, _invoker.CallCount("LibraryObjectFirstPropertyEx"));
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void ProbeGenieSchemaNotFoundThrowsNotFound()
        {
            string directory = CreateTempProjectDir("mylib.ctl");
            try
            {
                _host.Projects["qq"] = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.On("LibraryObjectFirstPropertyEx", delegate { throw new ComInvocationException("LibraryObjectFirstPropertyEx", DispEException); });

                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    ToolException ex = Assert.Throws<ToolException>(() => bridge.ProbeGenieSchema("qq", "Missing"));
                    Assert.Equal("not_found", ex.Code.ToWireString());
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void ProjectCompileSuccessReturnsPassedReport()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("ProjectCompile", null);
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                CompileReport report = bridge.ProjectCompile("qq");

                Assert.True(report.Passed);
                Assert.Equal("qq", report.ProjectName);
                Assert.Empty(report.Diagnostics);
            }
        }

        // Issue #83: a hollow dispatch (no CtCmp32 ever observed) falls
        // back to direct CtCmp32 only when exe+ini+project resolve on
        // disk; with none present it must skip cleanly and still return
        // the Passed report (offline fakes keep historical behaviour).
        [Fact]
        public void ProjectCompileHollowDispatch_FallbackSkipsCleanlyWhenCtCmp32Missing()
        {
            string directory = CreateTempProjectDir("dummy.txt");
            try
            {
                _host.Projects["qq"] = directory;
                _host.CitectHome = directory;
                _host.UserRoot = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.OnReturns("ProjectCompile", null);
                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    CompileReport report = bridge.ProjectCompile("qq");

                    Assert.True(report.Passed);
                    Assert.Equal(1, _invoker.CallCount("ProjectCompile"));
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void ProjectCompileFailureReturnsRawTextAndDiagnostics()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.On("ProjectCompile", delegate { throw new ComInvocationException("ProjectCompile", DispEException, "ERROR VARIABLE|Tag1\nWARNING PAGES"); });
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                CompileReport report = bridge.ProjectCompile("qq");

                Assert.False(report.Passed);
                Assert.Contains("ERROR VARIABLE", report.RawOutput);
                Assert.Equal(2, report.Diagnostics.Count);
                Assert.Equal("ERROR VARIABLE|Tag1", report.Diagnostics[0].Message);
            }
        }

        [Fact]
        public void ProjectCompileWithModalDialogFailsFastBeforeInvoking()
        {
            var dialog = new ModalDialogInfo { Title = "Citect Graphics Builder", Text = "Save changes?" };
            using (GraphicsBuilderBridge bridge = CreateBridge(modalProbe: delegate { return dialog; }))
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.ProjectCompile("qq"));
                Assert.Equal("builder_modal_dialog", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("ProjectCompile"));
            }
        }

        [Fact]
        public void AllComCallsRunOnOneStaThread()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");
                Assert.True(bridge.VerifyActiveProject("qq"));

                int[] threadIds = _invoker.ThreadIds.ToArray();
                Assert.NotEmpty(threadIds);
                Assert.Single(threadIds.Distinct());
                Assert.NotEqual(Thread.CurrentThread.ManagedThreadId, threadIds[0]);
            }
        }

        [Fact]
        public void StaTimeoutMarksSessionUnverifiedAndNextCallReverifies()
        {
            // Verify* is bind-only now: a running Builder must be
            // reported for the bind lane to engage (never launches).
            _host.GraphicsBuilderRunning = true;
            var release = new ManualResetEventSlim(false);
            _invoker.On("ProjectSelected", delegate
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return new ComInvocationResult("qq", null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(pageTimeout: TimeSpan.FromMilliseconds(250)))
            {
                bool verified = bridge.VerifyActiveProject("qq");
                Assert.False(verified);
                Assert.False(bridge.SessionVerified);

                release.Set();
                // Let the blocked STA item drain, then re-verify must
                // issue a FRESH ProjectSelected read on the STA thread.
                Thread.Sleep(400);
                Assert.True(bridge.VerifyActiveProject("qq"));
                Assert.True(_invoker.CallCount("ProjectSelected") >= 2);
            }
        }

        [Fact]
        public void VerifyActivePageAfterBuilderDeathReturnsFalseNotCachedTrue()
        {
            // Ticket #32 live evidence: after the Builder process exits,
            // a cached verification made delete_graphics_page refuse on
            // a dead COM session (RPC 0x800706BA) instead of proceeding.
            // VerifyActivePage must re-read live and report false (and
            // mark the session unverified) once the Builder is gone.
            // Bind-only verify: Builder reported as running so the
            // initial bind engages (the death itself is scripted RPC).
            _host.GraphicsBuilderRunning = true;
            _invoker.OnSequence("ProjectSelected",
                FakeComInvoker.Returns("qq"),
                FakeComInvoker.Throws(unchecked((int)0x800706BA), "RPC server unavailable"),
                FakeComInvoker.Throws(unchecked((int)0x800706BA), "RPC server unavailable"));
            _invoker.OnReturns("PageName", "Home");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                Assert.True(bridge.VerifyActivePage("qq", "Home"));
                Assert.True(bridge.SessionVerified);

                Assert.False(bridge.VerifyActivePage("qq", "Home"));
                Assert.False(bridge.SessionVerified);
            }
        }

        [Fact]
        public void VerifyActivePageAfterBuilderDeathRebindsAndSucceedsOnNextCall()
        {
            // Regression: RPC session loss must clear the dead RCW on
            // the STA thread. The next verify must re-bind via
            // BindActiveApplication (count increments) and succeed,
            // instead of invoking the dead _application forever.
            _host.GraphicsBuilderRunning = true;
            _invoker.OnSequence("ProjectSelected",
                FakeComInvoker.Returns("qq"),
                FakeComInvoker.Throws(unchecked((int)0x800706BA), "RPC server unavailable"),
                FakeComInvoker.Returns("qq"));
            _invoker.OnReturns("PageName", "Home");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                Assert.True(bridge.VerifyActivePage("qq", "Home"));
                Assert.Equal(1, _invoker.CallCount("BindActiveApplication"));

                Assert.False(bridge.VerifyActivePage("qq", "Home"));
                Assert.False(bridge.SessionVerified);

                Assert.True(bridge.VerifyActivePage("qq", "Home"));
                Assert.True(bridge.SessionVerified);
                Assert.Equal(2, _invoker.CallCount("BindActiveApplication"));
                Assert.Equal(0, _invoker.CallCount("LaunchApplication"));
            }
        }

        [Fact]
        public void VerifyActiveProjectAfterBuilderDeathReturnsFalseNotCachedTrueAndRebinds()
        {
            // VerifyActiveProject had the same stale cache fast-path:
            // after Builder death it must return false (not cached
            // true), clear the dead RCW, and re-bind on the next call.
            _host.GraphicsBuilderRunning = true;
            _invoker.OnSequence("ProjectSelected",
                FakeComInvoker.Returns("qq"),
                FakeComInvoker.Throws(unchecked((int)0x800706BA), "RPC server unavailable"),
                FakeComInvoker.Returns("qq"));

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                Assert.True(bridge.VerifyActiveProject("qq"));
                Assert.True(bridge.SessionVerified);
                Assert.Equal(1, _invoker.CallCount("BindActiveApplication"));

                Assert.False(bridge.VerifyActiveProject("qq"));
                Assert.False(bridge.SessionVerified);

                Assert.True(bridge.VerifyActiveProject("qq"));
                Assert.True(bridge.SessionVerified);
                Assert.Equal(2, _invoker.CallCount("BindActiveApplication"));
                Assert.Equal(0, _invoker.CallCount("LaunchApplication"));
            }
        }

        [Fact]
        public void VerifyActivePageAndProjectNeverLaunchWhenBuilderNotRunning()
        {
            // Bind-only verification: with no Builder running and no
            // bound application, Verify* must return false without
            // ever launching CtDraw32.exe (or even binding).
            _host.GraphicsBuilderRunning = false;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                Assert.False(bridge.VerifyActivePage("qq", "Home"));
                Assert.False(bridge.VerifyActiveProject("qq"));
                Assert.False(bridge.SessionVerified);
            }

            Assert.Equal(0, _invoker.CallCount("LaunchApplication"));
            Assert.Equal(0, _invoker.CallCount("BindActiveApplication"));
            Assert.False(_invoker.Launched);
        }

        [Fact]
        public void StaComQueueTimeoutLateCompletionDoesNotKillWorkerThread()
        {
            // Regression: after a timeout disposes the done event,
            // the late STA completion must not throw
            // ObjectDisposedException from its finally and kill the
            // worker. The same queue must process subsequent work
            // on the same STA thread.
            var release = new ManualResetEventSlim(false);
            int slowThreadId = 0;
            using (var queue = new StaComQueue())
            {
                Assert.Throws<ComTimeoutException>(delegate
                {
                    queue.Invoke<int>(delegate
                    {
                        slowThreadId = Thread.CurrentThread.ManagedThreadId;
                        release.Wait(TimeSpan.FromSeconds(10));
                        return 1;
                    }, TimeSpan.FromMilliseconds(200), "slow-op");
                });

                release.Set();
                // Let the timed-out item finish late on the STA thread.
                Thread.Sleep(500);

                int secondThreadId = queue.Invoke<int>(
                    delegate { return Thread.CurrentThread.ManagedThreadId; },
                    TimeSpan.FromSeconds(5),
                    "after-timeout");
                Assert.Equal(7, queue.Invoke<int>(
                    delegate { return 7; }, TimeSpan.FromSeconds(5), "after-timeout-value"));
                Assert.NotEqual(0, slowThreadId);
                Assert.Equal(slowThreadId, secondThreadId);
            }
        }

        [Fact]
        public void ReloadGraphicsPageReopensPageInVerifiedProject()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            string active = "Home";
            _invoker.On("PageName", delegate { return new ComInvocationResult(active, null); });
            _invoker.On("PageOpen", delegate(object[] args)
            {
                active = (string)args[1];
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                // Even though Home is already active, reload must re-issue
                // PageOpen so Builder re-reads the restored .ctg from disk.
                bridge.ReloadGraphicsPage("qq", "Home");

                Assert.Equal(1, _invoker.CallCount("PageOpen"));
                Assert.True(bridge.VerifyActivePage("qq", "Home"));
            }
        }

        [Fact]
        public void ReloadGraphicsPageOnWrongProjectFailsMismatchWithoutPageOpen()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(() => bridge.ReloadGraphicsPage("qq", "Home"));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageOpen"));
            }
        }

        [Fact]
        public void ApplyMutationPlacesGenie()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("LibraryObjectPlaceEx", null);
            _invoker.OnReturns("AttributeAN", (short)77);
            _invoker.OnReturns("AttributeClass", "Genie");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject mutated = bridge.ApplyMutation("qq", "Home", new GraphicsPageMutation
                {
                    Operation = "place_genie",
                    LibraryProjectName = "qq",
                    LibraryName = "mylib",
                    ItemName = "Motor1",
                    X = 120,
                    Y = 80
                });

                Assert.Equal(77, mutated.AnimationNumber);
                Assert.Equal("Genie", mutated.ObjectType);
                Assert.Equal(1, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void ApplyMutationBatchPlacesGenieWithSubstitutionsAndSaves()
        {
            object[] placeArgs = null;
            object[] putArgs = null;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.On("LibraryObjectPlaceEx", delegate(object[] args)
            {
                placeArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.On("LibraryObjectPutProperty", delegate(object[] args)
            {
                putArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("AttributeAN", (short)77);
            _invoker.OnReturns("AttributeClass", "Genie");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "place_genie",
                        LibraryProjectName = "IncludeProj",
                        LibraryName = "mylib",
                        ItemName = "Motor1",
                        X = 120,
                        Y = 80,
                        Substitutions = new Dictionary<string, string> { { "MotorTag", "Pump01_Run" } }
                    }
                });

                Assert.True(result.Saved);
                Assert.Equal(77, result.Results[0].AnimationNumber.Value);
                Assert.Equal("IncludeProj", placeArgs[0]);
                Assert.Equal("mylib", placeArgs[1]);
                Assert.Equal("Motor1", placeArgs[2]);
                Assert.Equal((short)1, placeArgs[3]);
                Assert.Equal(true, placeArgs[4]);
                Assert.Equal((short)120, placeArgs[5]);
                Assert.Equal((short)80, placeArgs[6]);
                Assert.Equal("MotorTag", putArgs[0]);
                Assert.Equal("Pump01_Run", putArgs[1]);
                Assert.Equal(1, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void ApplyMutationBatchDrawsRectangleWithCorners()
        {
            object[] drawArgs = null;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.On("DrawRectangle", delegate(object[] args)
            {
                drawArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("AttributeAN", (short)88);
            _invoker.OnReturns("AttributeClass", "Square");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);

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
                        Height = 80
                    }
                });

                Assert.Equal(88, result.Results[0].AnimationNumber.Value);
                Assert.Equal((short)50, drawArgs[0]);
                Assert.Equal((short)60, drawArgs[1]);
                Assert.Equal((short)250, drawArgs[2]);
                Assert.Equal((short)140, drawArgs[3]);
            }
        }

        [Fact]
        public void ApplyMutationBatchSetPropertiesSelectsAndPutsFillColour()
        {
            object[] selectArgs = null;
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.On("PageSelectObject", delegate(object[] args)
            {
                selectArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("AttributeClass", "Genie");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", (short)11);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        Properties = new Dictionary<string, object>
                        {
                            { "fill_color", 5 },
                            { "text", "Hi" }
                        }
                    }
                });

                Assert.Equal(11, result.Results[0].AnimationNumber.Value);
                Assert.Equal((short)11, selectArgs[0]);
                Assert.Contains(_invoker.PropertyPuts, p => (string)p[0] == "AttributeFillColour" && (short)p[1] == 5);
                Assert.Contains(_invoker.PropertyPuts, p => (string)p[0] == "AttributeText" && (string)p[1] == "Hi");
            }
        }

        private void ScriptSetPropertiesBatchBase()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("AttributeClass", "SquareV3");
            _invoker.OnReturns("PageSave", null);
            _invoker.OnReturns("PageSelectFirstObjectEx", null);
            _invoker.OnReturns("AttributeAN", (short)11);
            _invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        private bool HasPropertyPut(string member, object value)
        {
            return _invoker.PropertyPuts.Exists(
                put => (string)put[0] == member && object.Equals(put[1], value));
        }

        [Fact]
        public void ApplyMutationBatchTrueColorFillPutsExMembersAndSetFill()
        {
            ScriptSetPropertiesBatchBase();

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        Properties = new Dictionary<string, object> { { "fill_color", "#123456" } }
                    }
                });

                Assert.True(HasPropertyPut("AttributeFillOnColourEx", 0x00123456));
                Assert.True(HasPropertyPut("AttributeFillOffColourEx", 0x00123456));
                Assert.True(HasPropertyPut("AttributeSetFill", true));
                Assert.False(HasPropertyPut("AttributeFillColour", (short)0x1234));
                Assert.Empty(_invoker.PropertyPuts.FindAll(p => (string)p[0] == "AttributeFillColour"));
            }
        }

        [Fact]
        public void ApplyMutationBatchFlashingLineAndTextPutsExMembers()
        {
            ScriptSetPropertiesBatchBase();

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        Properties = new Dictionary<string, object>
                        {
                            {
                                "line_color", new Dictionary<string, object>
                                {
                                    { "color", "#FF0000" },
                                    { "flash_color", "#00FF00" }
                                }
                            },
                            { "text_color", "#AABBCC" }
                        }
                    }
                });

                Assert.True(HasPropertyPut("AttributeLineOnColourEx", 0x00FF0000));
                Assert.True(HasPropertyPut("AttributeLineOffColourEx", 0x0000FF00));
                Assert.True(HasPropertyPut("AttributeTextOnColourEx", 0x00AABBCC));
                Assert.True(HasPropertyPut("AttributeTextOffColourEx", 0x00AABBCC));
                Assert.Empty(_invoker.PropertyPuts.FindAll(p => (string)p[0] == "AttributeLineColour"));
                Assert.Empty(_invoker.PropertyPuts.FindAll(p => (string)p[0] == "AttributeTextColour"));
                Assert.Empty(_invoker.PropertyPuts.FindAll(p => (string)p[0] == "AttributeSetFill"));
            }
        }

        [Fact]
        public void ApplyMutationBatchLegacyPaletteStillUsesLegacyMembersOnly()
        {
            ScriptSetPropertiesBatchBase();

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        Properties = new Dictionary<string, object>
                        {
                            { "fill_color", 5 },
                            { "line_color", 6 },
                            { "text_color", 7 }
                        }
                    }
                });

                Assert.True(HasPropertyPut("AttributeFillColour", (short)5));
                Assert.True(HasPropertyPut("AttributeLineColour", (short)6));
                Assert.True(HasPropertyPut("AttributeTextColour", (short)7));
                Assert.Empty(_invoker.PropertyPuts.FindAll(p => ((string)p[0]).EndsWith("ColourEx")));
                Assert.Empty(_invoker.PropertyPuts.FindAll(p => (string)p[0] == "AttributeSetFill"));
            }
        }

        [Fact]
        public void ApplyMutationBatchTypedTrueColorOnDtoUsesExMembers()
        {
            ScriptSetPropertiesBatchBase();

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorValue = GraphicsColorValue.FromHex("#010203", "#040506")
                    }
                });

                Assert.True(HasPropertyPut("AttributeFillOnColourEx", 0x00010203));
                Assert.True(HasPropertyPut("AttributeFillOffColourEx", 0x00040506));
                Assert.True(HasPropertyPut("AttributeSetFill", true));
            }
        }

        [Fact]
        public void EnumerateSquareReadsLineExAndStructuredTrueColors()
        {
            ScriptSingleObjectPage("SquareV3", 6);
            ScriptGeometry(10, 20, 110, 70);
            _invoker.OnReturns("AttributeFillColour", (short)-1);
            _invoker.OnReturns("AttributeLineColour", (short)-1);
            _invoker.OnReturns("AttributeFillOnColourEx", 0x00FF0000);
            _invoker.OnReturns("AttributeFillOffColourEx", 0x0000FF00);
            _invoker.OnReturns("AttributeLineOnColourEx", 0x00112233);
            _invoker.OnReturns("AttributeLineOffColourEx", 0x00112233);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Equal(0x00112233, obj.LineOnColorEx);
                Assert.Equal(0x00112233, obj.LineOffColorEx);
                Assert.NotNull(obj.FillColorValue);
                Assert.True(obj.FillColorValue.IsFlashing);
                Assert.Equal("#FF0000", obj.FillColorValue.Hex);
                Assert.Equal("#00FF00", obj.FillColorValue.FlashHex);
                Assert.NotNull(obj.LineColorValue);
                Assert.Equal("#112233", obj.LineColorValue.Hex);
                Assert.False(obj.LineColorValue.IsFlashing);
            }
        }

        [Fact]
        public void EnumerateUnassignedExSlotsNeverSurfaceAsColours()
        {
            ScriptSingleObjectPage("SquareV3", 6);
            ScriptGeometry(10, 20, 110, 70);
            _invoker.OnReturns("AttributeFillColour", (short)-1);
            _invoker.OnReturns("AttributeLineColour", (short)5);
            _invoker.OnReturns("AttributeFillOnColourEx", -16777216);
            _invoker.OnReturns("AttributeFillOffColourEx", -16777216);
            _invoker.OnReturns("AttributeLineOnColourEx", -16777216);
            _invoker.OnReturns("AttributeLineOffColourEx", -16777216);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Null(obj.FillColorValue);
                // Unassigned Ex slots fall back to the legacy palette read.
                Assert.NotNull(obj.LineColorValue);
                Assert.True(obj.LineColorValue.IsPalette);
                Assert.Equal(5, obj.LineColorValue.PaletteIndex);
            }
        }

        [Fact]
        public void ApplyMutationBatchDeleteSelectsAndDeletes()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("PageSelectObject", null);
            _invoker.OnReturns("PageDeleteObject", null);
            _invoker.OnReturns("PageSave", null);
            _invoker.OnThrows("PageSelectFirstObjectEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "delete_objects",
                        TargetAnimationNumbers = new List<int> { 11, 12 }
                    }
                });

                Assert.Equal(2, result.Results[0].AnimationNumbers.Count);
                Assert.Equal(2, _invoker.CallCount("PageSelectObject"));
                Assert.Equal(2, _invoker.CallCount("PageDeleteObject"));
                Assert.Equal(1, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void ApplyMutationBatchMidFailureCarriesAppliedIndexes()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "Home");
            _invoker.OnReturns("DrawRectangle", null);
            _invoker.OnThrows("DrawEllipse", DispEException, "ellipse boom");
            _invoker.OnReturns("AttributeAN", (short)55);
            _invoker.OnReturns("AttributeClass", "Square");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    () => bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation { Operation = "place_primitive", PrimitiveType = "rectangle", X = 1, Y = 2, Width = 10, Height = 10 },
                        new GraphicsPageMutation { Operation = "place_primitive", PrimitiveType = "ellipse", X = 3, Y = 4, Width = 10, Height = 10 },
                        new GraphicsPageMutation { Operation = "delete_objects", TargetAnimationNumbers = new List<int> { 9 } }
                    }));

                Assert.Equal(new List<int> { 0 }, ex.AppliedOperationIndexes);
                Assert.Equal(1, ex.FailedOperationIndex.Value);
                Assert.Equal("operations", ex.Phase);
                Assert.Equal(0, _invoker.CallCount("PageSave"));
            }
        }

        [Fact]
        public void CreateGraphicsPageBlankUsesPageNewAndPageSaveAs()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            object[] pageNewArgs = null;
            _invoker.On("PageNew", delegate(object[] args)
            {
                pageNewArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("PageSaveAs", null);
            _invoker.OnReturns("PageName", "NewPage");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.CreateGraphicsPage("qq", "NewPage", null, null, null);

                Assert.Equal(1, _invoker.CallCount("PageNew"));
                Assert.Equal(1, _invoker.CallCount("PageSaveAs"));
                // Phase P live evidence: empty-args blank PageNew throws
                // DISP_E_EXCEPTION in the embedded Builder; the help-
                // example Include/Standard/blank shape persists.
                Assert.Equal("Include", pageNewArgs[0]);
                Assert.Equal("Standard", pageNewArgs[1]);
                Assert.Equal("blank", pageNewArgs[2]);
                Assert.Equal((short)2, pageNewArgs[3]);
                Assert.Equal(true, pageNewArgs[4]);
                Assert.Equal(true, pageNewArgs[5]);
                Assert.True(bridge.VerifyActivePage("qq", "NewPage"));
            }
        }

        [Fact]
        public void CreateGraphicsPageFromStylePicksBlankTemplateViaLibraryEnumeration()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.On("LibraryFirstObject", delegate
            {
                return new ComInvocationResult(null, new object[] { null, null, null, "normal@XGA" });
            });
            _invoker.OnSequence("LibraryNextObject",
                delegate { return new ComInvocationResult(null, new object[] { "blank@XGA" }); },
                FakeComInvoker.Throws(DispEException));

            object[] pageNewArgs = null;
            _invoker.On("PageNew", delegate(object[] args)
            {
                pageNewArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("PageSaveAs", null);
            _invoker.OnReturns("PageName", "TemplatedPage");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.CreateGraphicsPage("qq", "TemplatedPage", "Include", "standard", null);

                Assert.Equal(1, _invoker.CallCount("LibraryFirstObject"));
                Assert.Equal(1, _invoker.CallCount("PageNew"));
                Assert.Equal("Include", pageNewArgs[0]);
                Assert.Equal("standard", pageNewArgs[1]);
                Assert.Equal("blank@XGA", pageNewArgs[2]);
                Assert.Equal((short)2, pageNewArgs[3]);
                Assert.Equal(true, pageNewArgs[4]);
                Assert.Equal(true, pageNewArgs[5]);
                Assert.Equal(1, _invoker.CallCount("PageSaveAs"));
            }
        }

        [Fact]
        public void CopyGraphicsPageUsesPageOpenThenPageSaveAs()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            object[] pageOpenArgs = null;
            object[] pageSaveAsArgs = null;
            _invoker.On("PageOpen", delegate(object[] args)
            {
                pageOpenArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.On("PageSaveAs", delegate(object[] args)
            {
                pageSaveAsArgs = args;
                return new ComInvocationResult(null, null);
            });
            _invoker.OnReturns("PageName", "CopyDst");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.CopyGraphicsPage("qq", "SrcPage", "CopyDst");

                Assert.Equal(1, _invoker.CallCount("PageOpen"));
                Assert.Equal(1, _invoker.CallCount("PageSaveAs"));
                Assert.Equal(0, _invoker.CallCount("PageNew"));
                Assert.Equal("qq", pageOpenArgs[0]);
                Assert.Equal("SrcPage", pageOpenArgs[1]);
                Assert.Equal("qq", pageSaveAsArgs[0]);
                Assert.Equal("CopyDst", pageSaveAsArgs[1]);
                IReadOnlyList<string> calls = _invoker.Calls;
                int openIndex = -1;
                int saveIndex = -1;
                for (int i = 0; i < calls.Count; i++)
                {
                    if (calls[i] == "PageOpen") openIndex = i;
                    if (calls[i] == "PageSaveAs") saveIndex = i;
                }

                Assert.True(openIndex >= 0 && saveIndex > openIndex, "PageOpen must precede PageSaveAs.");
                Assert.True(bridge.VerifyActivePage("qq", "CopyDst"));
            }
        }

        [Fact]
        public void CloseGraphicsPageClosesActivePageViaPageClose()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnSequence("PageName",
                delegate { return new ComInvocationResult("Home", null); },
                delegate { return new ComInvocationResult(string.Empty, null); });
            object[] pageCloseArgs = null;
            _invoker.On("PageClose", delegate(object[] args)
            {
                pageCloseArgs = args;
                return new ComInvocationResult(0, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.CloseGraphicsPage("qq", "Home");

                Assert.Equal(1, _invoker.CallCount("PageClose"));
                Assert.NotNull(pageCloseArgs);
                Assert.Empty(pageCloseArgs);
            }
        }

        [Fact]
        public void CloseGraphicsPageNotActiveIsNoOpWithoutPageClose()
        {
            _invoker.OnReturns("ProjectSelected", "qq");
            _invoker.OnReturns("PageName", "OtherPage");

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.CloseGraphicsPage("qq", "Home");

                Assert.Equal(0, _invoker.CallCount("PageClose"));
            }
        }

        [Fact]
        public void CreateGraphicsPageOnWrongProjectFailsMismatchWithoutPageNew()
        {
            _invoker.OnReturns("ProjectSelected", "Example");
            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                ToolException ex = Assert.Throws<ToolException>(
                    () => bridge.CreateGraphicsPage("qq", "NewPage", null, null, null));
                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, _invoker.CallCount("PageNew"));
                Assert.Equal(0, _invoker.CallCount("PageSaveAs"));
            }
        }

        [Fact]
        public void ProbeGenieSchemaWithLibraryReturnsValuesAndSource()
        {
            string directory = CreateTempProjectDir("mylib.ctl");
            try
            {
                _host.Projects["qq"] = directory;
                _invoker.OnReturns("ProjectSelected", "qq");
                _invoker.OnThrows("ProjectFirstInclude", DispEException);
                _invoker.OnSequence("LibraryObjectFirstPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { null, null, null, "Tag", "P1" }); });
                _invoker.OnSequence("LibraryObjectNextPropertyEx",
                    delegate { return new ComInvocationResult(null, new object[] { "MotorTag", "Pump01" }); },
                    FakeComInvoker.Throws(DispEException));

                using (GraphicsBuilderBridge bridge = CreateBridge())
                {
                    GenieSchema schema = bridge.ProbeGenieSchema("qq", "Motor1", "mylib");

                    Assert.Equal("mylib", schema.LibraryName);
                    Assert.Equal("qq", schema.SourceProject);
                    Assert.Equal(2, schema.Parameters.Count);
                    Assert.Equal("P1", schema.Parameters[0].DefaultValue);
                    Assert.Equal("Pump01", schema.Parameters[1].DefaultValue);
                    Assert.Equal(new[] { "Tag", "MotorTag" }, schema.SubstitutionParameters);
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void AttachOrLaunchRetriesTransientRpc0x800706BaAndSucceedsOnColdStart()
        {
            _host.GraphicsBuilderRunning = false;
            _invoker.BindThrows = true;
            _invoker.OnSequence("ProjectSelected",
                FakeComInvoker.Throws(unchecked((int)0x800706BA), "RPC server unavailable"),
                FakeComInvoker.Returns("qq"));

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.AttachOrLaunch("qq");

                Assert.True(bridge.SessionVerified);
                Assert.Equal(2, _invoker.CallCount("LaunchApplication"));
                Assert.Equal(2, _invoker.CallCount("ProjectSelected"));
            }
        }

        private static string CreateTempProjectDir(params string[] libraryFiles)
        {
            string directory = Path.Combine(Path.GetTempPath(), "citechmcp-bridge-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            foreach (string file in libraryFiles)
            {
                File.WriteAllBytes(Path.Combine(directory, file), new byte[0]);
            }

            return directory;
        }
    }
}
