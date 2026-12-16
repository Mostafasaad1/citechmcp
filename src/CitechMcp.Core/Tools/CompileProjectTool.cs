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
                + "Arguments: project_name (required), pack_first (optional boolean, default false), force_full (optional boolean, default false, Issue #82 / ADR-0025 Probe 2). "
                + "With pack_first=false only Compile runs. With pack_first=true the Project is Packed first (Snapshot Backup of all .dbf files, then Pack) inside the same per-Project write lock; a Pack failure aborts the call with that failure and Pack diagnostics in details, and Compile is never called. "
                + "With force_full=true the Project-root *.RDB binaries are deleted inside the same write lock (only *.RDB directly in the Project directory) before compiling so CtCmp32 must regenerate them; the bridge may strictly click Yes (control ID 6) on the '#32770' 'Citect Compiler' 'Nothing to compile' modal as a fallback, never No. A clean full compile leaving Errlog.dbf untouched is not stale. "
                + "Studio Lockout does NOT block Compile itself - compiling alongside a running Citect Studio is the normal Citect workflow - it unconditionally blocks the pack_first Pack phase (which rewrites .dbf/.ndx tables) and direct DBF writes (Runtime Lockout likewise). For force_full=true with pack_first=false (which deletes only compiled root *.RDB binaries), the Studio Lockout probe is companion- and verified-Builder-aware, so the resident Graphics Builder's own session (its CitectIDE Project Editor companion, or a Studio-first host whose Builder is bind-only-verified to have this Project selected) does not block .RDB cleanup, while any other Studio session still blocks before any .RDB deletion. System Projects are blocked (system_project_readonly) and the per-Project write lock is held across the whole call. "
                + "A compile that ran but failed returns ok:true data {success:false, diagnostics:[{table,record,field,code,message,severity,context}], raw_text, pack_first, packed, force_full, rdb_count, deleted_rdb_count, plus operation_id/backups/packed_files when packed}; rdb_count (Project-root *.RDB files after compile) and force_full are always reported, and force_full with zero blocking diagnostics requires rdb_count>0 for success:true (otherwise success:false with reason=force_full_no_rdb_emitted). The raw compile text is always preserved in raw_text. Bridge attach, project-mismatch, modal, and timeout failures are tool errors instead.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "pack_first", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "force_full", new Dictionary<string, object> { { "type", "boolean" } } }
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
