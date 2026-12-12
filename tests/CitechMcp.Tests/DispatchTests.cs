using System;
using System.Collections.Generic;
using System.Linq;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Tests verify external behavior through the dispatch boundary:
    /// inputs in, structured envelope (data, warnings, error codes) out.
    /// </summary>
    public sealed class DispatchTests
    {
        private readonly FakeCitectHostEnvironment _host = new FakeCitectHostEnvironment
        {
            CitectHome = @"C:\Citect\SCADA2018",
            UserRoot = @"C:\Users\tester\Citect",
            StudioRunning = false,
            GraphicsBuilderRunning = true
        };

        private readonly FakeGraphicsBuilderBridge _graphics = new FakeGraphicsBuilderBridge
        {
            ActiveProject = "TestProject",
            ActivePage = "Main",
            PreviewBytes = new byte[] { 1, 2, 3, 4 }
        };

        private readonly ToolRegistry _registry = new ToolRegistry();

        public DispatchTests()
        {
            _host.Projects["TestProject"] = @"C:\Users\tester\Citect\TestProject";
            _graphics.PageObjects.Add(new GraphicsPageObject
            {
                ProjectName = "TestProject",
                PageName = "Main",
                AnimationNumber = 7,
                ObjectType = "Genie"
            });
            _graphics.GenieSchemas["PumpGenie"] = new GenieSchema
            {
                GenieName = "PumpGenie",
                SubstitutionParameters = new List<string> { "Equipment", "StatusTag" }
            };
            _registry.Register(PlaceholderTool.CreateDefinition());
        }

        private ToolContext CreateContext()
        {
            return new ToolContext(_host, _graphics, null);
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        [Fact]
        public void PlaceholderRoundTrip_ReturnsSuccessEnvelopeWithDataAndWarnings()
        {
            ToolResult result = _registry.Dispatch(
                PlaceholderTool.ToolName,
                new Dictionary<string, object> { { "message", "warn" } },
                CreateContext());

            Assert.True(result.Ok);
            Assert.Null(result.Error);
            Assert.Equal(new[] { "placeholder warning" }, result.Warnings);

            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("warn", data["echo"]);
        }

        [Fact]
        public void RegistryListing_IsSingleSourceForDispatchMetadata()
        {
            ToolDefinition definition = Assert.Single(_registry.Definitions);
            Assert.Equal(PlaceholderTool.ToolName, definition.Name);
            Assert.False(string.IsNullOrWhiteSpace(definition.Description));
            Assert.NotNull(definition.InputSchema);
            Assert.NotNull(definition.Handler);
        }

        [Fact]
        public void UnknownTool_ReturnsNotFoundEnvelope()
        {
            ToolResult result = _registry.Dispatch(
                "no_such_tool",
                new Dictionary<string, object>(),
                CreateContext());

            Assert.False(result.Ok);
            Assert.Null(result.Data);
            Assert.NotNull(result.Error);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("not_found", result.Error.WireCode);
            Assert.Contains("no_such_tool", result.Error.Message);
        }

        [Fact]
        public void HandlerException_IsMappedToInternalErrorEnvelope()
        {
            ToolResult result = _registry.Dispatch(
                PlaceholderTool.ToolName,
                new Dictionary<string, object> { { "throw_exception", true } },
                CreateContext());

            Assert.False(result.Ok);
            Assert.NotNull(result.Error);
            Assert.Equal(ToolErrorCode.InternalError, result.Error.Code);
            Assert.Equal("internal_error", result.Error.WireCode);
            Assert.False(string.IsNullOrWhiteSpace(result.Error.Message));
        }

        [Fact]
        public void HostEnvironmentFake_IsUsableThroughDispatch()
        {
            _host.StudioRunning = true;

            ToolResult result = _registry.Dispatch(
                PlaceholderTool.ToolName,
                new Dictionary<string, object> { { "message", "hello" } },
                CreateContext());

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(@"C:\Citect\SCADA2018", data["citect_home"]);
            Assert.Equal(@"C:\Users\tester\Citect", data["user_root"]);
            Assert.Equal(true, data["studio_running"]);
            Assert.Equal(true, data["graphics_builder_running"]);
            Assert.Equal(@"C:\Users\tester\Citect\TestProject", _host.ResolveProjectDirectory("TestProject"));
            Assert.Equal(@"C:\Users\tester\Citect\TestProject", _host.ResolveProjectDirectory("testproject"));
        }

        [Fact]
        public void GraphicsBuilderFake_EnumerateMutateProbePreviewAndCompileThroughDispatch()
        {
            ToolResult result = _registry.Dispatch(
                PlaceholderTool.ToolName,
                new Dictionary<string, object>
                {
                    { "project_name", "TestProject" },
                    { "page_name", "Main" },
                    { "genie_name", "PumpGenie" },
                    { "mutate", true },
                    { "compile", true },
                    { "pack", true }
                },
                CreateContext());

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["active_project_verified"]);
            Assert.Equal(true, data["active_page_verified"]);
            Assert.Equal(1, data["object_count"]);
            Assert.Equal(7, data["first_animation_number"]);
            Assert.Equal(100, data["mutated_animation_number"]);
            Assert.Equal("place_genie", data["mutated_object_type"]);
            Assert.Equal(4, data["preview_byte_count"]);
            Assert.Equal(new[] { "Equipment", "StatusTag" }, Assert.IsAssignableFrom<IReadOnlyList<string>>(data["genie_substitutions"]));
            Assert.Equal(true, data["compile_passed"]);
            Assert.Equal(0, data["compile_diagnostic_count"]);
            Assert.Equal(true, data["packed"]);
        }

        [Fact]
        public void ModalDialogFake_IsMappedToBuilderModalDialogThroughDispatch()
        {
            _graphics.ModalDialog = new ModalDialogInfo { Title = "Save changes?", Text = "Save before closing?" };

            ToolResult result = _registry.Dispatch(
                PlaceholderTool.ToolName,
                new Dictionary<string, object>
                {
                    { "project_name", "TestProject" },
                    { "page_name", "Main" }
                },
                CreateContext());

            Assert.False(result.Ok);
            Assert.NotNull(result.Error);
            Assert.Equal(ToolErrorCode.BuilderModalDialog, result.Error.Code);
            Assert.Equal("builder_modal_dialog", result.Error.WireCode);

            Dictionary<string, object> details = Assert.IsType<Dictionary<string, object>>(result.Error.Details);
            Assert.Equal("Save before closing?", details["dialog_text"]);
        }

        [Fact]
        public void DuplicateRegistration_IsRejected()
        {
            ToolDefinition duplicate = PlaceholderTool.CreateDefinition();
            Assert.Throws<ArgumentException>(delegate { _registry.Register(duplicate); });
        }
    }

    public sealed class ToolErrorCodeTests
    {
        [Theory]
        [InlineData(ToolErrorCode.StudioLockout, "studio_lockout")]
        [InlineData(ToolErrorCode.SystemProjectReadonly, "system_project_readonly")]
        [InlineData(ToolErrorCode.ValidationFailed, "validation_failed")]
        [InlineData(ToolErrorCode.FieldOverflow, "field_overflow")]
        [InlineData(ToolErrorCode.NotFound, "not_found")]
        [InlineData(ToolErrorCode.Duplicate, "duplicate")]
        [InlineData(ToolErrorCode.DependentRecordsExist, "dependent_records_exist")]
        [InlineData(ToolErrorCode.IncludeBroken, "include_broken")]
        [InlineData(ToolErrorCode.BuilderModalDialog, "builder_modal_dialog")]
        [InlineData(ToolErrorCode.BuilderProjectMismatch, "builder_project_mismatch")]
        [InlineData(ToolErrorCode.BackupNotFound, "backup_not_found")]
        [InlineData(ToolErrorCode.PreviewFailed, "preview_failed")]
        [InlineData(ToolErrorCode.InternalError, "internal_error")]
        [InlineData(ToolErrorCode.RuntimeLockout, "runtime_lockout")]
        public void FrozenV1Codes_MapToSnakeCaseWireStrings(ToolErrorCode code, string wire)
        {
            Assert.Equal(wire, code.ToWireString());
            // 13 frozen V1 codes plus the sole additive V2 code (ticket #19).
            Assert.Equal(14, Enum.GetValues(typeof(ToolErrorCode)).Cast<ToolErrorCode>().Count());
        }
    }
}
