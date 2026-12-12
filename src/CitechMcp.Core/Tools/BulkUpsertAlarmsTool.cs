using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>bulk_upsert_alarms</c>: atomic fail-all bulk upsert of DIGITAL
    /// alarms in the own Project with patch semantics. Analog/advanced
    /// writes arrive in a later ticket; rows typed analog/advanced fail
    /// validation here.
    /// </summary>
    public static class BulkUpsertAlarmsTool
    {
        public const string ToolName = "bulk_upsert_alarms";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch DIGITAL Alarms in one Project in a single atomic batch (all-or-nothing). "
                + "Arguments: project_name (required), alarms (required array of domain-shaped objects using ONLY: name, type, display_name, description, cluster, category, equipment, item, area, var_a, var_b, delay, comment). "
                + "Identity is name (DBF TAG), project-wide across subtypes, matched case-insensitively with caller casing stored; display_name (DBF NAME) is a separate field and duplicates never block. type must be 'digital' when present; 'analog'/'advanced' values fail validation in this ticket. "
                + "Patch semantics: omitted fields keep existing values, explicit empty/null clears a field, missing fields on create default to blank. "
                + "Every merged row is validated before any write: cluster/category/equipment must exist live across the Project or its Include chain when non-empty; var_a/var_b plain identifiers must resolve to live Variable Tags across the chain, while expression-shaped values pass with non-blocking unresolved_reference warnings; values are width/ANSI validated against the live digalm.DBF header. "
                + "Duplicate names in the batch, names live only in an Include (any subtype), or names on an own analog/advanced row fail the whole batch with no writes; a single own digital live row is the patch target. "
                + "Returns created and updated alarm names, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, stale .ndx removal and index rebuild.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "alarms", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "alarms" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Alarms.AlarmService(context).BulkUpsertAlarms(arguments);
                });
        }
    }
}
