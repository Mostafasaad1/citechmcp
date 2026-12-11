using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>bulk_upsert_equipment</c>: atomic fail-all bulk upsert of
    /// Equipment in the own Project with patch semantics. Every merged
    /// row is validated (dot-segment shape, Cluster existence,
    /// Equipment Type existence in EQTYPE, dotted parent prefixes,
    /// duplicate names, field widths) before any write, behind the full
    /// write-guard chain.
    /// </summary>
    public static class BulkUpsertEquipmentTool
    {
        public const string ToolName = "bulk_upsert_equipment";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch Equipment in one Project in a single atomic batch (all-or-nothing). "
                + "Arguments: project_name (required), equipment (required array of domain-shaped objects using ONLY: name, cluster, type, area, location, comment). "
                + "Patch semantics: omitted fields keep existing values, explicit empty/null clears a field, missing fields on create default to blank. "
                + "Equipment identity is NAME alone, project-wide, case-insensitive. "
                + "Every merged row is validated before any write: name non-empty, within width, and without empty dot-segments (no leading/trailing/consecutive dots); "
                + "cluster must exist as a live cluster NAME in the Project or its Include chain when non-empty (blank allowed); "
                + "type is free text (never the tag type enum) and must exist as a live eqtype.DBF NAME in the Project or its Include chain when non-empty (blank allowed); "
                + "every proper dotted parent prefix (e.g. Plant and Plant.Area1 for Plant.Area1.Pump01) must exist live in the own Project, the same batch (any row order), or the Include chain. "
                + "Duplicate names in the batch or against the Include chain fail the whole batch with no writes. "
                + "Returns created and updated equipment names, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, per-Project write lock, atomic swap, and stale .ndx removal.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "equipment", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "equipment" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Equipment.EquipmentService(context).BulkUpsertEquipment(arguments);
                });
        }
    }
}
