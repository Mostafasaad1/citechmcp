using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CitechMcp.Core.Build;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;

using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Server.Runtime;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Issue #82 (V4.1, ADR-0025 Probes 2/3/4): compile_project(force_full),
    /// runtime_start(accept_demo_mode) and select_builder_project, all
    /// offline against fakes (no Citect Studio/Builder/Runtime ever
    /// launched; temp directories only).
    /// </summary>
    public sealed class BuilderRuntimeErgonomicsTests : IDisposable
    {
        private const string Project = "PackProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _graphics;
        private readonly FakeCtApiRuntimeBridge _runtime;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public BuilderRuntimeErgonomicsTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpBuilderRuntimeTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _projectDirectory = Path.Combine(_userRoot, Project);
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            WriteDbf(Path.Combine(_projectDirectory, "VARIABLE.DBF"),
                new[] { "NAME", "TYPE" }, new[] { 'C', 'C' }, new[] { 20, 8 },
                new object[] { false, "PumpRun", "REAL" });
            WriteDbf(Path.Combine(_projectDirectory, "UNITS.DBF"),
                new[] { "NAME" }, new[] { 'C' }, new[] { 20 },
                new object[] { false, "Dev1" });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "VARIABLE.NDX"), new byte[] { 9 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "PROJECT.CIT"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "PAGES.DBF"), new byte[] { 4, 5 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[Project] = _projectDirectory;

            _graphics = new FakeGraphicsBuilderBridge();
            _runtime = new FakeCtApiRuntimeBridge();

            _registry = new ToolRegistry();
            _registry.Register(CompileProjectTool.CreateDefinition());
            _registry.Register(RuntimeStartTool.CreateDefinition());
            _registry.Register(SelectBuilderProjectTool.CreateDefinition());

            _context = new ToolContext(_host, _graphics, null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory,
                RuntimeBridge = _runtime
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
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        // --------------------------------------------------------------
        // compile_project(force_full) — ADR-0025 Probe 2
        // --------------------------------------------------------------

        private void WriteEmptyOldErrlog()
        {
            string errlogPath = Path.Combine(_projectDirectory, "errlog.DBF");
            WriteDbf(errlogPath,
                new[] { "E_TYPE", "E_REC", "E_PAGE", "E_FIELD", "E_TABLE", "E_ERROR", "E_CONTEXT", "E_TAG" },
                new[] { 'C', 'C', 'C', 'C', 'C', 'C', 'C', 'C' },
                new[] { 8, 6, 64, 16, 240, 96, 240, 64 });
            File.SetLastWriteTimeUtc(errlogPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        [Fact]
        public void Compile_ForceFullTrue_DeletesOnlyRootRdb_Recreates_CountsAndSucceedsWithUnchangedEmptyErrlog()
        {
            WriteEmptyOldErrlog();
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_UNITS.rdb"), new byte[] { 1 });
            string nested = Path.Combine(_projectDirectory, "SubDir");
            Directory.CreateDirectory(nested);
            File.WriteAllBytes(Path.Combine(nested, "nested.RDB"), new byte[] { 1 });
            byte[] pagesBefore = File.ReadAllBytes(Path.Combine(_projectDirectory, "PAGES.DBF"));

            _graphics.OnProjectCompile = delegate
            {
                // CtCmp32 on a clean full compile leaves a 0-row Errlog.dbf
                // untouched (Probe 2) but regenerates the .RDB binaries.
                File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 2, 2 });
                File.WriteAllBytes(Path.Combine(_projectDirectory, "_UNITS.RDB"), new byte[] { 2, 2 });
            };
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(true, data["force_full"]);
            Assert.Equal(true, data["force_full_applied"]);
            Assert.Equal(2, data["rdb_count"]);
            Assert.Equal(2, data["deleted_rdb_count"]);
            Assert.Equal(0, data["diagnostic_count"]);
            Assert.Empty(Assert.IsType<List<object>>(data["diagnostics"]));
            Assert.True(_graphics.LastCompileForceFull);

            // Only root *.RDB were deleted/recreated; everything else survives.
            Assert.True(File.Exists(Path.Combine(nested, "nested.RDB")));
            Assert.Equal(pagesBefore, File.ReadAllBytes(Path.Combine(_projectDirectory, "PAGES.DBF")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "VARIABLE.DBF")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "VARIABLE.NDX")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "PROJECT.CIT")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "errlog.DBF")));
        }

        [Fact]
        public void Compile_ForceFullOmitted_ReportsRdbCountAndNeverDeletes()
        {
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(false, data["force_full"]);
            Assert.Equal(1, data["rdb_count"]);
            Assert.Equal(0, data["deleted_rdb_count"]);
            Assert.False(_graphics.LastCompileForceFull);
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "_VARIABLE.RDB")));
        }

        [Fact]
        public void Compile_ForceFullTrue_NoRdbEmitted_FailsSuccessWithReason()
        {
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["success"]);
            Assert.Equal(0, data["rdb_count"]);
            Assert.Equal(1, data["deleted_rdb_count"]);
            Assert.Equal("force_full_no_rdb_emitted", data["reason"]);
            Assert.Contains(data["diagnostics"] as List<object>,
                row => ((Dictionary<string, object>)row)["message"].ToString().IndexOf(".RDB", StringComparison.Ordinal) >= 0);
            Assert.False(File.Exists(Path.Combine(_projectDirectory, "_VARIABLE.RDB")));
        }

        [Fact]
        public void Compile_ForceFullTrue_StudioRunning_BlocksBeforeDeletingRdbOrBridge()
        {
            _host.StudioRunning = true;
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "_VARIABLE.RDB")));
        }

        [Fact]
        public void Compile_ForceFullTrue_RuntimeRunning_BlocksBeforeDeletingRdbOrBridge()
        {
            _host.RuntimeRunning = true;
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.False(result.Ok);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "_VARIABLE.RDB")));
        }

        // Issue #83 live-gate hardening: Compile dispatches through the
        // resident Graphics Builder, whose CitectIDE Project Editor
        // companion must not read as an independent Studio (plain
        // IsCitectStudioRunning probe made pack_first/force_full
        // unreachable live). Independent Studio still blocks.

        [Fact]
        public void Compile_ForceFullTrue_BuilderCompanionStudio_DoesNotBlock()
        {
            _host.StudioRunning = true;
            _host.StudioIsGraphicsBuilderCompanion = true;
            _host.GraphicsBuilderRunning = true;
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });
            _graphics.OnProjectCompile = delegate
            {
                File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 2, 2 });
            };
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(true, data["force_full_applied"]);
            Assert.Equal(1, data["deleted_rdb_count"]);
            Assert.Equal(1, data["rdb_count"]);
            Assert.True(_graphics.LastCompileForceFull);
        }

        // Issue #83 follow-on (live run 5/6 evidence): in the
        // Studio-first shape the CitectIDE is the Builder's parent, so
        // the companion probe alone still counts it independent — but
        // that resident Builder is the very session the compile
        // dispatches through. Verified-selected Builder passes
        // (before any pack/.RDB side effect); any other selected
        // project blocks.

        [Fact]
        public void Compile_ForceFullTrue_StudioFirstBuilderVerifiedSelected_DoesNotBlock()
        {
            _host.StudioRunning = true;
            _host.StudioIsGraphicsBuilderCompanion = false;
            _host.GraphicsBuilderRunning = true;
            _graphics.ActiveProject = Project;
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });
            _graphics.OnProjectCompile = delegate
            {
                File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 2, 2 });
            };
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(1, data["deleted_rdb_count"]);
            Assert.Equal(1, data["rdb_count"]);
        }

        [Fact]
        public void Compile_ForceFullTrue_StudioRunningBuilderOnOtherProject_StillBlocks()
        {
            _host.StudioRunning = true;
            _host.StudioIsGraphicsBuilderCompanion = false;
            _host.GraphicsBuilderRunning = true;
            _graphics.ActiveProject = "OtherProj";
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "_VARIABLE.RDB")));
        }

        [Fact]
        public void Compile_PackFirstTrue_IndependentStudio_StillBlocksBeforeBridge()
        {
            _host.StudioRunning = true;
            _host.StudioIsGraphicsBuilderCompanion = false;
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "pack_first", true }, { "force_full", true } });

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "_VARIABLE.RDB")));
        }

        [Fact]
        public void Compile_PackFirstTrue_StudioFirstBuilderVerifiedSelected_StillBlocksStudioLockout()
        {
            _host.StudioRunning = true;
            _host.StudioIsGraphicsBuilderCompanion = false;
            _host.GraphicsBuilderRunning = true;
            _graphics.ActiveProject = Project;
            File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 1 });

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "pack_first", true }, { "force_full", true } });

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "_VARIABLE.RDB")));
        }

        [Fact]
        public void Compile_ForceFullTrue_BlockingErrlogDiagnostics_StillFailsEvenWithRdb()
        {
            string errlogPath = Path.Combine(_projectDirectory, "errlog.DBF");
            WriteDbf(errlogPath,
                new[] { "E_TYPE", "E_REC", "E_PAGE", "E_FIELD", "E_TABLE", "E_ERROR", "E_CONTEXT", "E_TAG" },
                new[] { 'C', 'C', 'C', 'C', 'C', 'C', 'C', 'C' },
                new[] { 8, 6, 64, 16, 240, 96, 240, 64 },
                new object[] { false, "ERROR", "1", "LivePage17", "UNIT", "VARIABLE", "E2010 Primary IO device not found", "{LivePage17}", "PumpRun" });
            File.SetLastWriteTimeUtc(errlogPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            _graphics.OnProjectCompile = delegate
            {
                Thread.Sleep(15);
                File.SetLastWriteTimeUtc(errlogPath, DateTime.UtcNow);
                File.WriteAllBytes(Path.Combine(_projectDirectory, "_VARIABLE.RDB"), new byte[] { 2 });
            };

            ToolResult result = Dispatch("compile_project",
                new Dictionary<string, object> { { "project_name", Project }, { "force_full", true } });

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["success"]);
            Assert.Equal(1, data["rdb_count"]);
            Assert.Contains(Assert.IsType<List<object>>(data["diagnostics"]), row => ((Dictionary<string, object>)row)["code"].ToString() == "E2010");
        }

        // --------------------------------------------------------------
        // runtime_start(accept_demo_mode) — tool layer (Probe 4)
        // --------------------------------------------------------------

        private RuntimeStartResult StartedResult(bool demoModeAccepted)
        {
            return new RuntimeStartResult
            {
                Outcome = RuntimeStartOutcome.Started,
                ProjectName = Project,
                ProjectDirectory = _projectDirectory,
                DemoModeAccepted = demoModeAccepted,
                Backups = new List<string>(),
                Pids = new List<int>(),
                ObservedProcesses = new List<RuntimeServerProcess>(),
                Blockers = new List<string>()
            };
        }

        [Fact]
        public void RuntimeStart_AcceptDemoModeOmitted_DefaultsFalseInRequestAndResponse()
        {
            _runtime.StartResultToReturn = StartedResult(false);

            ToolResult result = Dispatch("runtime_start", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["started"]);
            Assert.Equal(false, data["demo_mode_accepted"]);
            Assert.NotNull(_runtime.LastStartRequest);
            Assert.False(_runtime.LastStartRequest.AcceptDemoMode);
        }

        [Fact]
        public void RuntimeStart_AcceptDemoModeTrue_PassesThroughAndReportsAccepted()
        {
            _runtime.StartResultToReturn = StartedResult(true);

            ToolResult result = Dispatch("runtime_start",
                new Dictionary<string, object> { { "project_name", Project }, { "accept_demo_mode", true } });

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["demo_mode_accepted"]);
            Assert.True(_runtime.LastStartRequest.AcceptDemoMode);
        }

        [Fact]
        public void RuntimeStart_FailureDetailsAlwaysIncludeDemoModeAccepted()
        {
            _runtime.StartResultToReturn = new RuntimeStartResult
            {
                Outcome = RuntimeStartOutcome.LaunchFailed,
                ProjectName = Project,
                ProjectDirectory = _projectDirectory,
                AttemptedForm = "Citect32.exe -i\"x.ini\"",
                LastError = "no connect",
                DemoModeAccepted = false,
                Backups = new List<string>(),
                Pids = new List<int>(),
                ObservedProcesses = new List<RuntimeServerProcess>(),
                Blockers = new List<string>()
            };

            ToolResult result = Dispatch("runtime_start",
                new Dictionary<string, object> { { "project_name", Project }, { "accept_demo_mode", true } });

            Assert.False(result.Ok);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("runtime_start_failed", details["reason"]);
            Assert.Equal(false, details["demo_mode_accepted"]);
            Assert.True(_runtime.LastStartRequest.AcceptDemoMode);
        }

        [Fact]
        public void RuntimeStart_UnexpectedModalFailure_CarriesCapturedModalDetails()
        {
            DemoModeModalSnapshot negative = NegativeControlModal();
            _runtime.StartResultToReturn = new RuntimeStartResult
            {
                Outcome = RuntimeStartOutcome.LaunchFailed,
                ProjectName = Project,
                ProjectDirectory = _projectDirectory,
                AttemptedForm = "Citect32.exe -i\"x.ini\"",
                LastError = "Unexpected modal dialog on owned Runtime pid 4102 was never clicked.",
                DemoModeAccepted = false,
                UnexpectedDemoModeModal = negative,
                Backups = new List<string>(),
                Pids = new List<int> { 4102 },
                ObservedProcesses = new List<RuntimeServerProcess>(),
                Blockers = new List<string>()
            };

            ToolResult result = Dispatch("runtime_start",
                new Dictionary<string, object> { { "project_name", Project }, { "accept_demo_mode", true } });

            Assert.False(result.Ok);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("runtime_start_failed", details["reason"]);
            Assert.Equal(false, details["demo_mode_accepted"]);
            Dictionary<string, object> modal = Assert.IsType<Dictionary<string, object>>(details["unexpected_modal"]);
            Assert.Equal("#32770", modal["class_name"]);
            Assert.Equal("Error", modal["title"]);
            Assert.Contains("Address 0 already used", modal["text"].ToString());
            Assert.Equal(4102, modal["pid"]);
        }

        internal static DemoModeModalSnapshot DemoModeModal()
        {
            return new DemoModeModalSnapshot
            {
                OwnerPid = 4101,
                ClassName = "#32770",
                Title = "Error",
                IsVisible = true,
                Controls = new List<DemoModeModalControl>
                {
                    new DemoModeModalControl { ClassName = "Button", Text = "OK", ControlId = 1 },
                    new DemoModeModalControl { ClassName = "Button", Text = "Cancel", ControlId = 2 },
                    new DemoModeModalControl { ClassName = "Static", Text = "", ControlId = 20 },
                    new DemoModeModalControl { ClassName = "Static", Text = "No protection key found\nPress OK to run in Demo Mode?", ControlId = 65535 }
                }
            };
        }

        internal static DemoModeModalSnapshot NegativeControlModal()
        {
            return new DemoModeModalSnapshot
            {
                OwnerPid = 4102,
                ClassName = "#32770",
                Title = "Error",
                IsVisible = true,
                Controls = new List<DemoModeModalControl>
                {
                    new DemoModeModalControl { ClassName = "Button", Text = "OK", ControlId = 2 },
                    new DemoModeModalControl { ClassName = "Static", Text = "Address 0 already used\r\n", ControlId = 65535 }
                }
            };
        }

        // --------------------------------------------------------------
        // Demo Mode matcher (pure, Probe 4 strict signature)
        // --------------------------------------------------------------

        [Fact]
        public void DemoModeMatcher_ExactProbe4Modal_MatchesAndFindsOkCtrl1()
        {
            DemoModeModalSnapshot modal = DemoModeModal();
            Assert.True(DemoModeModalMatcher.IsDemoModeModal(modal));
            DemoModeModalControl ok = DemoModeModalMatcher.FindDemoModeOkButton(modal.Controls);
            Assert.NotNull(ok);
            Assert.Equal(1, ok.ControlId);
            Assert.Equal("OK", ok.Text);
        }

        [Fact]
        public void DemoModeMatcher_NegativeControlAddressAlreadyUsed_NeverMatches()
        {
            DemoModeModalSnapshot modal = NegativeControlModal();
            Assert.False(DemoModeModalMatcher.IsDemoModeModal(modal));
            Assert.Null(DemoModeModalMatcher.FindDemoModeOkButton(modal.Controls));
        }

        [Theory]
        [InlineData("#32770", "Error", true, "No protection key found\nPress OK to run in Demo Mode?", "OK", 1, true)]
        [InlineData("#32771", "Error", true, "No protection key found\nPress OK to run in Demo Mode?", "OK", 1, false)]
        [InlineData("#32770", "Warning", true, "No protection key found\nPress OK to run in Demo Mode?", "OK", 1, false)]
        [InlineData("#32770", "Error", false, "No protection key found\nPress OK to run in Demo Mode?", "OK", 1, false)]
        [InlineData("#32770", "Error", true, "No protection key found", "OK", 1, false)]
        [InlineData("#32770", "Error", true, "Press OK to run in Demo Mode?", "OK", 1, false)]
        [InlineData("#32770", "Error", true, "No protection key found\nPress OK to run in Demo Mode?", "OK", 2, false)]
        [InlineData("#32770", "Error", true, "No protection key found\nPress OK to run in Demo Mode?", "Cancel", 1, false)]
        [InlineData("#32770", "error", true, "no protection key FOUND - demo mode", "&OK", 1, true)]
        public void DemoModeMatcher_StrictSignatureMatrix(string className, string title, bool visible, string staticText, string buttonText, int buttonId, bool expected)
        {
            var modal = new DemoModeModalSnapshot
            {
                OwnerPid = 4101,
                ClassName = className,
                Title = title,
                IsVisible = visible,
                Controls = new List<DemoModeModalControl>
                {
                    new DemoModeModalControl { ClassName = "Button", Text = buttonText, ControlId = buttonId },
                    new DemoModeModalControl { ClassName = "Static", Text = staticText, ControlId = 65535 }
                }
            };

            Assert.Equal(expected, DemoModeModalMatcher.IsDemoModeModal(modal));
            // The button finder is only the button component of the
            // signature: it returns an OK/ID-1 button even when the
            // overall modal fails on class/title/visibility/static
            // (the production handler gates the click on
            // IsDemoModeModal first). It is null exactly when the
            // button itself is not OK with control ID 1.
            bool buttonQualifies = buttonId == 1
                && string.Equals(buttonText.Replace("&", string.Empty).Trim(), "OK", StringComparison.OrdinalIgnoreCase);
            if (buttonQualifies)
            {
                Assert.NotNull(DemoModeModalMatcher.FindDemoModeOkButton(modal.Controls));
            }
            else
            {
                Assert.Null(DemoModeModalMatcher.FindDemoModeOkButton(modal.Controls));
            }
        }

        [Fact]
        public void DemoModeMatcher_SplitStaticPhrasesAcrossControls_DoesNotMatch()
        {
            var modal = new DemoModeModalSnapshot
            {
                OwnerPid = 4101,
                ClassName = "#32770",
                Title = "Error",
                IsVisible = true,
                Controls = new List<DemoModeModalControl>
                {
                    new DemoModeModalControl { ClassName = "Button", Text = "OK", ControlId = 1 },
                    new DemoModeModalControl { ClassName = "Static", Text = "No protection key found", ControlId = 65535 },
                    new DemoModeModalControl { ClassName = "Static", Text = "Demo Mode", ControlId = 65534 }
                }
            };

            Assert.False(DemoModeModalMatcher.IsDemoModeModal(modal));
        }

        // --------------------------------------------------------------
        // Compiler "Nothing to compile" Yes fallback (pure, Probe 2)
        // --------------------------------------------------------------

        private static ModalDialogWatchdog.DialogControlInfo Ctrl(string className, string text, int id, int hwnd)
        {
            return new ModalDialogWatchdog.DialogControlInfo
            {
                Hwnd = new IntPtr(hwnd),
                ClassName = className,
                Text = text,
                ControlId = id
            };
        }

        private static List<ModalDialogWatchdog.DialogControlInfo> NothingToCompileControls()
        {
            return new List<ModalDialogWatchdog.DialogControlInfo>
            {
                Ctrl("Button", "&Yes", 6, 601),
                Ctrl("Button", "&No", 7, 602),
                Ctrl("Static", "Nothing to compile.\nDo you still want to compile anyway?", 65535, 603)
            };
        }

        [Fact]
        public void NothingToCompile_ExactProbe2Modal_MatchesYesCtrl6Only()
        {
            List<ModalDialogWatchdog.DialogControlInfo> controls = NothingToCompileControls();
            Assert.True(ModalDialogWatchdog.IsNothingToCompileModal("#32770", "Citect Compiler", controls));
            IntPtr? yes = ModalDialogWatchdog.FindNothingToCompileYesButton(controls);
            Assert.Equal(new IntPtr(601), yes);
            Assert.NotEqual(new IntPtr(602), yes);
        }

        [Theory]
        [InlineData("#32771", "Citect Compiler", true)]
        [InlineData("#32770", "Compiler", true)]
        [InlineData("#32770", "Citect Compiler", false)]
        public void NothingToCompile_WrongClassOrTitleOrStatic_DoesNotMatch(string className, string title, bool hasStatic)
        {
            List<ModalDialogWatchdog.DialogControlInfo> controls = NothingToCompileControls();
            if (!hasStatic)
            {
                controls[2] = Ctrl("Static", "Something else entirely", 65535, 603);
            }

            Assert.False(ModalDialogWatchdog.IsNothingToCompileModal(className, title, controls));
        }

        [Fact]
        public void NothingToCompile_NoButtonNeverReturnedAsYes()
        {
            var controls = new List<ModalDialogWatchdog.DialogControlInfo>
            {
                Ctrl("Button", "&No", 6, 700),
                Ctrl("Button", "&Yes", 7, 701),
                Ctrl("Static", "Nothing to compile. Do you still want to compile anyway?", 65535, 702)
            };

            Assert.Null(ModalDialogWatchdog.FindNothingToCompileYesButton(controls));
            Assert.False(ModalDialogWatchdog.IsNothingToCompileModal("#32770", "Citect Compiler", controls));
        }

        // --------------------------------------------------------------
        // runtime_start adapter lane with scripted demo handler
        // --------------------------------------------------------------

        private sealed class ScriptedDemoModeModalHandler : IDemoModeModalHandler
        {
            public readonly Queue<DemoModeModalHandlingResult> Results = new Queue<DemoModeModalHandlingResult>();
            public readonly List<List<int>> SeenOwnedPids = new List<List<int>>();

            public int CallCount
            {
                get { return SeenOwnedPids.Count; }
            }

            public DemoModeModalHandlingResult InspectAndHandle(IReadOnlyList<int> ownedPids)
            {
                SeenOwnedPids.Add(ownedPids != null ? new List<int>(ownedPids) : new List<int>());
                return Results.Count > 0 ? Results.Dequeue() : new DemoModeModalHandlingResult();
            }
        }

        private CtApiRuntimeAdapter CreateLifecycleAdapter(
            FakeNativeCtApi native, FakeRuntimeProcessRunner runner, IDemoModeModalHandler demoHandler)
        {
            string iniPath = Path.Combine(_root, "Config", "citect.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(iniPath));
            string otherDir = Path.Combine(_root, "User", "OtherProject");
            Directory.CreateDirectory(otherDir);
            File.WriteAllBytes(iniPath, Encoding.Default.GetBytes(
                "[CtEdit]\r\nUSER=" + _userRoot + "\r\nRUN=" + otherDir + "\r\nLASTDATABASE=OtherProject\r\n"));

            var options = new RuntimeLifecycleOptions
            {
                ProcessRunner = runner,
                IniStore = new FakeCitectIniStore(iniPath),
                BackupsRootProvider = delegate { return _backupsDirectory; },
                Citect32ExePathProvider = delegate { return @"C:\FakeCitect\Bin\Citect32.exe"; },
                StartPollTimeout = TimeSpan.FromMilliseconds(400),
                StartPollInterval = TimeSpan.FromMilliseconds(10),
                StopGracefulTimeout = TimeSpan.FromMilliseconds(250),
                StopForceTimeout = TimeSpan.FromMilliseconds(250),
                StopPollInterval = TimeSpan.FromMilliseconds(10),
                DemoModeModalHandler = demoHandler
            };
            return new CtApiRuntimeAdapter(null, null, native, null, runner.ProbeLive, null, false, options);
        }

        private RuntimeStartRequest AdapterRequest(bool acceptDemoMode)
        {
            return new RuntimeStartRequest
            {
                ProjectName = Project,
                ProjectDirectory = _projectDirectory,
                SwitchActiveProject = true,
                AcceptDemoMode = acceptDemoMode
            };
        }

        [Fact]
        public void Adapter_AcceptDemoModeTrue_HandlerAccepts_StartSucceedsDemoAcceptedOwnedPidsOnly()
        {
            var handler = new ScriptedDemoModeModalHandler();
            handler.Results.Enqueue(new DemoModeModalHandlingResult { DemoModeAccepted = true });
            var runner = new FakeRuntimeProcessRunner();

            using (CtApiRuntimeAdapter adapter =
                CreateLifecycleAdapter(new FakeNativeCtApi(), runner, handler))
            {
                RuntimeStartResult result = adapter.StartRuntime(AdapterRequest(true));

                Assert.Equal(RuntimeStartOutcome.Started, result.Outcome);
                Assert.True(result.DemoModeAccepted);
                Assert.True(handler.CallCount >= 1);
                List<int> seen = handler.SeenOwnedPids[0];
                Assert.Contains(runner.LaunchedPid.Value, seen);
                Assert.Equal(2, seen.Count);
                Assert.DoesNotContain(9999, seen);
            }
        }

        [Fact]
        public void Adapter_AcceptDemoModeFalse_HandlerNeverConsulted()
        {
            var handler = new ScriptedDemoModeModalHandler();
            handler.Results.Enqueue(new DemoModeModalHandlingResult { DemoModeAccepted = true });
            var runner = new FakeRuntimeProcessRunner();

            using (CtApiRuntimeAdapter adapter =
                CreateLifecycleAdapter(new FakeNativeCtApi(), runner, handler))
            {
                RuntimeStartResult result = adapter.StartRuntime(AdapterRequest(false));

                Assert.Equal(RuntimeStartOutcome.Started, result.Outcome);
                Assert.False(result.DemoModeAccepted);
                Assert.Equal(0, handler.CallCount);
            }
        }

        [Fact]
        public void Adapter_UnexpectedOwnedModal_FailsLaunchHonestlyWithoutAcceptance()
        {
            var handler = new ScriptedDemoModeModalHandler();
            DemoModeModalSnapshot negative = NegativeControlModal();
            handler.Results.Enqueue(new DemoModeModalHandlingResult
            {
                DemoModeAccepted = false,
                UnexpectedModal = negative
            });
            var runner = new FakeRuntimeProcessRunner();

            using (CtApiRuntimeAdapter adapter =
                CreateLifecycleAdapter(new FakeNativeCtApi(), runner, handler))
            {
                RuntimeStartResult result = adapter.StartRuntime(AdapterRequest(true));

                Assert.Equal(RuntimeStartOutcome.LaunchFailed, result.Outcome);
                Assert.False(result.DemoModeAccepted);
                Assert.NotNull(result.UnexpectedDemoModeModal);
                Assert.Equal("Error", result.UnexpectedDemoModeModal.Title);
                Assert.Contains("Address 0 already used", result.UnexpectedDemoModeModal.Text);
                Assert.Contains("never clicked", result.LastError);
                Assert.True(adapter.HasSessionOwnership);
            }
        }

        [Fact]
        public void Win32DemoModeHandler_NoOwnedPids_NeverClicksAnything()
        {
            var handler = new Win32DemoModeModalHandler();
            DemoModeModalHandlingResult result = handler.InspectAndHandle(new List<int>());
            Assert.False(result.DemoModeAccepted);
            Assert.Null(result.UnexpectedModal);

            DemoModeModalHandlingResult foreign = handler.InspectAndHandle(new List<int> { 999999 });
            Assert.False(foreign.DemoModeAccepted);
            Assert.Null(foreign.UnexpectedModal);
        }

        // --------------------------------------------------------------
        // select_builder_project — tool layer (Probe 3)
        // --------------------------------------------------------------

        [Fact]
        public void Select_AlreadySelected_ReturnsSwitchedFalse()
        {
            _graphics.ActiveProject = "PACKPROJ";

            ToolResult result = Dispatch("select_builder_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(Project, data["selected_project"]);
            Assert.Equal("PACKPROJ", data["previous_project"]);
            Assert.Equal(false, data["switched"]);
            Assert.Equal("PACKPROJ", data["project_selected_readback"]);
            Assert.Equal(1, _graphics.SelectProjectCallCount);
            Assert.Equal(Project, _graphics.LastSelectProjectName);
        }

        [Fact]
        public void Select_SwitchSucceeds_ReturnsSwitchedTrue()
        {
            _graphics.ActiveProject = "OtherProj";

            ToolResult result = Dispatch("select_builder_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["switched"]);
            Assert.Equal("OtherProj", data["previous_project"]);
            Assert.Equal(Project, data["project_selected_readback"]);
            Assert.Equal(Project, _graphics.ActiveProject);
        }

        [Fact]
        public void Select_InternalProjectCitNameMatch_CountsAsAlreadySelected()
        {
            File.WriteAllBytes(Path.Combine(_projectDirectory, "PROJECT.CIT"),
                TestCfbBuilder.BuildProjectCit("InternalPackProj"));
            _graphics.ActiveProject = "internalpackproj";

            ToolResult result = Dispatch("select_builder_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["switched"]);
            Assert.Equal("InternalPackProj", _graphics.LastSelectExpectedInternalName);
        }

        [Fact]
        public void Select_UnregisteredProject_NotFoundNoBridgeCall()
        {
            ToolResult result = Dispatch("select_builder_project", Args("NoSuchProject"));

            Assert.False(result.Ok);
            Assert.Equal("not_found", result.Error.WireCode);
            Assert.Equal(0, _graphics.SelectProjectCallCount);
        }

        [Fact]
        public void Select_RegisteredInDirectoryButMissingFromMaster_NotFoundNoBridgeCall()
        {
            WriteDbf(Path.Combine(_userRoot, "MASTER.DBF"),
                new[] { "NAME", "PATH" }, new[] { 'C', 'C' }, new[] { 64, 128 },
                new object[] { false, "OtherProj", Path.Combine(_userRoot, "OtherProj") });

            ToolResult result = Dispatch("select_builder_project", Args(Project));

            Assert.False(result.Ok);
            Assert.Equal("not_found", result.Error.WireCode);
            Assert.Equal(0, _graphics.SelectProjectCallCount);
        }

        [Fact]
        public void Select_StudioLockedNoOp_FailsBuilderProjectMismatchWithBeforeAfterDetails()
        {
            _graphics.ActiveProject = "OtherProj";
            _graphics.SelectProjectNoOp = true;

            ToolResult result = Dispatch("select_builder_project", Args(Project));

            Assert.False(result.Ok);
            Assert.Equal("builder_project_mismatch", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(Project, details["expected_project"]);
            Assert.Equal("OtherProj", details["actual_project_before"]);
            Assert.Equal("OtherProj", details["actual_project_after"]);
            Assert.Contains("actual_project_before", details.Keys);
            Assert.True(result.Error.Message.IndexOf("Studio-embedded", StringComparison.OrdinalIgnoreCase) >= 0
                || result.Error.Message.IndexOf("Studio", StringComparison.Ordinal) >= 0);
        }

        [Fact]
        public void Select_NonSingleSegment_ValidationFailedNoBridgeCall()
        {
            ToolResult result = Dispatch("select_builder_project", Args("a/b"));

            Assert.False(result.Ok);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Assert.Equal(0, _graphics.SelectProjectCallCount);
        }

        [Fact]
        public void Select_SchemaIs66thToolWithRequiredProjectNameOnly()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(66, registry.Definitions.Count);
            ToolDefinition definition = registry.Definitions.First(d => d.Name == "select_builder_project");
            Dictionary<string, object> schema = Assert.IsType<Dictionary<string, object>>(definition.InputSchema);
            Assert.Equal(false, schema["additionalProperties"]);
            Assert.Contains("project_name", Assert.IsType<List<object>>(schema["required"]).Select(Convert.ToString).ToList());
            Dictionary<string, object> properties =
                Assert.IsType<Dictionary<string, object>>(schema["properties"]);
            Assert.True(properties.ContainsKey("project_name"));
            Assert.False(properties.ContainsKey("force_full"));
        }

        [Fact]
        public void Schemas_CompileHasForceFullAndRuntimeStartHasAcceptDemoMode()
        {
            Dictionary<string, object> compileProps = SchemaProperties(CompileProjectTool.CreateDefinition());
            Assert.Equal("boolean",
                Assert.IsType<Dictionary<string, object>>(compileProps["force_full"])["type"]);

            Dictionary<string, object> runtimeProps = SchemaProperties(RuntimeStartTool.CreateDefinition());
            Assert.Equal("boolean",
                Assert.IsType<Dictionary<string, object>>(runtimeProps["accept_demo_mode"])["type"]);
        }

        private static Dictionary<string, object> SchemaProperties(ToolDefinition definition)
        {
            Dictionary<string, object> schema = Assert.IsType<Dictionary<string, object>>(definition.InputSchema);
            return Assert.IsType<Dictionary<string, object>>(schema["properties"]);
        }

        // --------------------------------------------------------------
        // select_builder_project — production bridge lane (FakeComInvoker)
        // --------------------------------------------------------------

        private GraphicsBuilderBridge CreateBridge(
            FakeCitectHostEnvironment host, FakeComInvoker invoker, TimeSpan settleTimeout)
        {
            return new GraphicsBuilderBridge(
                host, null, invoker, new StaComQueue(), null,
                delegate { return null; },
                null, null, null, null, null, null,
                settleTimeout, 1);
        }

        [Fact]
        public void BridgeSelect_AlreadyMatches_NeverCallsProjectSelect()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker();
            invoker.OnReturns("ProjectSelected", "TARGETPROJ");

            using (GraphicsBuilderBridge bridge = CreateBridge(host, invoker, TimeSpan.Zero))
            {
                BuilderProjectSelectionResult result = bridge.SelectProject("TargetProj", null);

                Assert.False(result.Switched);
                Assert.Equal("TARGETPROJ", result.PreviousProject);
                Assert.Equal("TARGETPROJ", result.ProjectSelectedReadback);
                Assert.Equal(0, invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void BridgeSelect_SwitchPollsUntilMatch_NeverTrustsSelectReturnValue()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker();
            invoker.OnSequence("ProjectSelected",
                FakeComInvoker.Returns("OtherProj"),
                FakeComInvoker.Returns("OtherProj"),
                FakeComInvoker.Returns("TargetProj"));
            invoker.OnReturns("ProjectSelect", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(host, invoker, TimeSpan.FromSeconds(2)))
            {
                BuilderProjectSelectionResult result = bridge.SelectProject("TargetProj", null);

                Assert.True(result.Switched);
                Assert.Equal("OtherProj", result.PreviousProject);
                Assert.Equal("TargetProj", result.ProjectSelectedReadback);
                Assert.Equal(1, invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void BridgeSelect_InternalNameMatchAfterSelect_Succeeds()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker();
            invoker.OnSequence("ProjectSelected",
                FakeComInvoker.Returns("OtherProj"),
                FakeComInvoker.Returns("INTERNALTARGET"));
            invoker.OnReturns("ProjectSelect", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(host, invoker, TimeSpan.Zero))
            {
                BuilderProjectSelectionResult result = bridge.SelectProject("FolderProj", "InternalTarget");

                Assert.True(result.Switched);
                Assert.Equal("INTERNALTARGET", result.ProjectSelectedReadback);
                Assert.Equal(1, invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void BridgeSelect_AlreadyInternalMatch_NeverCallsProjectSelect()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker();
            invoker.OnReturns("ProjectSelected", "InternalTarget");

            using (GraphicsBuilderBridge bridge = CreateBridge(host, invoker, TimeSpan.Zero))
            {
                BuilderProjectSelectionResult result = bridge.SelectProject("FolderProj", "InternalTarget");

                Assert.False(result.Switched);
                Assert.Equal(0, invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void BridgeSelect_StudioLockedNoOp_FailsMismatchWithBeforeAfterAndSingleSelect()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker();
            invoker.OnReturns("ProjectSelected", "OtherProj");
            invoker.OnReturns("ProjectSelect", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(host, invoker, TimeSpan.FromMilliseconds(60)))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { bridge.SelectProject("TargetProj", "InternalTarget"); });

                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Dictionary<string, object> details = Assert.IsType<Dictionary<string, object>>(ex.Details);
                Assert.Equal("TargetProj", details["expected_project"]);
                Assert.Equal("InternalTarget", details["expected_internal_name"]);
                Assert.Equal("OtherProj", details["actual_project_before"]);
                Assert.Equal("OtherProj", details["actual_project_after"]);
                Assert.Equal(1, invoker.CallCount("ProjectSelect"));
            }
        }

        [Fact]
        public void BridgeSelect_DoesNotDisturbExistingFailClosedMismatchOnOtherLanes()
        {
            var host = new FakeCitectHostEnvironment();
            var invoker = new FakeComInvoker();
            invoker.OnReturns("ProjectSelected", "Example");

            using (GraphicsBuilderBridge bridge = CreateBridge(host, invoker, TimeSpan.Zero))
            {
                ToolException ex = Assert.Throws<ToolException>(
                    delegate { bridge.EnumeratePageObjects("qq", "Home"); });

                Assert.Equal("builder_project_mismatch", ex.Code.ToWireString());
                Assert.Equal(0, invoker.CallCount("PageOpen"));
            }
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private ToolResult Dispatch(string toolName, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(toolName, arguments, _context);
        }

        private static Dictionary<string, object> Args(string projectName)
        {
            return new Dictionary<string, object> { { "project_name", projectName } };
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> ErrorDetailsOf(ToolResult result)
        {
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static void WriteDbf(string path, string[] names, char[] types, int[] widths, params object[][] rows)
        {
            int headerLength = 32 + (32 * names.Length) + 1;
            int recordLength = 1 + widths.Sum();
            using (var stream = new MemoryStream())
            {
                var header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(rows.Length), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((short)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((short)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);

                for (int f = 0; f < names.Length; f++)
                {
                    var descriptor = new byte[32];
                    byte[] nameBytes = Encoding.ASCII.GetBytes(names[f]);
                    Array.Copy(nameBytes, 0, descriptor, 0, Math.Min(nameBytes.Length, 11));
                    descriptor[11] = (byte)types[f];
                    descriptor[16] = (byte)widths[f];
                    stream.Write(descriptor, 0, descriptor.Length);
                }

                stream.WriteByte(0x0D);
                foreach (object[] row in rows)
                {
                    stream.WriteByte((bool)row[0] ? (byte)'*' : (byte)' ');
                    for (int f = 0; f < names.Length; f++)
                    {
                        string value = (string)row[f + 1];
                        byte[] valueBytes = Encoding.ASCII.GetBytes(value);
                        Assert.True(valueBytes.Length <= widths[f], "fixture value wider than field " + names[f]);
                        stream.Write(valueBytes, 0, valueBytes.Length);
                        for (int p = valueBytes.Length; p < widths[f]; p++)
                        {
                            stream.WriteByte((byte)' ');
                        }
                    }
                }

                stream.WriteByte(0x1A);
                File.WriteAllBytes(path, stream.ToArray());
            }
        }
    }
}
