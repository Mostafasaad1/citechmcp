using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_variable_tags</c>: logical (dBASE deleted-flag) deletes of
    /// Variable Tags in the own Project, all-or-nothing per batch.
    /// </summary>
    public static class DeleteVariableTagsTool
    {
        public const string ToolName = "delete_variable_tags";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Logically delete Variable Tags from one Project in a single atomic batch (all-or-nothing). "
                + "Arguments: project_name (required), names (required array of Variable Tag names, matched case-insensitively against live rows in the own Project only). "
                + "Every name must be live in the own Project or the whole batch fails listing the missing names; duplicate names in the input fail validation. "
                + "Graphics references never block deletion. Returns deleted names, operation_id, and Snapshot Backups. "
                + "Enforces System Project block, Studio Lockout, per-Project write lock, atomic swap, and stale .ndx removal.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "names", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "names" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Tags.VariableTagService(context).DeleteVariableTags(arguments);
                });
        }
    }
}
