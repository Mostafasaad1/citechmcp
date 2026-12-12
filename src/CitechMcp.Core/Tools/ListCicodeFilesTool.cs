using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_cicode_files</c>: scans a Project and its recursive
    /// Include chain for top-level <c>.ci</c> Cicode Files, annotated
    /// with source Project.
    /// </summary>
    public static class ListCicodeFilesTool
    {
        public const string ToolName = "list_cicode_files";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List Cicode Files (.ci) across a Project and its recursive Include chain (own Project first, then chain DFS order, then filename), scanning each Project directory's top level only (flat files, no recursion into subfolders; extension matched case-insensitively). "
                + "Arguments: project_name (required). "
                + "Broken/circular Include links do not fail the query; they surface as warnings while resolvable Projects are searched. Takes no lock and is allowed on System Projects. "
                + "Returns cicode_files entries {filename (canonical on-disk casing), source_project, size_bytes, modified_utc, duplicate_in_chain (same lowercase name live in more than one chain Project)}, total_count, and chain_projects. Cicode syntax/semantic validation is delegated to compile_project (Errlog diagnostics surface the .ci filename and line).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Cicode.CicodeFileService(context).ListCicodeFiles(arguments);
                });
        }
    }
}
