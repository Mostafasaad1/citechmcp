using System.Collections.Generic;
using CitechMcp.Core.Graphics;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>select_builder_project</c>: explicitly select a registered
    /// **Project** in the running Graphics Builder (Issue #82,
    /// ADR-0025 Probe 3; extends ADR-0009). This is the ONLY Builder
    /// tool that may switch the active project, and only after
    /// verifying the <c>ProjectSelected</c> readback matches the
    /// registry name or the <c>PROJECT.CIT</c> internal name; every
    /// other Builder tool keeps the fail-closed
    /// <c>builder_project_mismatch</c> guard untouched.
    /// </summary>
    public static class SelectBuilderProjectTool
    {
        public const string ToolName = "select_builder_project";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Select a registered Project in the running Graphics Builder via ProjectSelect and verify the ProjectSelected readback (ADR-0009 extension, ADR-0025 Probe 3). "
                + "Arguments: project_name (required single segment). The Project must be registered (MASTER.DBF when present) and exist on disk, else not_found and Builder is never contacted. "
                + "When Builder already reports the target (registry or PROJECT.CIT internal name, case-insensitive) it returns switched:false without calling ProjectSelect. Otherwise ProjectSelect is invoked once and ProjectSelected is polled; the ProjectSelect return value is never trusted. "
                + "Success returns ok:true data {selected_project, previous_project, switched, project_selected_readback}. If ProjectSelected does not move (Studio-embedded Graphics Builder locks selection to Citect Studio) the call fails builder_project_mismatch with {expected_project, expected_internal_name, actual_project_before, actual_project_after} and remediation. All other Graphics Builder tools remain fail-closed and never switch projects implicitly.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new BuilderProjectSelectionService(context).SelectBuilderProject(arguments);
                });
        }
    }
}
