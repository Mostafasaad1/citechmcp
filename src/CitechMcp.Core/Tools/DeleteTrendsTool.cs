using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_trends</c>: logical (dBASE deleted-flag) deletes of
    /// Trend Tags in the own Project, all-or-nothing per batch.
    /// </summary>
    public static class DeleteTrendsTool
    {
        public const string ToolName = "delete_trends";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Logically delete Trends (Trend Tags) from one Project in a single atomic batch (all-or-nothing, no force parameter: trends are leaf records). "
                + "Arguments: project_name (required), names (required array of trend names = NAME, matched case-insensitively against live rows in the own Project only). "
                + "Each name must be live on exactly one own-Project trend.dbf row or the whole batch fails: missing names are listed as not_found, names live on multiple own rows fail as ambiguous duplicates, and duplicate names in the input fail validation. "
                + "trend.dbf is backed up under the operation_id before any write. "
                + "Returns deleted names, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, stale .ndx removal and index rebuild.",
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
                    return new Trends.TrendService(context).DeleteTrends(arguments);
                });
        }
    }
}
