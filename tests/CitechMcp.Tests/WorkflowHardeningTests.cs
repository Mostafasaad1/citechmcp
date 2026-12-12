using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using CitechMcp.Core.Build;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Regression tests for the four MCP workflow-hardening fixes exposed by
    /// the live BoolDemoLive build:
    /// (1) Auto-ReIndex immediately after Core DBF writes when IndexRebuilder
    ///     is wired (eliminating post-graphics Studio Lockout deadlocks).
    /// (2) Cold-launch ProjectSelect settle-polling in GraphicsBuilderBridge
    ///     (eliminating first-call builder_project_mismatch races).
    /// (3) .ctt disk fallback in PickDefaultTemplateOnSta when COM Type=3
    ///     enumeration returns empty (style-only create_graphics_page).
    /// (4) Actionable ValidationFailed error when display_value is rejected
    ///     by a non-Text COM object class (e.g. SquareV3).
    /// </summary>
    public sealed class WorkflowHardeningTests : IDisposable
    {
        private const int DispEException = unchecked((int)0x80020009);

        private readonly string _root;

        public WorkflowHardeningTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpWorkflowHardening-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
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
                // Best-effort temp cleanup.
            }
        }

        [Fact]
        public void UpsertRecord_RebuildsIndexImmediately_WhenIndexRebuilderWired()
        {
            string projDir = Path.Combine(_root, "User", "DemoProj");
            string locksDir = Path.Combine(_root, "locks");
            string backupsDir = Path.Combine(_root, "backups");
            Directory.CreateDirectory(projDir);
            Directory.CreateDirectory(locksDir);
            Directory.CreateDirectory(backupsDir);

            string fixtureCluster = Path.Combine(LocateFixtureDirectory(), "cluster.DBF");
            File.Copy(fixtureCluster, Path.Combine(projDir, "cluster.DBF"), true);
            File.WriteAllBytes(Path.Combine(projDir, "cluster.NDX"), new byte[] { 1, 2, 3 });

            var host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = Path.Combine(_root, "User"),
                StudioRunning = false
            };
            host.Projects["DemoProj"] = projDir;

            var rebuilder = new FakeProjectIndexRebuilder();
            var context = new ToolContext(host, new FakeGraphicsBuilderBridge(), null)
            {
                LocksDirectoryOverride = locksDir,
                BackupsDirectoryOverride = backupsDir,
                IndexRebuilder = rebuilder
            };

            var registry = new ToolRegistry();
            registry.Register(UpsertRecordTool.CreateDefinition());

            ToolResult result = registry.Dispatch(
                "upsert_record",
                new Dictionary<string, object>
                {
                    { "project_name", "DemoProj" },
                    { "table", "cluster" },
                    { "record", new Dictionary<string, object> { { "NAME", "ClusterAutoIdx" } } }
                },
                context);

            Assert.True(result.Ok);
            Assert.Single(rebuilder.Requests);
            Assert.Equal("cluster.DBF", rebuilder.Requests[0].DbfFileName, ignoreCase: true);
            Assert.Equal("NAME", rebuilder.Requests[0].KeyColumn);
            Assert.True(File.Exists(Path.Combine(projDir, "cluster.NDX")));
            Assert.Equal(1024, new FileInfo(Path.Combine(projDir, "cluster.NDX")).Length);
        }

        [Fact]
        public void AttachOrLaunch_PollsUntilColdLaunchProjectSelectSettles()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker { BindThrows = true };
            int reads = 0;
            invoker.On("ProjectSelected", delegate
            {
                reads++;
                // Cold-launch Builder reports LASTDATABASE ("QQ") on initial
                // reads before ProjectSelect("BoolDemoLive") settles.
                string current = reads <= 3 ? "QQ" : "BoolDemoLive";
                return new ComInvocationResult(current, null);
            });
            invoker.OnReturns("ProjectSelect", null);

            using (var bridge = new GraphicsBuilderBridge(
                host,
                null,
                invoker,
                new StaComQueue(),
                null,
                delegate { return null; },
                null,
                null,
                null,
                null,
                null,
                null,
                TimeSpan.FromSeconds(5),
                10))
            {
                bridge.AttachOrLaunch("BoolDemoLive");
                Assert.True(invoker.Launched);
                Assert.True(bridge.SessionVerified);
                Assert.True(reads >= 4);
            }
        }

        [Fact]
        public void CreateGraphicsPage_StyleOnly_FallsBackToCttFileWhenType3Empty()
        {
            string includeDir = Path.Combine(_root, "Tab_Style_Include");
            Directory.CreateDirectory(includeDir);
            // NOTE: build control bytes via char concatenation — in a C# string
            // literal "\x02blank" would parse as hex escape 0x02B + "lank".
            string fakeCttText = ((char)0).ToString() + (char)1 + "normal@XGA"
                + (char)0 + (char)2 + "blank@XGA"
                + (char)0 + (char)3 + "blank@HD1080"
                + (char)0 + (char)4;
            byte[] fakeCtt = Encoding.ASCII.GetBytes(fakeCttText);
            File.WriteAllBytes(Path.Combine(includeDir, "tab_style_1.ctt"), fakeCtt);

            var host = new FakeCitectHostEnvironment();
            host.Projects["Tab_Style_Include"] = includeDir;

            var invoker = new FakeComInvoker();
            invoker.OnReturns("ProjectSelected", "BoolDemoLive");
            invoker.OnThrows("LibraryFirstObject", DispEException);

            object[] pageNewArgs = null;
            invoker.On("PageNew", delegate(object[] args)
            {
                pageNewArgs = args;
                return new ComInvocationResult(null, null);
            });
            invoker.OnReturns("PageSaveAs", null);
            invoker.OnReturns("PageName", "MainPage");

            using (var bridge = new GraphicsBuilderBridge(
                host,
                null,
                invoker,
                new StaComQueue(),
                null,
                delegate { return null; },
                null,
                null,
                null,
                null,
                null,
                null,
                TimeSpan.Zero))
            {
                bridge.CreateGraphicsPage("BoolDemoLive", "MainPage", "Tab_Style_Include", "tab_style_1", null);

                Assert.NotNull(pageNewArgs);
                Assert.Equal("Tab_Style_Include", pageNewArgs[0]);
                Assert.Equal("tab_style_1", pageNewArgs[1]);
                Assert.Equal("blank@HD1080", pageNewArgs[2]);
            }
        }

        /// <summary>
        /// Regression (ticket #41 live gate, ADR-0019 Spike B): SA-Style
        /// template names are dash-suffixed ("blank@-HD1080"), which the
        /// .ctt disk-fallback token regex originally missed entirely, so
        /// style-only create against situational_awareness.ctt found no
        /// templates. The dash is now optional in the token pattern.
        /// </summary>
        [Fact]
        public void CreateGraphicsPage_StyleOnly_FallsBackToDashSuffixedSaCttFileWhenType3Empty()
        {
            string includeDir = Path.Combine(_root, "SA_Include");
            Directory.CreateDirectory(includeDir);
            string fakeCttText = ((char)0).ToString() + (char)1 + "faceplate@-HD1080"
                + (char)0 + (char)2 + "blank@-HD1080"
                + (char)0 + (char)3 + "headerbar@-HD1080"
                + (char)0 + (char)4;
            byte[] fakeCtt = Encoding.ASCII.GetBytes(fakeCttText);
            File.WriteAllBytes(Path.Combine(includeDir, "situational_awareness.ctt"), fakeCtt);

            // Direct extraction proof (the exact lane PickDefaultTemplateOnSta
            // falls back to when COM Type=3 enumeration is empty/throws).
            List<string> extracted = GraphicsBuilderBridge.ExtractTemplatesFromCttBytes(fakeCtt);
            Assert.Contains("blank@-HD1080", extracted);
            Assert.Contains("faceplate@-HD1080", extracted);
            Assert.Equal("blank@-HD1080", GraphicsBuilderBridge.SelectPreferredTemplate(extracted));

            var host = new FakeCitectHostEnvironment();
            host.Projects["SA_Include"] = includeDir;

            var invoker = new FakeComInvoker();
            invoker.OnReturns("ProjectSelected", "ValveDemoV3");
            invoker.OnThrows("LibraryFirstObject", DispEException);

            object[] pageNewArgs = null;
            invoker.On("PageNew", delegate(object[] args)
            {
                pageNewArgs = args;
                return new ComInvocationResult(null, null);
            });
            invoker.OnReturns("PageSaveAs", null);
            invoker.OnReturns("PageName", "ValveMain");

            using (var bridge = new GraphicsBuilderBridge(
                host,
                null,
                invoker,
                new StaComQueue(),
                null,
                delegate { return null; },
                null,
                null,
                null,
                null,
                null,
                null,
                TimeSpan.Zero))
            {
                bridge.CreateGraphicsPage("ValveDemoV3", "ValveMain", "SA_Include", "situational_awareness", null);

                Assert.NotNull(pageNewArgs);
                Assert.Equal("SA_Include", pageNewArgs[0]);
                Assert.Equal("situational_awareness", pageNewArgs[1]);
                Assert.Equal("blank@-HD1080", pageNewArgs[2]);
            }
        }

        [Fact]
        public void SetProperties_DisplayValueRejectedBySquareV3_ReturnsValidationFailed()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker();
            invoker.OnReturns("ProjectSelected", "BoolDemoLive");
            invoker.OnReturns("PageName", "BoolDemo");
            invoker.OnReturns("PageSelectObject", null);
            invoker.OnReturns("AttributeClass", "SquareV3");
            invoker.OnThrows("PropertiesDisplayValuePut", DispEException, "DISP_E_EXCEPTION");

            using (var bridge = new GraphicsBuilderBridge(
                host,
                null,
                invoker,
                new StaComQueue(),
                null,
                delegate { return null; },
                null,
                null,
                null,
                null,
                null,
                null,
                TimeSpan.Zero))
            {
                var mutation = new GraphicsPageMutation
                {
                    Operation = "set_properties",
                    AnimationNumber = 4,
                    Properties = new Dictionary<string, object>
                    {
                        { "display_value", "Bool_PumpRun" }
                    }
                };

                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    () => bridge.ApplyMutationBatch("BoolDemoLive", "BoolDemo", new[] { mutation }));

                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Contains("SquareV3", ex.FailureMessage);
                Assert.Contains("display_value", ex.FailureMessage);
            }
        }
    }
}
