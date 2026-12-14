using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>runtime_query_trends</c>: queries archived historical trend
    /// samples from the running <b>Runtime</b> over CtAPI (Issue #73,
    /// ADR-0024 Phase-0 Spike Probe 3) — read-only, no startup flag
    /// required.
    /// </summary>
    public static class RuntimeQueryTrendsTool
    {
        public const string ToolName = "runtime_query_trends";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Query archived historical samples for a Trend Tag from the running Citect Runtime (CtAPI ctFindFirst with the spike-locked 8-arg command TRNQUERY,<endUnixUtc>,<endMs>,<periodSec>,<numSamples>,<tagRef>,0,1 in the table-name slot, filter NULL, on the adapter MTA worker; reads DATETIME/MSECONDS/VALUE/QUALITY via ctGetProperty(DBTYPE_STR) — the documented 10-arg form fails status 274 on this build and is never sent). Read-only, no --allow-runtime-writes required. "
                + "Arguments: trend_name (required), cluster (optional; tagRef becomes cluster.trend_name), start_time + end_time (ISO-8601 UTC strings; either one alone is completed with duration_seconds) OR duration_seconds (default 60, bounded 1..86400, ending at end_time or now), sample_period_seconds (default 2, bounded 1..3600), max_samples (default 200, clamped to max 2000). numSamples sent to Citect = min(max_samples+2, ceil(duration/period)+2). "
                + "Samples are sorted ascending by timestamp CLIENT-SIDE (Citect returns newest-first — enumeration order is never trusted), clipped to [start_time,end_time] and to the latest max_samples. Each sample: {timestamp (ISO-8601 UTC), value, valid, quality, value_type (quality & 0xF), value_quality ((quality >> 4) & 0xF), last_value_quality, partial}; valid means value_type != 0 (None rows are valid:false) and VALUE parses numerically. Statistics over the valid numeric samples in the returned set: {count (returned samples incl. invalid), valid_count, min, max, avg, first_value, last_value, changed (valid_count>=2 and min!=max)} — nulls when no valid samples. Empty lookup (347) fails not_found and malformed search (274) fails validation_failed, both with citect_status/gle in details; disconnected Runtime (gle 2/233) fails validation_failed with reason=runtime_not_running.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "trend_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "cluster", new Dictionary<string, object> { { "type", "string" } } },
                            { "start_time", new Dictionary<string, object> { { "type", "string" } } },
                            { "end_time", new Dictionary<string, object> { { "type", "string" } } },
                            { "duration_seconds", new Dictionary<string, object> { { "type", "integer" } } },
                            { "sample_period_seconds", new Dictionary<string, object> { { "type", "integer" } } },
                            { "max_samples", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object> { "trend_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Runtime.RuntimeService(context).RuntimeQueryTrends(arguments);
                });
        }
    }
}
