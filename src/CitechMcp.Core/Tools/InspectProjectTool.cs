using System.Collections.Generic;
using CitechMcp.Core.Projects;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>inspect_project</c>: returns one registered <b>Project</b>'s registry
    /// row, directory existence, and recursive <b>Include</b> chain. Each chain
    /// entry carries project/parent/depth/order/status
    /// (<c>ok|missing_target|missing_include_table|circular</c>). A missing
    /// <c>INCLUDE.DBF</c> is reported as <c>missing_include_table</c> (broken),
    /// never a crash; cycles are flagged with a cycle path and never hang.
    /// </summary>
    public static class InspectProjectTool
    {
        public const string ToolName = "inspect_project";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Inspect one registered Project: registry row, directory existence, and its recursive Include chain with entries (project, parent, depth, order, status ok/missing_target/missing_include_table/circular, cycle_path) and overall chain_health (ok/broken/circular). Arguments: project_name. Unregistered Projects fail with not_found.",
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
                    return new ProjectEngineeringService(context).InspectProject(arguments);
                });
        }
    }
}
