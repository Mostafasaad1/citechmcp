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
                + "Arguments: project_name, page_name (required), optional template_name, optional overwrite (boolean, default false), optional set_as_startup (boolean, default false; ticket #59 scoped ADR-0018 amendment — when true, Studio Lockout and Runtime Lockout are enforced before any Builder call, the page is created, and [Page]Startup is atomically upserted into param.dbf with a Snapshot Backup under the same operation_id, plus [MultiMonitors]StartupPageScreen1 when SA_Include is in the Include chain or param.dbf already has a [MultiMonitors] row; returns startup_parameters_written; when false the V1-V3.2 path is unchanged with no lockout and no param.dbf write). "
                + "template_name forms: '<style>' (a .ctt stem in the Project/Include chain; the bridge picks the style's default template), '<style>.ctt', or '<style>.<template>'. "
                + "Fails validation_failed when the page name already exists as a live PAGES row or .ctg file (orphans included, case-insensitive) unless overwrite:true is passed: then the existing page is backed up first (.ctg/.ctF when present plus PAGES.DBF under one operation_id) and rebuilt from the named Template (PageNew + PageSaveAs silently replaces, ADR 0015 Lane B); overwrite:true on a non-existent page behaves as a normal create. Template resolution failures list the available templates. "
                + "System Projects are blocked; the per-Project write lock is held across the operation and a Snapshot Backup of PAGES.DBF is taken first (operation_id returned). "
                + "No Studio Lockout by default: this is a Graphics Builder session operation, not a configuration-table write (the set_as_startup:true lane above is the sole scoped exception). "
                + "Returns project_name, page_name, template resolution, operation_id, backups, has_file/has_pages_row, verified_via, overwritten, and startup_parameters_written when set_as_startup:true.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "template_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "overwrite", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "set_as_startup", new Dictionary<string, object> { { "type", "boolean" } } }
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
