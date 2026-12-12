using System;
using System.Collections.Generic;
using System.IO;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #31 lifecycle wire shapes through the dispatch boundary
    /// against <see cref="FakeCtApiRuntimeBridge"/>: start success data,
    /// already-running/preflight/ini-switch/launch-failure mappings with
    /// frozen reasons and fact-carrying details, stop ownership refusals
    /// (not-owned/not-running/project-mismatch), argument validation and
    /// Project-not-found before bridge contact, and Runtime Write Gate
    /// independence (the context stays gate-closed throughout — ADR 0012
    /// scopes the gate to write/Cicode only). Ini byte-level behaviour is
    /// proven at the adapter seam in
    /// <c>RuntimeLifecycleAdapterTests</c> against temp ini files.
    /// Fully offline; no real process is launched.
    /// </summary>
    public sealed class RuntimeLifecycleToolTests : IDisposable
    {
        private readonly string _root;
        private readonly string _projectDirectory;
        private readonly FakeCtApiRuntimeBridge _bridge;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public RuntimeLifecycleToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpRuntimeLifecycleToolTests-" + Guid.NewGuid().ToString("N"));
            _projectDirectory = Path.Combine(_root, "User", "PumpDemoLive");
            Directory.CreateDirectory(_projectDirectory);

            _host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(_root, "User")
            };
            _host.Projects["PumpDemoLive"] = _projectDirectory;

            _bridge = new FakeCtApiRuntimeBridge();
            _registry = new ToolRegistry();
            _registry.Register(RuntimeStartTool.CreateDefinition());
            _registry.Register(RuntimeStopTool.CreateDefinition());
            _context = new ToolContext(_host, new FakeGraphicsBuilderBridge(), null)
            {
                RuntimeBridge = _bridge,
                RuntimeWritesAllowed = false
            };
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
            catch (Exception)
            {
                // Best-effort temp cleanup.
            }
        }

        private ToolResult Start(string projectName, bool? switchActiveProject = null)
        {
            var arguments = new Dictionary<string, object>();
            if (projectName != null)
            {
                arguments["project_name"] = projectName;
            }

            if (switchActiveProject.HasValue)
            {
                arguments["switch_active_project"] = switchActiveProject.Value;
            }

            return _registry.Dispatch(RuntimeStartTool.ToolName, arguments, _context);
        }

        private ToolResult Stop(string projectName = null)
        {
            var arguments = new Dictionary<string, object>();
            if (projectName != null)
            {
                arguments["project_name"] = projectName;
            }

            return _registry.Dispatch(RuntimeStopTool.ToolName, arguments, _context);
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> DetailsOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private RuntimeStartResult ScriptedStart(RuntimeStartOutcome outcome)
        {
            return new RuntimeStartResult
            {
                Outcome = outcome,
                ProjectName = "PumpDemoLive",
                ProjectDirectory = _projectDirectory,
                IniPath = Path.Combine(_root, "Config", "citect.ini"),
                IniSwitched = false,
                Backups = new List<string>(),
                Pids = new List<int>(),
                ObservedProcesses = new List<RuntimeServerProcess>(),
                Blockers = new List<string>()
            };
        }

        private RuntimeStopResult ScriptedStop(RuntimeStopOutcome outcome)
        {
            return new RuntimeStopResult
            {
                Outcome = outcome,
                ProjectName = null,
                OwnedProjectName = "PumpDemoLive",
                Pids = new List<int>(),
                ObservedProcesses = new List<RuntimeServerProcess>()
            };
        }

        // ------------------------------------------------------------------
        // runtime_start
        // ------------------------------------------------------------------

        [Fact]
        public void StartSuccessReturnsStartedDataAndForwardsRequestGateOff()
        {
            RuntimeStartResult scripted = ScriptedStart(RuntimeStartOutcome.Started);
            scripted.Pids = new List<int> { 4100, 4101 };
            scripted.LaunchedPid = 4100;
            scripted.AttemptedForm = "C:\\Fake\\Bin\\Citect32.exe -i\"C:\\Fake\\Config\\citect.ini\"";
            _bridge.StartResultToReturn = scripted;

            ToolResult result = Start("PumpDemoLive");

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["started"]);
            Assert.Equal("PumpDemoLive", data["project_name"]);
            Assert.Equal(new List<int> { 4100, 4101 }, data["pids"]);
            Assert.Equal(false, data["ini_switched"]);
            Assert.Equal(new List<string>(), data["backups"]);
            Assert.Equal(4100, data["launched_pid"]);

            // Gate independence: context is gate-closed, yet the bridge
            // was reached with the default (no-switch) request.
            Assert.False(_context.RuntimeWritesAllowed);
            Assert.Equal(1, _bridge.StartRuntimeCallCount);
            Assert.Equal("PumpDemoLive", _bridge.LastStartRequest.ProjectName);
            Assert.Equal(_projectDirectory, _bridge.LastStartRequest.ProjectDirectory);
            Assert.False(_bridge.LastStartRequest.SwitchActiveProject);
        }

        [Fact]
        public void StartSwitchTrueIsForwardedToBridge()
        {
            RuntimeStartResult scripted = ScriptedStart(RuntimeStartOutcome.Started);
            scripted.IniSwitched = true;
            scripted.Backups = new List<string> { @"C:\backups\PumpDemoLive\citect.ini.20261212-120000000.deadbeef.bak" };
            _bridge.StartResultToReturn = scripted;

            ToolResult result = Start("PumpDemoLive", switchActiveProject: true);

            Assert.True(result.Ok);
            Assert.Equal(true, DataOf(result)["ini_switched"]);
            Assert.Single(Assert.IsType<List<string>>(DataOf(result)["backups"]));
            Assert.True(_bridge.LastStartRequest.SwitchActiveProject);
        }

        [Fact]
        public void StartMissingProjectNameFailsValidationBeforeBridge()
        {
            ToolResult result = Start(null);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.StartRuntimeCallCount);
        }

        [Fact]
        public void StartInvalidProjectNameFailsValidationBeforeBridge()
        {
            ToolResult result = Start("../evil");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.StartRuntimeCallCount);
        }

        [Fact]
        public void StartNonBooleanSwitchFailsValidationBeforeBridge()
        {
            var arguments = new Dictionary<string, object>
            {
                { "project_name", "PumpDemoLive" },
                { "switch_active_project", "yes" }
            };

            ToolResult result = _registry.Dispatch(RuntimeStartTool.ToolName, arguments, _context);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.StartRuntimeCallCount);
        }

        [Fact]
        public void StartUnknownProjectIsNotFoundBeforeBridge()
        {
            ToolResult result = Start("GhostProject");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal(0, _bridge.StartRuntimeCallCount);
        }

        [Fact]
        public void StartAlreadyRunningMapsToRuntimeAlreadyRunning()
        {
            RuntimeStartResult scripted = ScriptedStart(RuntimeStartOutcome.AlreadyRunning);
            scripted.Pids = new List<int> { 7777 };
            scripted.ObservedProcesses = new List<RuntimeServerProcess>
            {
                new RuntimeServerProcess { ProcessName = "Citect32", ProcessId = 7777, WindowTitle = "PumpDemo" }
            };
            _bridge.StartResultToReturn = scripted;

            ToolResult result = Start("PumpDemoLive", switchActiveProject: true);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_already_running", details["reason"]);
            Assert.Equal(new List<int> { 7777 }, details["pids"]);
            Assert.Equal(false, details["ini_switched"]);
            Assert.Contains("already running", result.Error.Message);
        }

        [Fact]
        public void StartPreflightMapsToRuntimePreflightFailedWithBlockers()
        {
            RuntimeStartResult scripted = ScriptedStart(RuntimeStartOutcome.PreflightFailed);
            scripted.Blockers = new List<string> { "ini_run_mismatch" };
            scripted.IniRunValue = Path.Combine(_root, "User", "OtherProject");
            scripted.IniLastDatabaseValue = "OtherProject";
            _bridge.StartResultToReturn = scripted;

            ToolResult result = Start("PumpDemoLive");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_preflight_failed", details["reason"]);
            Assert.Equal(new List<string> { "ini_run_mismatch" }, details["blockers"]);
            Assert.Equal(scripted.IniRunValue, details["ini_run_value"]);
            Assert.Equal("OtherProject", details["ini_lastdatabase_value"]);
            Assert.Contains("switch_active_project:true", result.Error.Message);
            Assert.Contains("No citect.ini keys were modified", result.Error.Message);
        }

        [Fact]
        public void StartIniSwitchFailedMapsWithRestoredAndBackups()
        {
            RuntimeStartResult scripted = ScriptedStart(RuntimeStartOutcome.IniSwitchFailed);
            scripted.IniRestored = true;
            scripted.Backups = new List<string> { @"C:\backups\PumpDemoLive\citect.ini.20261212-120000000.deadbeef.bak" };
            scripted.LastError = "fake ini write failure";
            _bridge.StartResultToReturn = scripted;

            ToolResult result = Start("PumpDemoLive", switchActiveProject: true);

            Assert.False(result.Ok);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_ini_switch_failed", details["reason"]);
            Assert.Equal(true, details["ini_restored"]);
            Assert.Equal(false, details["ini_switched"]);
            Assert.Single(Assert.IsType<List<string>>(details["backups"]));
            Assert.Contains("restored", result.Error.Message);
        }

        [Fact]
        public void StartLaunchFailedReportsIniSwitchedFactAndStudioNextStep()
        {
            RuntimeStartResult scripted = ScriptedStart(RuntimeStartOutcome.LaunchFailed);
            scripted.IniSwitched = true;
            scripted.Backups = new List<string> { @"C:\backups\PumpDemoLive\citect.ini.20261212-120000000.deadbeef.bak" };
            scripted.AttemptedForm = "C:\\Fake\\Bin\\Citect32.exe -i\"C:\\Fake\\Config\\citect.ini\"";
            scripted.LaunchedPid = 4100;
            scripted.Pids = new List<int> { 4100 };
            scripted.LastError = "Runtime processes present but CtAPI connect not ready (gle=2).";
            _bridge.StartResultToReturn = scripted;

            ToolResult result = Start("PumpDemoLive", switchActiveProject: true);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_start_failed", details["reason"]);
            Assert.Equal(true, details["ini_switched"]);
            Assert.Equal(4100, details["launched_pid"]);
            Assert.Equal(new List<int> { 4100 }, details["pids"]);
            Assert.Contains("Citect Studio Run", result.Error.Message);
            Assert.Contains("did switch [CtEdit]RUN", result.Error.Message);
            Assert.Contains("pid 4100", result.Error.Message);
        }

        // ------------------------------------------------------------------
        // runtime_stop
        // ------------------------------------------------------------------

        [Fact]
        public void StopSuccessReturnsStoppedDataGateOff()
        {
            RuntimeStopResult scripted = ScriptedStop(RuntimeStopOutcome.Stopped);
            scripted.Pids = new List<int> { 4100, 4101 };
            _bridge.StopResultToReturn = scripted;

            ToolResult result = Stop();

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["stopped"]);
            Assert.Equal("PumpDemoLive", data["project_name"]);
            Assert.Equal(new List<int> { 4100, 4101 }, data["pids"]);
            Assert.False(_context.RuntimeWritesAllowed);
            Assert.Equal(1, _bridge.StopRuntimeCallCount);
            Assert.Null(_bridge.LastStopProjectName);
        }

        [Fact]
        public void StopForeignRefusedRuntimeNotOwnedWithManualMessage()
        {
            RuntimeStopResult scripted = ScriptedStop(RuntimeStopOutcome.NotOwned);
            scripted.OwnedProjectName = null;
            scripted.Pids = new List<int> { 8888 };
            scripted.ObservedProcesses = new List<RuntimeServerProcess>
            {
                new RuntimeServerProcess { ProcessName = "Citect32", ProcessId = 8888, WindowTitle = "PumpDemo" }
            };
            _bridge.StopResultToReturn = scripted;

            ToolResult result = Stop();

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_not_owned", details["reason"]);
            Assert.Contains("Stop manually started Runtimes yourself", result.Error.Message);
            Assert.Contains("RuntimeManager", result.Error.Message);
        }

        [Fact]
        public void StopNoneRunningMapsToRuntimeNotRunning()
        {
            _bridge.StopResultToReturn = ScriptedStop(RuntimeStopOutcome.NotRunning);

            ToolResult result = Stop("PumpDemoLive");

            Assert.False(result.Ok);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_not_running", details["reason"]);
            Assert.Equal("PumpDemoLive", details["project_name"]);
        }

        [Fact]
        public void StopProjectMismatchListsOwnedProject()
        {
            RuntimeStopResult scripted = ScriptedStop(RuntimeStopOutcome.ProjectMismatch);
            scripted.ProjectName = "OtherProject";
            scripted.Pids = new List<int> { 4100 };
            _bridge.StopResultToReturn = scripted;

            ToolResult result = Stop("OtherProject");

            Assert.False(result.Ok);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_project_mismatch", details["reason"]);
            Assert.Equal("PumpDemoLive", details["owned_project_name"]);
            Assert.Equal("OtherProject", details["project_name"]);
        }

        [Fact]
        public void StopFailedMapsToRuntimeStopFailed()
        {
            RuntimeStopResult scripted = ScriptedStop(RuntimeStopOutcome.StopFailed);
            scripted.Pids = new List<int> { 4100 };
            scripted.LastError = "Owned PIDs still running after graceful close and force kill: 4100.";
            _bridge.StopResultToReturn = scripted;

            ToolResult result = Stop();

            Assert.False(result.Ok);
            Dictionary<string, object> details = DetailsOf(result);
            Assert.Equal("runtime_stop_failed", details["reason"]);
            Assert.Equal(new List<int> { 4100 }, details["pids"]);
            Assert.Contains("4100", (string)details["last_error"]);
        }

        [Fact]
        public void StopInvalidProjectNameFailsValidationBeforeBridge()
        {
            ToolResult result = Stop("a/b");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal(0, _bridge.StopRuntimeCallCount);
        }
    }
}
