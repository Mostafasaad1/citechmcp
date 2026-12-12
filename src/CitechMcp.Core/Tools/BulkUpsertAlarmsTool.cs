using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>bulk_upsert_alarms</c>: atomic fail-all bulk upsert of DIGITAL,
    /// ANALOG, and ADVANCED alarms in the own Project with patch semantics,
    /// selected per record by the <c>type</c> discriminator (absent/empty/
    /// null defaults to digital).
    /// </summary>
    public static class BulkUpsertAlarmsTool
    {
        public const string ToolName = "bulk_upsert_alarms";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch Alarms (digital, analog, or advanced) in one Project in a single atomic batch (all-or-nothing; one batch may mix subtypes). "
                + "Arguments: project_name (required), alarms (required array of domain-shaped objects). "
                + "Common fields: name, type, display_name, cluster, category, equipment, item, area, comment. Digital adds: description, var_a, var_b, delay. Analog adds: var, setpoint, high_high, high, low, low_low, deviation, rate, deadband, format, hh_delay, h_delay, l_delay, ll_delay, dev_delay, sequence. Advanced adds: description, expr, sequence, delay. Fields belonging to another subtype are rejected per row. "
                + "Identity is name (DBF TAG), project-wide across subtypes, matched case-insensitively with caller casing stored; display_name (DBF NAME) is a separate field and duplicates never block. type must be 'digital', 'analog', or 'advanced' when present (absent/empty/null means digital). "
                + "Patch semantics: omitted fields keep existing values, explicit empty/null clears a field, missing fields on create default to blank; a single own live row of the record's subtype is the patch target. "
                + "Every merged row is validated before any write: cluster/category/equipment must exist live across the Project or its Include chain when non-empty; var_a/var_b (digital), var (analog), and expr (advanced) that are plain tokens (optional single leading backslash, then dot/backslash-separated identifier segments with no spaces/operators/parens) must resolve to live Variable Tags across the chain (compared ignoring one optional leading backslash), while expression-shaped values pass with non-blocking unresolved_reference warnings; analog thresholds (setpoint/high_high/high/low/low_low/deviation/rate/deadband) and delays must be invariant-culture numbers when non-empty (delays also accept the shipped hh:mm:ss shape; ordering is not enforced); values are width/ANSI validated against the record subtype's live DBF header. "
                + "Duplicate names in the batch, names live only in an Include (any subtype), or names live on an own row of a different subtype fail the whole batch with no writes. Every affected subtype table gets its own Snapshot Backup under one operation_id. "
                + "Returns created and updated alarm names, tables/dbf_files affected, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, stale .ndx removal and index rebuild.",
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
