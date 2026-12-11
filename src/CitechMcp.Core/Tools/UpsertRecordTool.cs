using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>upsert_record</c>: patch-upserts one Topology record by its frozen
    /// identity key. Omitted fields keep existing values, explicit empty/null
    /// clears, new records default omitted fields to blank. The merged row is
    /// fully validated (key, ANSI byte widths/types, Topology references)
    /// before any write, behind the full write-guard chain.
    /// </summary>
    public static class UpsertRecordTool
    {
        public const string ToolName = "upsert_record";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch one Topology record (cluster, computer, board, port, io_device, alarm_server, trend_server, report_server). "
                + "Arguments: table, project_name, record (object keyed by DBF field names; identity-key fields are required and matched case-insensitively, caller casing is stored). "
                + "Omitted fields keep existing values; explicit empty or null clears a field. Enforces System Project block, Studio Lockout, per-Project write lock, Snapshot Backup, atomic swap, and stale .ndx removal.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "table", new Dictionary<string, object> { { "type", "string" } } },
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "record", new Dictionary<string, object> { { "type", "object" } } }
                        }
                    },
                    { "required", new List<object> { "table", "project_name", "record" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).UpsertRecord(arguments);
                });
        }
    }
}
