using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_cicode_file</c>: deletes one Cicode File from the own
    /// Project, Snapshot Backup first.
    /// </summary>
    public static class DeleteCicodeFileTool
    {
        public const string ToolName = "delete_cicode_file";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Delete one Cicode File (.ci) from the own Project only (chain copies are untouched), taking a Snapshot Backup first under a single operation_id, then removing the file. "
                + "Arguments: project_name (required), filename (required; a single flat .ci name — no separators, traversal, leading dot, empty stem, control or Windows-invalid characters; matched case-insensitively against the own Project). "
                + "Guard order: filename validation, System Project block (system_project_readonly), Studio Lockout (studio_lockout), Runtime Lockout (runtime_lockout), per-Project write lock; a file missing in the own Project fails not_found before any backup. "
                + "Returns filename (canonical on-disk casing), operation_id, and backups. Compile surfaces any now-missing Cicode functions via compile_project.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "filename", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "filename" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Cicode.CicodeFileService(context).DeleteCicodeFile(arguments);
                });
        }
    }
}
