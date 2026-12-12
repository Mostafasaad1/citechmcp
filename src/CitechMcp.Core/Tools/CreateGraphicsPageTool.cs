using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>create_graphics_page</c>: create a Graphics Page from a
    /// Template (or blank) under strict identity rules.
    /// </summary>
    public static class CreateGraphicsPageTool
    {
        public const string ToolName = "create_graphics_page";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create a Graphics Page in a Project through the Graphics Builder bridge (COM PageNew + PageSaveAs), optionally based on a Template. "
                + "Arguments: project_name, page_name (required), optional template_name, optional overwrite (boolean, default false). "
                + "template_name forms: '<style>' (a .ctt stem in the Project/Include chain; the bridge picks the style's default template), '<style>.ctt', or '<style>.<template>'. "
                + "Fails validation_failed when the page name already exists as a live PAGES row or .ctg file (orphans included, case-insensitive) unless overwrite:true is passed: then the existing page is backed up first (.ctg/.ctF when present plus PAGES.DBF under one operation_id) and rebuilt from the named Template (PageNew + PageSaveAs silently replaces, ADR 0015 Lane B); overwrite:true on a non-existent page behaves as a normal create. Template resolution failures list the available templates. "
                + "System Projects are blocked; the per-Project write lock is held across the operation and a Snapshot Backup of PAGES.DBF is taken first (operation_id returned). "
                + "No Studio Lockout: this is a Graphics Builder session operation, not a configuration-table write. "
                + "Returns project_name, page_name, template resolution, operation_id, backups, has_file/has_pages_row, verified_via, overwritten.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "template_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "overwrite", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "page_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).CreateGraphicsPage(arguments);
                });
        }
    }
}
