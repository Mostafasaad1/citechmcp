using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Build;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>pack_project</c>/<c>compile_project</c>
    /// (ticket #12) through the dispatch boundary against temp fixture
    /// Projects with a few <c>.dbf</c> files, using the fake Builder bridge
    /// (call log, modal popup, project-mismatch, injected failures). No
    /// real Builder is touched.
    /// </summary>
    public sealed class PackCompileToolTests : IDisposable
    {
        private const string Project = "PackProj";

        private readonly string _root;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _graphics;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public PackCompileToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpPackCompileTests-" + Guid.NewGuid().ToString("N"));
            _projectDirectory = Path.Combine(_root, "User", Project);
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            File.WriteAllBytes(Path.Combine(_projectDirectory, "VARIABLE.DBF"), new byte[] { 1, 1, 1 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "UNITS.DBF"), new byte[] { 2, 2 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "equip.dbf"), new byte[] { 3, 3, 3, 3 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "PAGE.NDX"), new byte[] { 9 });
            File.WriteAllText(Path.Combine(_projectDirectory, "notes.txt"), "not a table");

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = Path.Combine(_root, "User"),
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[Project] = _projectDirectory;

            _graphics = new FakeGraphicsBuilderBridge();

            _registry = new ToolRegistry();
            _registry.Register(PackProjectTool.CreateDefinition());
            _registry.Register(CompileProjectTool.CreateDefinition());

            _context = new ToolContext(_host, _graphics, null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory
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
        // pack_project
        // --------------------------------------------------------------

        [Fact]
        public void Pack_SnapshotsAllDbfFiles_CallsBridgeOnce_ReturnsManifest()
        {
            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(Project, data["project_name"]);

            string operationId = Assert.IsType<string>(data["operation_id"]);
            Assert.False(string.IsNullOrWhiteSpace(operationId));

            List<object> packedFiles = Assert.IsType<List<object>>(data["packed_files"]);
            Assert.Equal(new object[] { "equip.dbf", "UNITS.DBF", "VARIABLE.DBF" }, packedFiles.ToArray());
            Assert.Equal(3, data["packed_count"]);

            List<object> backups = Assert.IsType<List<object>>(data["backups"]);
            Assert.Equal(3, backups.Count);
            string operationToken = operationId.Substring(0, 8);
            foreach (object backup in backups)
            {
                string path = Assert.IsType<string>(backup);
                Assert.True(File.Exists(path), "backup missing: " + path);
                Assert.Equal(Path.Combine(_backupsDirectory, Project), Path.GetDirectoryName(path));
                Assert.Contains(operationToken, Path.GetFileName(path));
                Assert.EndsWith(".bak", path);
            }

            // Originals untouched by the snapshot; only Pack would rewrite.
            Assert.Equal(new byte[] { 1, 1, 1 }, File.ReadAllBytes(Path.Combine(_projectDirectory, "VARIABLE.DBF")));

            Assert.Equal(new[] { "PackProject" }, _graphics.CallLog.ToArray());
            Assert.Equal(new[] { Project }, _graphics.PackedProjects.ToArray());
            Assert.Equal(1, _graphics.PackCallCount);
            Assert.Equal(0, _graphics.CompileCallCount);
        }

        [Fact]
        public void Pack_SystemProject_BlockedBeforeAnyBridgeCall()
        {
            ToolResult result = Dispatch("pack_project", Args("System"));

            Assert.False(result.Ok);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, "System")));
        }

        [Fact]
        public void Pack_StudioRunning_BlockedBeforeAnyBridgeCall()
        {
            _host.StudioRunning = true;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Pack_WriteLockHeld_FailsFastBeforeAnyBridgeCall()
        {
            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, Project, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = Dispatch("pack_project", Args(Project));

                Assert.False(result.Ok);
                Assert.Equal("validation_failed", result.Error.WireCode);
                Dictionary<string, object> details = ErrorDetailsOf(result);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Empty(_graphics.CallLog);
            }
        }

        [Fact]
        public void Pack_UnknownProject_NotFoundBeforeAnyBridgeCall()
        {
            ToolResult result = Dispatch("pack_project", Args("NoSuchProject"));

            Assert.False(result.Ok);
            Assert.Equal("not_found", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
        }

        // --------------------------------------------------------------
        // compile_project
        // --------------------------------------------------------------

        [Fact]
        public void Compile_PackFirstOmitted_NeverPacks()
        {
            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(false, data["pack_first"]);
            Assert.Equal(false, data["packed"]);
            Assert.False(data.ContainsKey("operation_id"));
            Assert.False(data.ContainsKey("backups"));

            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
            Assert.Equal(0, _graphics.PackCallCount);
            Assert.Empty(_graphics.PackedProjects);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Compile_PackFirstTrue_PacksThenCompilesInOrder()
        {
            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(true, data["pack_first"]);
            Assert.Equal(true, data["packed"]);
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(data["operation_id"])));
            Assert.Equal(3, Assert.IsType<List<object>>(data["backups"]).Count);
            Assert.Equal(3, Assert.IsType<List<object>>(data["packed_files"]).Count);

            Assert.Equal(new[] { "PackProject", "ProjectCompile" }, _graphics.CallLog.ToArray());
        }

        [Fact]
        public void Compile_StudioRunning_DoesNotBlockCompileWithoutPack()
        {
            _host.StudioRunning = true;

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: false));

            Assert.True(result.Ok);
            Assert.Equal(true, DataOf(result)["success"]);
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
        }

        [Fact]
        public void Compile_PackFirstTrue_StudioRunning_BlocksPackPhaseBeforeAnyBridgeCall()
        {
            _host.StudioRunning = true;

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Compile_PackFirstTrue_PackModalFailureAbortsWithoutCompile()
        {
            _graphics.ModalDialog = new ModalDialogInfo { Title = "Pack Database", Text = "Cancel pack?" };

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("builder_modal_dialog", result.Error.WireCode);

            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("Pack Database", details["title"]);
            Assert.Equal("Cancel pack?", details["text"]);
            Assert.Equal(true, details["pack_first"]);
            Assert.Equal(false, details["packed"]);
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(details["operation_id"])));
            Assert.Equal(3, Assert.IsType<List<object>>(details["backups"]).Count);
            Dictionary<string, object> packError = Assert.IsType<Dictionary<string, object>>(details["pack_error"]);
            Assert.Equal("builder_modal_dialog", packError["code"]);

            // Pack was attempted exactly once; Compile was never called.
            Assert.Equal(new[] { "PackProject" }, _graphics.CallLog.ToArray());
            Assert.Equal(0, _graphics.CompileCallCount);
        }

        [Fact]
        public void Compile_Success_ReturnsSuccessDataShape()
        {
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(Project, data["project_name"]);
            Assert.Equal(true, data["success"]);
            Assert.Equal(string.Empty, data["raw_text"]);
            Assert.Equal(0, data["diagnostic_count"]);
            Assert.Empty(Assert.IsType<List<object>>(data["diagnostics"]));
        }

        [Fact]
        public void Compile_Failure_ReturnsDataNotError_WithParsedDiagnosticsAndRawText()
        {
            string raw = "ERROR|Pump01|ADDR|VARIABLE|E2010 Primary IO device not found|{Pump01}\r\nsome random compiler noise !!!";
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = false,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = raw
            };

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Assert.Null(result.Error);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["success"]);
            Assert.Equal(raw, data["raw_text"]);
            Assert.Equal(2, data["diagnostic_count"]);

            List<Dictionary<string, object>> diagnostics = DiagnosticsOf(data);
            Assert.Equal("VARIABLE", diagnostics[0]["table"]);
            Assert.Equal("Pump01", diagnostics[0]["record"]);
            Assert.Equal("ADDR", diagnostics[0]["field"]);
            Assert.Equal("E2010", diagnostics[0]["code"]);
            Assert.Equal("Primary IO device not found", diagnostics[0]["message"]);
            Assert.Equal("ERROR", diagnostics[0]["severity"]);
            Assert.Equal("Pump01", diagnostics[0]["context"]);

            // Garbage lines are preserved as message-only diagnostics.
            Assert.Equal("some random compiler noise !!!", diagnostics[1]["message"]);
            Assert.Null(diagnostics[1]["table"]);
            Assert.Null(diagnostics[1]["code"]);
        }

        [Fact]
        public void Compile_BridgeProvidedDiagnostics_AreUsedVerbatim()
        {
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = false,
                RawOutput = "bridge raw text",
                Diagnostics = new List<CompileDiagnostic>
                {
                    new CompileDiagnostic
                    {
                        Table = "VARIABLE",
                        Record = "Tag1",
                        Field = "UNIT",
                        Code = "E2001",
                        Message = "Tag not found",
                        Severity = "ERROR",
                        Context = "Tag1"
                    }
                }
            };

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("bridge raw text", data["raw_text"]);
            List<Dictionary<string, object>> diagnostics = DiagnosticsOf(data);
            Assert.Single(diagnostics);
            Assert.Equal("E2001", diagnostics[0]["code"]);
            Assert.Equal("Tag not found", diagnostics[0]["message"]);
            Assert.Equal("UNIT", diagnostics[0]["field"]);
        }

        [Fact]
        public void Compile_ProjectMismatch_PropagatesAsToolError()
        {
            _graphics.OpenProjectOverride = "OtherProj";

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.False(result.Ok);
            Assert.Equal("builder_project_mismatch", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(Project, details["expected_project"]);
            Assert.Equal("OtherProj", details["actual_project"]);
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
        }

        [Fact]
        public void Compile_PackFirstTrue_PackMismatchAbortsWithoutCompile()
        {
            _graphics.OpenProjectOverride = "OtherProj";

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("builder_project_mismatch", result.Error.WireCode);
            Assert.Equal(new[] { "PackProject" }, _graphics.CallLog.ToArray());
            Assert.Equal(0, _graphics.CompileCallCount);
        }

        [Fact]
        public void Compile_BridgeFailure_PropagatesAsToolError()
        {
            _graphics.CompileFailure = new ToolException(
                ToolErrorCode.InternalError,
                "Graphics Builder operation 'ProjectCompile' timed out after 300s.",
                new Dictionary<string, object> { { "operation", "ProjectCompile" } });

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("internal_error", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(true, details["packed"]);
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(details["operation_id"])));
            Assert.Equal(new[] { "PackProject", "ProjectCompile" }, _graphics.CallLog.ToArray());
        }

        [Fact]
        public void Compile_SystemProject_BlockedBeforeAnyBridgeCall()
        {
            ToolResult result = Dispatch("compile_project", Args("Tab_Style_Include", packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
        }

        [Fact]
        public void Compile_WriteLockHeld_FailsFastBeforeAnyBridgeCall()
        {
            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, Project, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

                Assert.False(result.Ok);
                Assert.Equal("validation_failed", result.Error.WireCode);
                Assert.Equal("project_write_lock_held", ErrorDetailsOf(result)["reason"]);
                Assert.Empty(_graphics.CallLog);
            }
        }

        [Fact]
        public void Registry_ContainsPackAndCompileTools()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("pack_project", names);
            Assert.Contains("compile_project", names);
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private ToolResult Dispatch(string toolName, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(toolName, arguments, _context);
        }

        private static Dictionary<string, object> Args(string projectName, bool? packFirst = null)
        {
            var args = new Dictionary<string, object> { { "project_name", projectName } };
            if (packFirst.HasValue)
            {
                args["pack_first"] = packFirst.Value;
            }

            return args;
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

        private static List<Dictionary<string, object>> DiagnosticsOf(Dictionary<string, object> data)
        {
            var rows = Assert.IsType<List<object>>(data["diagnostics"]);
            return rows.Select(row => Assert.IsType<Dictionary<string, object>>(row)).ToList();
        }
    }

    /// <summary>
    /// Direct parser tests against the documented Compile Messages formats
    /// (Type/Name/Field/Table/Error/Context-the Error text carries the
    /// code, Context is braced) plus EXCEPINFO-style free text.
    /// </summary>
    public sealed class CompileDiagnosticParserTests
    {
        [Fact]
        public void FullFieldPipeLine_ParsesTypeNameFieldTableErrorContext()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "ERROR|Pump01|ADDR|VARIABLE|E2010 Primary IO device not found|{Pump01}");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("Pump01", diagnostic.Record);
            Assert.Equal("ADDR", diagnostic.Field);
            Assert.Equal("VARIABLE", diagnostic.Table);
            Assert.Equal("E2010", diagnostic.Code);
            Assert.Equal("Primary IO device not found", diagnostic.Message);
            Assert.Equal("Pump01", diagnostic.Context);
        }

        [Fact]
        public void FullFieldTabularLine_ParsesDocumentedOrder()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "WARNING Tag1 NAME VARIABLE W1005 Tag may be unused {Tag1}");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("WARNING", diagnostic.Severity);
            Assert.Equal("Tag1", diagnostic.Record);
            Assert.Equal("NAME", diagnostic.Field);
            Assert.Equal("VARIABLE", diagnostic.Table);
            Assert.Equal("W1005", diagnostic.Code);
            Assert.Equal("Tag may be unused", diagnostic.Message);
            Assert.Equal("Tag1", diagnostic.Context);
        }

        [Fact]
        public void FatalTabularLine_ParsesFatalSeverity()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "FATAL ProjA NAME VARIABLE F4005 Unknown field {ProjA}");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("FATAL", diagnostic.Severity);
            Assert.Equal("F4005", diagnostic.Code);
            Assert.Equal("Unknown field", diagnostic.Message);
            Assert.Equal("ProjA", diagnostic.Record);
            Assert.Equal("VARIABLE", diagnostic.Table);
        }

        [Fact]
        public void PartialLine_KeepsWholeMessageButExtractsCodeAndDerivedSeverity()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "E2012 Symbol search failed");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("E2012", diagnostic.Code);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("E2012 Symbol search failed", diagnostic.Message);
            Assert.Null(diagnostic.Table);
        }

        [Fact]
        public void ExcepInfoMultiLine_EachLineBecomesDiagnosticWithoutLoss()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "ProjectCompile failed (0x80020009)\nERROR VARIABLE|Tag1\nWARNING PAGES");

            Assert.Equal(3, diagnostics.Count);
            Assert.Equal("ProjectCompile failed (0x80020009)", diagnostics[0].Message);
            Assert.Equal("ERROR VARIABLE|Tag1", diagnostics[1].Message);
            Assert.Equal("ERROR", diagnostics[1].Severity);
            Assert.Equal("WARNING PAGES", diagnostics[2].Message);
            Assert.Equal("WARNING", diagnostics[2].Severity);
        }

        [Fact]
        public void GarbageLine_PreservedAsMessageOnly()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "some random compiler noise !!!");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("some random compiler noise !!!", diagnostic.Message);
            Assert.Null(diagnostic.Table);
            Assert.Null(diagnostic.Record);
            Assert.Null(diagnostic.Field);
            Assert.Null(diagnostic.Code);
            Assert.Null(diagnostic.Severity);
            Assert.Null(diagnostic.Context);
        }

        [Fact]
        public void LegacyPipeLine_ParsesCodeTableFieldRecordError()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "E2001|VARIABLE|UNIT|Tag1|Tag not found");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("E2001", diagnostic.Code);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("VARIABLE", diagnostic.Table);
            Assert.Equal("UNIT", diagnostic.Field);
            Assert.Equal("Tag1", diagnostic.Record);
            Assert.Equal("Tag not found", diagnostic.Message);
        }

        [Fact]
        public void EmptyAndNullRaw_YieldNoDiagnostics()
        {
            Assert.Empty(CompileDiagnosticParser.Parse(null));
            Assert.Empty(CompileDiagnosticParser.Parse(string.Empty));
            Assert.Empty(CompileDiagnosticParser.Parse("  \r\n \n "));
        }
    }
}
