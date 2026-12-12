using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>read_cicode_file</c>: reads one Cicode File, resolving the
    /// own Project first and then the Include chain.
    /// </summary>
    public static class ReadCicodeFileTool
    {
        public const string ToolName = "read_cicode_file";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Read one Cicode File (.ci), resolving the own Project first, then the recursive Include chain in DFS order (filename matched case-insensitively; canonical on-disk casing returned). "
                + "Arguments: project_name (required), filename (required; a single flat .ci name with no separators, traversal, leading dot, or control characters). "
                + "Decoding: a UTF-8 BOM prefix is stripped when present and the bytes are decoded as UTF-8; on invalid UTF-8 the fallback is cp1252 (the decoding used is reported as encoding: utf-8 or cp1252). "
                + "A file missing everywhere fails not_found with the searched chain Projects in details (searched_projects). Takes no lock (broken/circular Include links surface as warnings) and is allowed on System Projects. "
                + "Returns filename, source_project, content, size_bytes, duplicate_in_chain, and encoding. Cicode syntax/semantic validation is delegated to compile_project.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "filename", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "filename" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Cicode.CicodeFileService(context).ReadCicodeFile(arguments);
                });
        }
    }
}
