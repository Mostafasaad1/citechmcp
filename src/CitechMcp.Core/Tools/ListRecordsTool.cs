using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_records</c>: lists Topology records from the target Project only
    /// (own-Project; no Include-chain traversal, no lock, no backup). Deleted
    /// rows are hidden unless <c>include_deleted</c> is set (then every row is
    /// flagged with <c>_deleted</c>). Rows sort deterministically by identity
    /// key; duplicate keys in the result set add a <c>duplicate_key</c> warning.
    /// </summary>
    public static class ListRecordsTool
    {
        public const string ToolName = "list_records";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "List records of a Topology table (cluster, computer, board, port, io_device, alarm_server, trend_server, report_server) in one Project. "
                + "Arguments: table, project_name, optional filter (object of field-to-value equality matches), include_deleted (default false), limit (default 500, max 5000), offset (default 0). "
                + "Returns records sorted by identity key, total_count, and truncated. Variable Tags and Equipment are not listable here.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "table", new Dictionary<string, object> { { "type", "string" } } },
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "filter", new Dictionary<string, object> { { "type", "object" } } },
                            { "include_deleted", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "limit", new Dictionary<string, object> { { "type", "integer" } } },
                            { "offset", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object> { "table", "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).ListRecords(arguments);
                });
        }
    }
}
