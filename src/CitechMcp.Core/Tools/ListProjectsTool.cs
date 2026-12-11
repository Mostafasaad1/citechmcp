using System.Collections.Generic;
using CitechMcp.Core.Projects;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_projects</c>: lists registered <b>Projects</b> from
    /// <c>MASTER.DBF</c> (read-only, no lock), sorted by name, each annotated
    /// with on-disk existence and the frozen <b>System Project</b> classifier
    /// verdict (<c>classifier_hit</c> / <c>classifier_reason</c>). Rows whose
    /// directory is missing are flagged (<c>exists_on_disk:false</c>), not dropped.
    /// </summary>
    public static class ListProjectsTool
    {
        public const string ToolName = "list_projects";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List all Projects registered in MASTER.DBF under the resolved User root, sorted by name, with title, path, versions, on-disk existence, and System Project classification (classifier_hit/classifier_reason; System Projects are read-only). Rows pointing at missing directories are included and flagged. Takes no arguments.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new ProjectEngineeringService(context).ListProjects(arguments);
                });
        }
    }
}
