using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>copy_graphics_page</c>: copy a Graphics Page to a new
    /// identity in the same Project through the Builder COM lane
    /// (PageOpen + PageSaveAs, ticket #26).
    /// </summary>
    public static class CopyGraphicsPageTool
    {
        public const string ToolName = "copy_graphics_page";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Copy a Graphics Page to a new page identity in the same Project through the Graphics Builder bridge (COM PageOpen(source) + PageSaveAs(project, target), spike-proven in ADR 0015 Lane B; objects/ANs preserved). "
                + "Arguments: project_name, source_page_name, target_page_name (all required). "
                + "Same-Project only: the source must exist in the own Project (live PAGES row and/or .ctg file; an Include-only source fails not_found with the chain resolution in the details) and the target must not already exist (live PAGES row, .ctg, or .ctF file, case-insensitive; validation_failed reason page_exists). "
                + "System Projects are blocked; the per-Project write lock is held across the operation and a Snapshot Backup of PAGES.DBF is taken first (operation_id returned). "
                + "No Studio Lockout/Runtime Lockout: this is a Graphics Builder session operation, like create/mutate. Cross-Project copy is out of scope. "
                + "Returns source_page_name, target_page_name, source_project, operation_id, backups, has_file/has_pages_row, verified_via.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "source_page_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "target_page_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "source_page_name", "target_page_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).CopyGraphicsPage(arguments);
                });
        }
    }
}
