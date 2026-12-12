using System.Collections.Generic;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// <c>diagnose_environment</c> through the dispatch boundary: resolved
    /// paths with per-path source tiers, version, Studio/Builder running
    /// states with the Studio-only <b>Studio Lockout</b> relevance, and
    /// discovered <b>Starter Projects</b>.
    /// </summary>
    public sealed class DiagnoseEnvironmentToolTests
    {
        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment();
        private readonly ToolRegistry _registry = new ToolRegistry();

        public DiagnoseEnvironmentToolTests()
        {
            _registry.Register(DiagnoseEnvironmentTool.CreateDefinition());
        }

        private ToolContext CreateContext()
        {
            return new ToolContext(_host, new FakeGraphicsBuilderBridge(), null);
        }

        private static Dictionary<string, object> AsDictionary(object value)
        {
            return Assert.IsType<Dictionary<string, object>>(value);
        }

        [Fact]
        public void DiagnoseReportsPathsWithSourceTierVersionProcessesAndStarters()
        {
            _host.CitectHome = @"D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2";
            _host.CitectHomeSource = PathResolutionSource.Registry;
            _host.UserRoot = @"D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User";
            _host.UserRootSource = PathResolutionSource.Registry;
            _host.CitectVersion = "8.20.0000";
            _host.StudioRunning = true;
            _host.GraphicsBuilderRunning = false;
            _host.Starters.Add(new StarterProject("Tab_Style_1_HD1080_titlebar", @"D:\ProgramData\AVEVA\Citect SCADA 2018 R2\Starter\Tab_Style_1_HD1080_titlebar.ctz"));

            ToolResult result = _registry.Dispatch("diagnose_environment", new Dictionary<string, object>(), CreateContext());

            Assert.True(result.Ok);
            Assert.Empty(result.Warnings);
            Dictionary<string, object> data = AsDictionary(result.Data);

            Dictionary<string, object> home = AsDictionary(data["citect_home"]);
            Assert.Equal(@"D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2", home["path"]);
            Assert.Equal("registry", home["source"]);

            Dictionary<string, object> userRoot = AsDictionary(data["user_root"]);
            Assert.Equal(@"D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User", userRoot["path"]);
            Assert.Equal("registry", userRoot["source"]);

            Assert.Equal("8.20.0000", data["citect_version"]);
            Assert.Equal(true, data["studio_running"]);
            Assert.Equal(false, data["graphics_builder_running"]);
            Assert.Equal(false, data["runtime_running"]);
            Assert.Equal(false, data["runtime_lockout_active"]);
            Assert.Equal(true, data["studio_lockout_active"]);
            Assert.Contains("Citect Studio (CitectIDE.exe) only", (string)data["studio_lockout_note"]);
            Assert.Contains("Graphics Builder", (string)data["studio_lockout_note"]);

            List<object> starters = Assert.IsType<List<object>>(data["starter_projects"]);
            Dictionary<string, object> starter = Assert.Single(starters) as Dictionary<string, object>;
            Assert.NotNull(starter);
            Assert.Equal("Tab_Style_1_HD1080_titlebar", starter["name"]);
        }

        [Fact]
        public void DiagnoseReportsNotFoundWithWarningsButStillSucceeds()
        {
            ToolResult result = _registry.Dispatch("diagnose_environment", new Dictionary<string, object>(), CreateContext());

            Assert.True(result.Ok);
            Assert.Equal(2, result.Warnings.Count);

            Dictionary<string, object> data = AsDictionary(result.Data);
            Dictionary<string, object> home = AsDictionary(data["citect_home"]);
            Assert.Null(home["path"]);
            Assert.Equal("not_found", home["source"]);
            Assert.Null(data["citect_version"]);
            Assert.Equal(false, data["studio_running"]);
            Assert.Equal(false, data["studio_lockout_active"]);
            Assert.Equal(false, data["runtime_running"]);
            Assert.Equal(false, data["runtime_lockout_active"]);
        }

        [Fact]
        public void DiagnoseReportsRuntimeRunningDistinctFromStudio()
        {
            _host.StudioRunning = false;
            _host.RuntimeRunning = true;

            ToolResult result = _registry.Dispatch("diagnose_environment", new Dictionary<string, object>(), CreateContext());

            Assert.True(result.Ok);
            Dictionary<string, object> data = AsDictionary(result.Data);
            Assert.Equal(true, data["runtime_running"]);
            Assert.Equal(true, data["runtime_lockout_active"]);
            Assert.Equal(false, data["studio_running"]);
            Assert.Equal(false, data["studio_lockout_active"]);
        }

        [Fact]
        public void DiagnoseDefinitionIsRegisteredOnceWithLockoutDescription()
        {
            ToolDefinition definition = Assert.Single(_registry.Definitions);
            Assert.Equal("diagnose_environment", definition.Name);
            Assert.Contains("Studio Lockout", definition.Description);
            Assert.Contains("Citect Studio only", definition.Description);
            Assert.Contains("runtime_running", definition.Description);
            Assert.Contains("Runtime Lockout", definition.Description);

            Dictionary<string, object> schema = AsDictionary(definition.InputSchema);
            Assert.Equal("object", schema["type"]);
        }

        [Fact]
        public void CliTierIsReportedVerbatim()
        {
            _host.CitectHome = @"C:\cli\home";
            _host.CitectHomeSource = PathResolutionSource.CliOverride;
            _host.CitectHomeSourceDetail = "CLI override --citect-home";
            _host.UserRoot = @"C:\cli\User";
            _host.UserRootSource = PathResolutionSource.CliOverride;

            ToolResult result = _registry.Dispatch("diagnose_environment", new Dictionary<string, object>(), CreateContext());

            Dictionary<string, object> data = AsDictionary(result.Data);
            Assert.Equal("cli", AsDictionary(data["citect_home"])["source"]);
            Assert.Equal("cli", AsDictionary(data["user_root"])["source"]);
        }
    }
}
