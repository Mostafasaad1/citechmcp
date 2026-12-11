using System.Collections.Generic;
using CitechMcp.Core.Projects;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>create_project</c>: clones a <b>Starter Project</b> into the fixed
    /// destination <c>&lt;UserRoot&gt;\&lt;project_name&gt;</c> and registers it in
    /// <c>MASTER.DBF</c> as a guarded write. <c>.ctz</c> starters (plain ZIP
    /// archives) are extracted with zip-slip protection via staging;
    /// folder starters are copied recursively. The just-created directory is
    /// deleted on any post-creation failure; pre-existing directories are
    /// never deleted or overwritten.
    /// </summary>
    public static class CreateProjectTool
    {
        public const string ToolName = "create_project";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create a new Project by cloning a Starter Project into <UserRoot>/<project_name> and registering it in MASTER.DBF (guarded write: System Project block, Studio Lockout, registry lock, Snapshot Backup, atomic swap, stale .ndx removal). Arguments: project_name, optional starter_name (discovered starter name, absolute .ctz path, or folder path; omitted uses the installed Tab_Style_1_HD1080_titlebar starter, failing with the available-starter list if it is absent). Duplicate names/paths fail; a failed registration deletes the just-cloned directory.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "starter_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new ProjectEngineeringService(context).CreateProject(arguments);
                });
        }
    }
}
