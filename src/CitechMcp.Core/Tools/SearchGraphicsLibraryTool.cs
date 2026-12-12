using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>search_graphics_library</c>: cached keyword/kind/library
    /// search over Symbols, Super Genies, and Templates across a
    /// Project's full recursive Include chain (ticket #39, ADR-0019).
    /// </summary>
    public static class SearchGraphicsLibraryTool
    {
        public const string ToolName = "search_graphics_library";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Search Symbols, Genies, Super Genies, and Templates across a Project and its recursive Include chain (own Project first, DFS order) "
                + "from an in-memory catalog cached per (project_name, include_chain_fingerprint); INCLUDE.DBF/SYMBOL.DBF/library-file stamp changes invalidate automatically. "
                + "Metadata-only offline directory reads (*.ctt/*.ctl/*.ctm headers + directories, plus live SYMBOL.DBF rows deduplicated against *.ctl entries); "
                + "Graphics Builder is never attached and no previews are captured. "
                + "Arguments: project_name (required), optional query (case-insensitive substring, whitespace-separated tokens must each match name, library, or source_project), "
                + "kind (symbol | genie | super_genie | template; genie matches the super_genie + symbol superset while each entry keeps its own kind; omitted = all kinds), "
                + "library (case-insensitive exact stem, an extension such as .ctl is stripped), limit (default 50, max 500), offset (default 0), "
                + "include_preview (default false; when true an omitted limit defaults to 5 and an explicit limit above 5 fails validation_failed, entries carry preview: null). "
                + "Returns project_name, query, kind, library, include_preview, cached, entries (kind, name, library stem, library_file/file_name, source_project, search_order; "
                + "SYMBOL.DBF-sourced entries also carry type/project/symbol_name), total_count, truncated, limit, offset, kind_counts (symbol/super_genie/template over the filtered set), chain_projects.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "query", new Dictionary<string, object> { { "type", "string" } } },
                            { "kind", new Dictionary<string, object> { { "type", "string" } } },
                            { "library", new Dictionary<string, object> { { "type", "string" } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" } } },
                            { "offset", new Dictionary<string, object> { { "type", "integer" } } },
                            { "include_preview", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).SearchGraphicsLibrary(arguments);
                });
        }
    }
}
