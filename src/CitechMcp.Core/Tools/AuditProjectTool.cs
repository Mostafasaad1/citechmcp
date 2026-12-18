using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>audit_project</c>: deterministic offline Cross-Reference Audit
    /// across DBF tables, Cicode files and (optionally) Graphics Pages
    /// (issue #70, ADR-0024).
    /// </summary>
    public static class AuditProjectTool
    {
        public const string ToolName = "audit_project";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Run a deterministic offline pre-compile Cross-Reference Audit of a Project across its DBF tables, .ci Cicode Files and optionally Graphics Pages. "
                + "Arguments: project_name (required); include_chain (default true — Variable Tags, topology tables and references resolve across the Project plus its recursive Include chain); include_graphics_pages (default false — also scan Graphics Page expressions read-only through the Graphics Builder bridge; an unavailable bridge degrades to a non-blocking warning); graphics_pages (optional string array of specific page names in the Project's own PAGES.DBF to scan — implies include_graphics_pages:true when omitted and avoids scanning dozens of unmodified starter/template pages). "
                + "Checks: duplicate_io_address (error — live Variable Tags sharing a non-empty UNIT/ADDR under the same CLUSTER), dangling_tag_reference (error — tag identifiers used by DIGALM/ANAALM/ADVALM, TREND expressions, Cicode files excluding comments/string literals, Cicode keywords/built-ins, declared functions/parameters/locals and equipment items, or Graphics Pages, that resolve to no live Variable Tag), orphan_variable_tag (info — Variable Tags referenced nowhere), broken_topology_link (error — missing Cluster/IO Device/Alarm Category/Equipment), startup_page_missing (warning — [Page]Startup or [MultiMonitors]StartupPageScreen1 naming an absent page), broken_include_chain (error — unregistered/unresolvable or circular Includes). "
                + "Returns findings (severity error|warning|info, rule_id, location, symbol, message, remediation), summary counts (errors, warnings, info, total, clean = errors == 0) and counts_by_rule. Read-only and offline by default: no Studio Lockout or Runtime Lockout applies.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "include_chain", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "include_graphics_pages", new Dictionary<string, object> { { "type", "boolean" } } },
                            {
                                "graphics_pages", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Audit.ProjectAuditService(context).AuditProject(arguments);
                });
        }
    }
}
