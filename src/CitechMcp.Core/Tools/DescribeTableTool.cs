using System.Collections.Generic;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>describe_table</c>: returns the domain table name, the real DBF file
    /// name, and the live header fields (name/width/type) read from the target
    /// Project's table file. Covers the eight Topology tables plus
    /// <c>variable_tags</c> and <c>equipment</c> (schema only here).
    /// <c>project_name</c> is required, like every project-scoped tool
    /// (stateless targeting: the server holds no active-Project state).
    /// </summary>
    public static class DescribeTableTool
    {
        public const string ToolName = "describe_table";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Describe a Citect configuration table: domain table name, real dbf_file, and live header fields (name, width in bytes, type) read from the Project's .dbf file. "
                + "Covers the Topology tables (cluster, computer, board, port, io_device, alarm_server, trend_server, report_server) plus variable_tags and equipment (schema only). "
                + "Arguments: table (required), project_name (required).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "table", new Dictionary<string, object> { { "type", "string" } } },
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "table", "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new TopologyRecordService(context).DescribeTable(arguments);
                });
        }
    }
}
