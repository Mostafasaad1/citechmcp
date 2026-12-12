using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>bulk_upsert_trends</c>: atomic fail-all bulk upsert of Trend
    /// Tags in the own Project with patch semantics over trend.dbf.
    /// </summary>
    public static class BulkUpsertTrendsTool
    {
        public const string ToolName = "bulk_upsert_trends";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch Trends (Trend Tags) in one Project in a single atomic batch (all-or-nothing) over trend.dbf. "
                + "Arguments: project_name (required), trends (required array of domain-shaped objects). "
                + "Fields: name, cluster, expr, trig, sample_period, period, format, eng_units, filename, type, equipment, item, area, comment, eng_zero, eng_full, deadband. Unknown fields are rejected per row. "
                + "Identity is name (DBF NAME), project-wide, matched case-insensitively with caller casing stored. "
                + "Patch semantics: omitted fields keep existing values, explicit empty/null clears a field, missing fields on create default to blank; a single own live row is the patch target. "
                + "Every merged row is validated before any write: cluster/equipment must exist live across the Project or its Include chain when non-empty; expr and trig that are plain tokens (optional single leading backslash, then dot/backslash-separated identifier segments with no spaces/operators/parens) must resolve to live Variable Tags across the chain (compared ignoring one optional leading backslash), while expression-shaped values pass with non-blocking unresolved_reference warnings; sample_period and period must be invariant-culture numbers or hh:mm:ss time values when non-empty (the shipped shapes, e.g. 00:00:02, 00:00:1, 2, 0.100, 24:00:00); deadband, eng_zero, and eng_full must be invariant-culture numbers when non-empty; values are width/ANSI validated against the live trend.dbf header. "
                + "Duplicate names in the batch or names live only in an Include fail the whole batch with no writes. trend.dbf gets a Snapshot Backup under the operation_id. "
                + "Returns created and updated trend names, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, stale .ndx removal and index rebuild.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "trends", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "trends" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Trends.TrendService(context).BulkUpsertTrends(arguments);
                });
        }
    }
}
