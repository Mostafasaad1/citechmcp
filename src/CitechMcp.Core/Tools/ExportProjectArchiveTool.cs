using System.Collections.Generic;
using CitechMcp.Core.Projects;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>export_project_archive</c>: packages a registered <b>Project</b>
    /// into a portable <c>.ctz</c> ZIP archive (read-only on the source).
    /// Compiled/transient artifacts are excluded by default
    /// (<c>include_compiled: true</c> includes everything); an existing
    /// output is refused unless <c>overwrite: true</c>. The archive is
    /// written to a sibling temp file and atomically moved into place.
    /// </summary>
    public static class ExportProjectArchiveTool
    {
        public const string ToolName = "export_project_archive";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Export a registered Project into a portable .ctz ZIP archive (read-only on the source Project). Arguments: project_name, output_path (must end with .ctz and must not point inside the source Project directory; parent directory is created if needed), optional include_compiled (default false: excludes .rdb/.ndx/.bak/.tmp/.old; errlog.dbf always travels because CtCmp32 silently aborts without it, Issue #83), optional overwrite (default false: an existing archive fails with duplicate). Written via sibling temp file + atomic move. Returns archive_path, file_count, excluded_count, size_bytes, sha256, include_compiled, and the INCLUDE.DBF includes summary. Unknown Projects fail with not_found.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "output_path", new Dictionary<string, object> { { "type", "string" } } },
                            { "include_compiled", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "overwrite", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "output_path" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new ProjectArchiveService(context).ExportProjectArchive(arguments);
                });
        }
    }
}
