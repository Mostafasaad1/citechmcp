using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>find_tag_references</c>: trace every reference to one or more
    /// Variable Tags across DBF tables, Cicode files and (optionally)
    /// Graphics Pages (issue #70, offline read-only).
    /// </summary>
    public static class FindTagReferencesTool
    {
        public const string ToolName = "find_tag_references";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Trace all references to one or more Variable Tags across VARIABLE.DBF (definitions), DIGALM/ANAALM/ADVALM alarms, TREND.DBF, EQUIP.DBF and all .ci Cicode Files (token-aware scan ignoring //, /* */ and ! comments and string literals; each Cicode reference carries file/line/column/snippet). "
                + "Arguments: project_name (required); tags (optional non-empty string array of exact tag names) and/or pattern (optional; with * or ? an anchored case-insensitive wildcard match, otherwise a case-insensitive substring match) — at least one of tags/pattern is required; include_chain (default false) also searches the recursive Include chain; include_graphics_pages (default false) additionally scans Graphics Page object text/display/animation/symbol_set/touch/movement/slider/trend expressions read-only through the Graphics Builder bridge (an unavailable bridge degrades to a non-blocking warning); graphics_pages (optional string array of specific page names in the Project's own PAGES.DBF to scan — implies include_graphics_pages:true when omitted). "
                + "Returns tags (tag, requested_tag, found_in_variable_dbf, total_reference_count, references_by_category counts, references with category/source_project/location/symbol plus file/line/column/snippet for Cicode and page_name/animation_number/field for Graphics Pages), total_reference_count, matched_tag_count. Read-only and offline by default: no Studio Lockout or Runtime Lockout applies.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "tags", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } }
                                }
                            },
                            { "pattern", new Dictionary<string, object> { { "type", "string" } } },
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
                    return new Audit.ProjectAuditService(context).FindTagReferences(arguments);
                });
        }
    }
}
