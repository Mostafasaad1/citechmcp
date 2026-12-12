using System.Collections.Generic;
using CitechMcp.Core.Projects;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>set_project_includes</c>: atomically replaces one Project's user
    /// <b>Include</b> list in <c>INCLUDE.DBF</c> through the guarded-write
    /// pipeline. Validation rejects missing targets, case-insensitive
    /// duplicates, self-include, and cycles in the proposed graph with
    /// <c>include_broken</c> details (including the cycle path).
    /// V3 (ADR-0019) adds optional <c>mode</c> (<c>replace</c> default,
    /// <c>add</c>, <c>remove</c>) for incremental Include wiring while
    /// keeping V1/V2 calls 100% backwards-compatible.
    /// </summary>
    public static class SetProjectIncludesTool
    {
        public const string ToolName = "set_project_includes";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Atomically set a Project's Include list. Arguments: project_name, includes (array of registered Project names; empty clears the list in replace mode), optional mode: replace (default; the list becomes exactly includes), add (appends non-duplicate canonical names in caller order onto the existing INCLUDE.DBF rows; already-present targets are idempotent), or remove (removes matching case-insensitive targets from the existing rows, preserving remaining order; a requested target that is not currently included fails not_found). Every added/replaced target must be a registered Project whose directory exists; duplicates within the input, self-include, and circular Includes are rejected with include_broken (cycle_path in details). Canonical registered casing is stored. Returns the resolved list plus the resulting Include chain health.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "includes", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } }
                                }
                            },
                            { "mode", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "includes" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new ProjectEngineeringService(context).SetProjectIncludes(arguments);
                });
        }
    }
}
