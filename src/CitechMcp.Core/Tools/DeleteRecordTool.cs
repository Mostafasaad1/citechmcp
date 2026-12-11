using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_record</c>: logically deletes one Topology record by identity
    /// key. Without <c>force</c>, dependent Topology records block the delete
    /// and are listed; with <c>force=true</c>, dependents cascade logically as
    /// one validated batch and the full affected manifest is returned.
    /// </summary>
    public static class DeleteRecordTool
    {
        public const string ToolName = "delete_record";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Logically delete one Topology record (cluster, computer, board, port, io_device, alarm_server, trend_server, report_server). "
                + "Arguments: table, project_name, key (object with the table's identity-key fields), force (default false). "
                + "Without force, dependent records block the delete and are listed; with force=true the delete cascades over Topology dependents and returns the full affected manifest. "
                + "Enforces the full write-guard chain including Snapshot Backup, atomic swap, and stale .ndx removal.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "table", new Dictionary<string, object> { { "type", "string" } } },
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "key", new Dictionary<string, object> { { "type", "object" } } },
                            { "force", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "table", "project_name", "key" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).DeleteRecord(arguments);
                });
        }
    }
}
