using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>pack_project</c>: explicit <b>Pack</b> of one <b>Project</b> through
    /// Graphics Builder (physically removes logically deleted records and
    /// rebuilds clean indexes). Pack runs only when this tool is called;
    /// nothing in the server triggers Pack implicitly.
    /// </summary>
    public static class PackProjectTool
    {
        public const string ToolName = "pack_project";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Pack one Project on demand through Graphics Builder: physically remove logically deleted records from its configuration tables and rebuild clean indexes. "
                + "Arguments: project_name (required). Pack is never implicit - it runs only when pack_project is called (or compile_project is called with pack_first=true). "
                + "Guards, in order: System Project block (system_project_readonly), Studio Lockout (studio_lockout; Pack rewrites tables/indexes, so the DBF-write rationale applies), per-Project write lock held for the whole operation, then a Snapshot Backup of ALL .dbf files in the Project directory under one operation_id, then the bridge Pack under the same-Project attach rule (builder_project_mismatch / builder_modal_dialog propagate). "
                + "Returns project_name, operation_id, packed_files (the .dbf basenames packed), and backups (full Snapshot Backup paths).",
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
                    return new Build.PackCompileService(context).PackProject(arguments);
                });
        }
    }
}
