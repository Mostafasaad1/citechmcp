using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>write_cicode_file</c>: writes one whole Cicode File into the
    /// own Project with guarded, backed-up, atomic replace semantics.
    /// </summary>
    public static class WriteCicodeFileTool
    {
        public const string ToolName = "write_cicode_file";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Write one whole Cicode File (.ci) into the own Project (never the Include chain). "
                + "Arguments: project_name (required), filename (required; a single flat .ci name — no separators, traversal, leading dot, empty stem, control or Windows-invalid characters; extension matched case-insensitively), content (required string; empty content writes a 0-byte file), overwrite (optional boolean, default false; an existing file matched case-insensitively without overwrite:true fails validation_failed with reason cicode_exists). "
                + "Content normalization: one leading U+FEFF BOM is stripped, all line endings (CRLF and lone CR) are normalized to CRLF, a final CRLF is ensured when the content is non-empty, and the bytes on disk are UTF-8 without BOM. New files canonicalize the extension to lowercase .ci (stem casing preserved); replacing an existing file keeps its on-disk casing. "
                + "Guard order: filename validation, System Project block (system_project_readonly), Studio Lockout (studio_lockout), Runtime Lockout (runtime_lockout), per-Project write lock, exists-check, Snapshot Backup of the existing file when replacing (single operation_id), then atomic temp-file swap in the Project directory. "
                + "Returns filename, source_project (the own Project), bytes_written, overwritten, operation_id, and backups. Cicode syntax/semantic validation is delegated to compile_project (Errlog diagnostics surface the .ci filename and line).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "filename", new Dictionary<string, object> { { "type", "string" } } },
                            { "content", new Dictionary<string, object> { { "type", "string" } } },
                            { "overwrite", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "filename", "content" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Cicode.CicodeFileService(context).WriteCicodeFile(arguments);
                });
        }
    }
}
