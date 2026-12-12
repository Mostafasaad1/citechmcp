using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_graphics_page</c>: delete a Graphics Page from its
    /// own Project via the coordinated Core fallback (ticket #26;
    /// PageDelete COM is live-dead).
    /// </summary>
    public static class DeleteGraphicsPageTool
    {
        public const string ToolName = "delete_graphics_page";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Delete a Graphics Page from its own Project via the coordinated fallback (Builder PageDelete is live-dead, ADR 0015 Lane B): close the page first if the Builder session has it active, Snapshot Backup the .ctg/.ctF pair and PAGES.DBF under one operation_id, remove only the page-owned pair, logically delete the live PAGES row, then remove stale pages.NDX/pgdynobj.NDX and rebuild them (pages on NAME, pgdynobj on PAGE). "
                + "Arguments: project_name, page_name (required). "
                + "Guards: System Projects are blocked and Studio Lockout/Runtime Lockout apply (this is a Core file+DBF mutation, unlike the Builder-mediated lanes); the per-Project write lock is held across the operation; a missing page (no row, .ctg, or .ctF) fails not_found before any backup/write; orphan-only pages delete what exists and report it in warnings. Shared .ctf/.rdb files are never touched. "
                + "Returns page_name, deleted_files, backups, operation_id, deleted_pages_row, closed_active_page, warnings (orphan/index notes).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "page_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).DeleteGraphicsPage(arguments);
                });
        }
    }
}
