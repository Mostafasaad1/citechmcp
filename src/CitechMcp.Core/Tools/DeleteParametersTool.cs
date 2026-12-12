using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_parameters</c>: logical (dBASE deleted-flag) deletes of
    /// Project Parameters in the own Project, all-or-nothing per batch
    /// (ticket #36).
    /// </summary>
    public static class DeleteParametersTool
    {
        public const string ToolName = "delete_parameters";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Logically delete Project Parameters from one Project in a single atomic batch (all-or-nothing). "
                + "Arguments: project_name (required), parameters (required array of {section, name} key objects, matched case-insensitively against live rows in the own Project only). "
                + "Each key must be live on exactly one own-Project param.dbf row or the whole batch fails: missing keys are listed as not_found (missing_parameters), duplicate input keys and keys live on multiple own rows fail as validation_failed. "
                + "param.dbf is backed up under the operation_id before any write. "
                + "Returns deleted {section, name} keys (stored casing), operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, and stale .ndx removal (param.dbf is not vendor-indexed, so no index rebuild is requested).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "parameters", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "parameters" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Parameters.ParameterService(context).DeleteParameters(arguments);
                });
        }
    }
}
