using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>import_io_list</c>: Canonical PLC I/O Map bulk import of Variable
    /// Tags plus optional declarative Digital/Analog Alarms and Trend Tags
    /// from inline JSON rows, inline CSV, inline XML, or a CSV/JSON/L5X/XML
    /// file path (Issue #79 also accepts native Rockwell .L5X and Siemens TIA
    /// Portal CSV/XML Vendor PLC Exports). Strict all-or-nothing
    /// pre-validation (ADR-0004), <c>dry_run</c> read-only preview,
    /// configurable <c>conflict_policy</c>, single multi-table Snapshot
    /// Backup and .NDX invalidation on live writes (ADR-0003).
    /// </summary>
    public static class ImportIoListTool
    {
        public const string ToolName = "import_io_list";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Import a Canonical PLC I/O Map or a native Vendor PLC Export into one Project in a single strict all-or-nothing batch (import_io_list). "
                + "Arguments: project_name (required), exactly one of rows (array of canonical row objects), csv_content (RFC-4180 CSV string with header row), xml_content (inline XML string), or file_path (.csv/.json/.l5x/.xml file; JSON array or {rows:[...]}), plus optional dry_run (boolean, default false), conflict_policy ('upsert'|'skip'|'fail', default 'upsert'), default_cluster, format ('auto'|'canonical'|'l5x'|'tia_csv'|'tia_xml', default 'auto' with detection from rows/csv_content/xml_content/file_path), default_unit (alias io_device_name; target IO Device required for vendor formats l5x/tia_csv/tia_xml), tag_prefix (optional prefix sanitized to valid Citect identifiers and prepended to generated tag names), and max_array_elements (integer 1..512, default 64; caps deterministic 1D array flattening). "
                + "Vendor formats: Rockwell .L5X (RSLogix5000Content; controller/program tags, recursive UDT expansion, bounded 1D arrays, ABCLX addresses) and Siemens TIA Portal CSV/XML (SimaticML SW.Tags.PlcTag and SW.Blocks.GlobalDB; S7NT/S7TCP addresses). Unsupported types/addresses and oversized arrays are reported in skipped_rows with warnings, never silently dropped. Responses include detected_format, skipped_rows, and warnings alongside all backward-compatible fields. "
                + "Canonical row fields: name, type (DIGITAL/INT/UINT/LONG/ULONG/REAL/BCD/STRING/BYTE), unit (IO Device), addr, optional cluster (defaults to default_cluster or the single Project cluster), raw_zero, raw_full, eng_zero, eng_full, eng_units, format, comment, equip, item, deadband. Aliases io_device/address/equipment are also accepted. Blank or omitted optional fields keep existing values on update. "
                + "Optional Alarm generation: inline alarm object {kind:'digital'|'analog', name, desc, category, high, high_high, low, low_low, deadband, state_desc} or flat columns alarm_kind, alarm_name, alarm_desc, alarm_category, alarm_high, alarm_high_high, alarm_low, alarm_low_low. Analog thresholds must be numeric and ordered low_low <= low <= high <= high_high. "
                + "Optional Trend Tag generation: inline trend object {enabled, name, sample_period, history_period, type, comment} or flat columns trend_enabled, trend_name, trend_sample_period, trend_history_period, trend_type. "
                + "100% of rows are validated before any write (IO Device/Cluster/Alarm Category/Equipment existence across the Include chain, type, address, intra-batch duplicate names and duplicate (cluster,unit,addr)); any failure writes nothing. conflict_policy 'fail' refuses the entire import naming colliding rows when a tag/alarm/trend already exists. "
                + "dry_run:true returns rows_parsed, tags_to_create/update/skip, alarms_to_create/update/skip, trends_to_create/update/skip, warnings and planned_changes with zero writes, even while Studio/Runtime are running. Live writes enforce System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, one multi-table Snapshot Backup (backup_id/operation_id), atomic swaps and stale .NDX removal.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "rows", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            },
                            { "csv_content", new Dictionary<string, object> { { "type", "string" } } },
                            { "xml_content", new Dictionary<string, object> { { "type", "string" } } },
                            { "file_path", new Dictionary<string, object> { { "type", "string" } } },
                            { "dry_run", new Dictionary<string, object> { { "type", "boolean" } } },
                            { "conflict_policy", new Dictionary<string, object> { { "type", "string" }, { "enum", new List<object> { "upsert", "skip", "fail" } } } },
                            { "default_cluster", new Dictionary<string, object> { { "type", "string" } } },
                            { "format", new Dictionary<string, object> { { "type", "string" }, { "enum", new List<object> { "auto", "canonical", "l5x", "tia_csv", "tia_xml" } } } },
                            { "default_unit", new Dictionary<string, object> { { "type", "string" } } },
                            { "io_device_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "tag_prefix", new Dictionary<string, object> { { "type", "string" } } },
                            { "max_array_elements", new Dictionary<string, object> { { "type", "integer" } } }
                        }
                    },
                    { "required", new List<object> { "project_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Engineering.IoListImportService(context).ImportIoList(arguments);
                });
        }
    }
}
