using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>bulk_upsert_variable_tags</c>: atomic fail-all bulk upsert of
    /// Variable Tags in the own Project with patch semantics. Every merged
    /// row is validated (frozen type enum, IO Device/Cluster/Equipment
    /// existence across the Include chain, duplicate names, field widths)
    /// before any write, behind the full write-guard chain.
    /// </summary>
    public static class BulkUpsertVariableTagsTool
    {
        public const string ToolName = "bulk_upsert_variable_tags";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch Variable Tags in one Project in a single atomic batch (all-or-nothing). "
                + "Arguments: project_name (required), tags (required array of domain-shaped objects using ONLY: name, type, io_device, address, cluster, equipment, item, comment, raw_zero, raw_full, eng_zero, eng_full, eng_units). "
                + "Patch semantics: omitted fields keep existing values, explicit empty/null clears a field, missing fields on create default to blank. "
                + "Every merged row is validated before any write: name non-empty and within width, type one of DIGITAL/INT/LONG/REAL/STRING, io_device must exist as a live units NAME in the Project or its Include chain, cluster/equipment must exist when non-empty, supplied scaling fields must be numeric. "
                + "Duplicate names in the batch or against the Include chain fail the whole batch with no writes. "
                + "Returns created and updated tag names, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, per-Project write lock, atomic swap, and stale .ndx removal.",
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
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "tags" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Tags.VariableTagService(context).BulkUpsertVariableTags(arguments);
                });
        }
    }
}
