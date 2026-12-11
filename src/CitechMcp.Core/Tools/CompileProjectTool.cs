using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>compile_project</c>: compile one <b>Project</b> through Graphics
    /// Builder, returning structured <b>Compile Diagnostics</b> plus the raw
    /// compile text. A compile that ran but failed is data
    /// (<c>ok:true</c>, <c>success:false</c>), not a tool error;
    /// attach/mismatch/modal/timeout failures are tool errors with frozen
    /// codes.
    /// </summary>
    public static class CompileProjectTool
    {
        public const string ToolName = "compile_project";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Compile one Project through Graphics Builder (ProjectCompile) under the same-Project attach rule, guarded by the modal-dialog watchdog (builder_modal_dialog with dialog text in details when a modal blocks). "
                + "Arguments: project_name (required), pack_first (optional boolean, default false). "
                + "With pack_first=false only Compile runs. With pack_first=true the Project is Packed first (Snapshot Backup of all .dbf files, then Pack) inside the same per-Project write lock; a Pack failure aborts the call with that failure and Pack diagnostics in details, and Compile is never called. "
                + "Studio Lockout does NOT block Compile itself - compiling alongside a running Citect Studio is the normal Citect workflow - it blocks only the pack_first Pack phase and direct DBF writes. System Projects are blocked (system_project_readonly) and the per-Project write lock is held across the whole call. "
                + "A compile that ran but failed returns ok:true data {success:false, diagnostics:[{table,record,field,code,message,severity,context}], raw_text, pack_first, packed, plus operation_id/backups/packed_files when packed}; the raw compile text is always preserved in raw_text. Bridge attach, project-mismatch, modal, and timeout failures are tool errors instead.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "pack_first", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Build.PackCompileService(context).CompileProject(arguments);
                });
        }
    }
}
