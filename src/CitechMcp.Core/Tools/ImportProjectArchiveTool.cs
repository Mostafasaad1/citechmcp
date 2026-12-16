using System.Collections.Generic;
using CitechMcp.Core.Projects;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>import_project_archive</c>: restores a <c>.ctz</c> Project Archive
    /// into a <b>brand-new</b> registered <b>Project</b> only (strict
    /// ADR-0024 rule — existing Projects are never overwritten). Enforces
    /// Studio Lockout, Runtime Lockout and the MASTER.DBF write lock,
    /// zip-slip/entry-count/total-size guards, staging cleanup on failure,
    /// stale <c>.NDX</c> removal, and a MASTER.DBF Snapshot Backup +
    /// registration. Includes missing locally are non-blocking warnings.
    /// </summary>
    public static class ImportProjectArchiveTool
    {
        public const string ToolName = "import_project_archive";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Import a .ctz Project Archive into a BRAND-NEW registered Project only (never overwrites: System Project names fail system_project_readonly, already-registered names or existing destination folders fail duplicate). Arguments: archive_path (.ctz file or valid ZIP containing a Citect Project structure), project_name (new Project name, validated like create_project), optional comment (registered as the MASTER.DBF TITLE, defaults to project_name). Enforces Studio Lockout, Runtime Lockout and the MASTER.DBF registry lock, zip-slip/rooted-path/entry-count/total-size archive guards, sibling-staging extraction with cleanup on any failure, stale .NDX removal, PROJECT.CIT internal-name restamp to the new Project name (Issue #83: an imported clone otherwise collides with its source Project in Citect Studio), and MASTER.DBF Snapshot Backup + registration. Returns project_directory, file_count, stale_indexes_removed, includes, missing_includes, backup_id, and missing_include warnings (non-blocking).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "archive_path", new Dictionary<string, object> { { "type", "string" } } },
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "comment", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "archive_path", "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new ProjectArchiveService(context).ImportProjectArchive(arguments);
                });
        }
    }
}
