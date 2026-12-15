using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Xml.Linq;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Engineering
{
    /// <summary>
    /// Canonical PLC I/O Map bulk import (<c>import_io_list</c>, Issue #71 /
    /// ADR-0024): strict all-or-nothing ingestion of Variable Tags plus
    /// optional declarative Digital/Analog Alarms and Trend Tags from inline
    /// JSON rows, inline RFC-4180 CSV, or a CSV/JSON file path. 100% of rows
    /// are pre-validated (required fields, Citect type, IO Device / Cluster /
    /// Alarm Category / Equipment existence across the Project and its
    /// Include chain, analog threshold ordering, intra-batch duplicate tag
    /// names and duplicate (cluster, unit, addr) collisions) before any file
    /// is touched (ADR-0004). <c>dry_run</c> performs a read-only preview
    /// that works while Studio/Runtime are running; live writes enforce the
    /// System Project block, Studio Lockout, Runtime Lockout and the
    /// per-Project write lock, take a single multi-table Snapshot Backup,
    /// apply staged atomic swaps and invalidate stale .NDX indexes
    /// (ADR-0003).
    /// </summary>
    public sealed class IoListImportService
    {
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string DefaultStormMethod = "Floating Point (8-byte samples)";

        /// <summary>Accepted Variable Tag TYPE values (VariableTagService frozen set plus the wider Citect integer/BCD/byte types named for this import).</summary>
        public static readonly IReadOnlyList<string> ValidTypes = new[]
        {
            "DIGITAL", "INT", "UINT", "LONG", "ULONG", "REAL", "BCD", "STRING", "BYTE"
        };

        private const string ActionCreate = "create";
        private const string ActionUpdate = "update";
        private const string ActionSkip = "skip";

        private sealed class AlarmSpec
        {
            public string KindRaw = string.Empty;
            public string Kind = "digital";
            public string Name = string.Empty;
            public string DisplayName = string.Empty;
            public string Desc = string.Empty;
            public string Category = string.Empty;
            public string High = string.Empty;
            public string HighHigh = string.Empty;
            public string Low = string.Empty;
            public string LowLow = string.Empty;
            public string Deadband = string.Empty;
            public string StateDesc = string.Empty;
            public string Format = string.Empty;
            public string Cluster = string.Empty;
            public string Equip = string.Empty;
            public string Item = string.Empty;
            public string Area = string.Empty;
            public string Comment = string.Empty;
            public string Delay = string.Empty;
            public string VarB = string.Empty;
            public string Setpoint = string.Empty;
            public string Deviation = string.Empty;
            public string Rate = string.Empty;
        }

        private sealed class TrendSpec
        {
            public string Name = string.Empty;
            public string SamplePeriod = string.Empty;
            public string HistoryPeriod = string.Empty;
            public string Type = string.Empty;
            public string Comment = string.Empty;
            public string Format = string.Empty;
            public string EngUnits = string.Empty;
            public string EngZero = string.Empty;
            public string EngFull = string.Empty;
            public string Deadband = string.Empty;
            public string Area = string.Empty;
            public string Cluster = string.Empty;
            public string Equip = string.Empty;
            public string Item = string.Empty;
        }

        private sealed class RowPlan
        {
            public int RowIndex;
            public string Name = string.Empty;
            public string Type = string.Empty;
            public string Unit = string.Empty;
            public string Addr = string.Empty;
            public string ClusterSupplied = string.Empty;
            public string ClusterResolved = string.Empty;
            public string Equip = string.Empty;
            public string Item = string.Empty;
            public string Comment = string.Empty;
            public string RawZero = string.Empty;
            public string RawFull = string.Empty;
            public string EngZero = string.Empty;
            public string EngFull = string.Empty;
            public string EngUnits = string.Empty;
            public string Format = string.Empty;
            public string TagDeadband = string.Empty;

            public AlarmSpec Alarm;
            public string AlarmName = string.Empty;
            public string AlarmClusterSupplied = string.Empty;
            public DbfRecord ExistingAlarm;
            public string AlarmSubtypeWire = string.Empty;
            public LoadedTable AlarmTable;
            public string AlarmAction = string.Empty;

            public TrendSpec Trend;
            public string TrendName = string.Empty;
            public DbfRecord ExistingTrend;
            public string TrendAction = string.Empty;

            public DbfRecord ExistingTag;
            public bool IncludeOnlyTag;
            public bool IncludeOnlyAlarm;
            public bool IncludeOnlyTrend;
            public string TagAction = string.Empty;

            public Dictionary<string, string> TagStorage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> AlarmStorage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> TrendStorage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class ParsedInput
        {
            public List<Dictionary<string, object>> Rows = new List<Dictionary<string, object>>();
            public string DetectedFormat = "canonical";
            public List<object> SkippedObjects = new List<object>();
            public List<string> VendorWarnings = new List<string>();
        }

        private readonly ToolContext _context;

        public IoListImportService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // import_io_list
        // ------------------------------------------------------------------

        public ToolResult ImportIoList(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);

            string conflictPolicy = TopologyToolArguments.OptionalString(arguments, "conflict_policy");
            conflictPolicy = string.IsNullOrWhiteSpace(conflictPolicy)
                ? "upsert"
                : conflictPolicy.Trim().ToLowerInvariant();
            if (conflictPolicy != "upsert" && conflictPolicy != "skip" && conflictPolicy != "fail")
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'conflict_policy' must be 'upsert', 'skip', or 'fail'.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "invalid_conflict_policy" },
                        { "conflict_policy", conflictPolicy },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'conflict_policy' must be 'upsert', 'skip', or 'fail'.", "conflict_policy"))
                        }
                    }));
            }

            bool dryRun = TopologyToolArguments.GetBool(arguments, "dry_run", false);

            string defaultCluster = TopologyToolArguments.OptionalString(arguments, "default_cluster");
            if (!string.IsNullOrWhiteSpace(defaultCluster))
            {
                defaultCluster = defaultCluster.Trim();
            }
            else
            {
                defaultCluster = null;
            }

            // Issue #79 (V4.1 Track 2): vendor-format selector and options.
            string formatArg = TopologyToolArguments.OptionalString(arguments, "format");
            string explicitFormat = string.IsNullOrWhiteSpace(formatArg)
                ? "auto"
                : formatArg.Trim().ToLowerInvariant();
            if (explicitFormat != "auto" && explicitFormat != "canonical" && explicitFormat != "l5x"
                && explicitFormat != "tia_csv" && explicitFormat != "tia_xml")
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'format' must be 'auto', 'canonical', 'l5x', 'tia_csv', or 'tia_xml'.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "invalid_format" },
                        { "format", explicitFormat },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'format' must be 'auto', 'canonical', 'l5x', 'tia_csv', or 'tia_xml'.", "format"))
                        }
                    }));
            }

            int maxArrayElements = TopologyToolArguments.GetInt(arguments, "max_array_elements", 64);
            if (maxArrayElements < 1 || maxArrayElements > 512)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'max_array_elements' must be between 1 and 512.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "invalid_max_array_elements" },
                        { "max_array_elements", maxArrayElements },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'max_array_elements' must be between 1 and 512.", "max_array_elements"))
                        }
                    }));
            }

            string defaultUnit = TopologyToolArguments.OptionalString(arguments, "default_unit");
            if (string.IsNullOrWhiteSpace(defaultUnit))
            {
                defaultUnit = TopologyToolArguments.OptionalString(arguments, "io_device_name");
            }

            defaultUnit = string.IsNullOrWhiteSpace(defaultUnit) ? null : defaultUnit.Trim();
            string tagPrefix = TopologyToolArguments.OptionalString(arguments, "tag_prefix");

            // Issue #81: when the target IO Device is an S7NT-family unit,
            // TIA imports must emit the Probe-1-locked S7NT DB syntax
            // (DB10,0.0 / DB10,2 / DB10,4) instead of the generic S7TCP
            // type-suffix forms. Resolution is best-effort here (the import
            // pipeline reports a missing unit honestly later); S7TCP and
            // unknown protocols keep the historical forms.
            string defaultUnitProtocol = ResolveUnitProtocol(projectName, defaultUnit);
            bool s7NtSyntax = ProtocolAddressValidator.IsS7NtProtocol(defaultUnitProtocol);

            ParsedInput parsed = ParseInput(
                arguments, projectName, explicitFormat, defaultUnit, tagPrefix, maxArrayElements, s7NtSyntax);

            if (!string.Equals(parsed.DetectedFormat, "canonical", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(defaultUnit))
            {
                throw VendorValidation(
                    projectName,
                    "Argument 'default_unit' (or 'io_device_name') is required when importing vendor format '"
                    + parsed.DetectedFormat + "' (Rockwell/Siemens exports do not embed Citect IO Device names).",
                    "default_unit",
                    parsed.DetectedFormat,
                    parsed);
            }

            if (parsed.Rows.Count == 0)
            {
                throw VendorValidation(
                    projectName,
                    "The " + parsed.DetectedFormat + " input contains no importable rows "
                    + "(all entries were skipped; see skipped_rows).",
                    "rows",
                    parsed.DetectedFormat,
                    parsed);
            }

            List<Dictionary<string, object>> rawRows = string.Equals(parsed.DetectedFormat, "canonical", StringComparison.OrdinalIgnoreCase)
                ? ApplyCanonicalDefaults(parsed.Rows, defaultUnit, tagPrefix)
                : parsed.Rows;

            if (dryRun)
            {
                return ExecuteImport(projectName, rawRows, conflictPolicy, defaultCluster, dryRun: true,
                    detectedFormat: parsed.DetectedFormat,
                    skippedRows: parsed.SkippedObjects,
                    vendorWarnings: parsed.VendorWarnings);
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                return ExecuteImport(projectName, rawRows, conflictPolicy, defaultCluster, dryRun: false,
                    detectedFormat: parsed.DetectedFormat,
                    skippedRows: parsed.SkippedObjects,
                    vendorWarnings: parsed.VendorWarnings);
            }
        }

        /// <summary>
        /// Best-effort PROTOCOL lookup for one IO Device name across the
        /// Project + Include chain (own Project first). Returns null when
        /// the unit or its protocol cannot be resolved; the import pipeline
        /// then reports missing units honestly during validation. Read-only:
        /// safe for dry runs while Studio/Runtime are running.
        /// </summary>
        private string ResolveUnitProtocol(string projectName, string defaultUnit)
        {
            if (string.IsNullOrWhiteSpace(defaultUnit))
            {
                return null;
            }

            try
            {
                ChainResult chain = BuildChain(projectName);
                foreach (ChainProject project in chain.Projects)
                {
                    LoadedTable units;
                    bool found;
                    string parseError;
                    if (!TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.IoDevice), out units, out found, out parseError))
                    {
                        continue;
                    }

                    foreach (DbfRecord record in units.Table.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        if (string.Equals(FieldString(record.Values, "NAME"), defaultUnit.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            string protocol = FieldString(record.Values, "PROTOCOL");
                            return protocol.Length == 0 ? null : protocol;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Best-effort pre-parse resolution only; ExecuteImport
                // rebuilds the chain and fails honestly for bad projects.
            }

            return null;
        }

        private static ToolException VendorValidation(
            string projectName,
            string message,
            string field,
            string detectedFormat,
            ParsedInput parsed)
        {
            List<string> warnings = parsed != null && parsed.VendorWarnings != null
                ? new List<string>(parsed.VendorWarnings)
                : new List<string>();
            List<object> skipped = parsed != null && parsed.SkippedObjects != null
                ? parsed.SkippedObjects
                : new List<object>();
            return TopologyToolArguments.Validation(
                message,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "detected_format", detectedFormat ?? string.Empty },
                    { "skipped_rows", skipped },
                    { "warnings", warnings.Cast<object>().ToList() },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, field)) }
                }));
        }

        private static ToolException FormatMismatchValidation(
            string projectName,
            string explicitFormat,
            string detectedFormat,
            string field)
        {
            string message = "Argument 'format' value '" + explicitFormat
                + "' does not match the detected input format '" + detectedFormat + "'.";
            return TopologyToolArguments.Validation(
                message,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "detected_format", detectedFormat ?? string.Empty },
                    { "format", explicitFormat ?? string.Empty },
                    { "skipped_rows", new List<object>() },
                    { "warnings", new List<object>() },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, field)) }
                }));
        }

        private static void EnsureExplicitFormatMatches(string projectName, string explicitFormat, string detectedFormat, string field)
        {
            if (!string.Equals(explicitFormat, "auto", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(explicitFormat, detectedFormat, StringComparison.OrdinalIgnoreCase))
            {
                throw FormatMismatchValidation(projectName, explicitFormat, detectedFormat, field);
            }
        }

        private static List<Dictionary<string, object>> ApplyCanonicalDefaults(
            List<Dictionary<string, object>> rows,
            string defaultUnit,
            string tagPrefix)
        {
            string sanitizedPrefix = VendorPlcNaming.SanitizeCore(tagPrefix);
            List<Dictionary<string, object>> result = new List<Dictionary<string, object>>();
            foreach (Dictionary<string, object> row in rows)
            {
                Dictionary<string, object> copy = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, object> entry in row)
                {
                    copy[entry.Key] = entry.Value;
                }

                if (sanitizedPrefix.Length > 0)
                {
                    string existingName = GetString(row, "name", "tag_name", "tagname");
                    if (existingName.Length > 0)
                    {
                        RemoveKeys(copy, "name", "tag_name", "tagname");
                        copy["name"] = VendorPlcNaming.ApplyPrefix(tagPrefix, existingName);
                    }
                }

                if (!string.IsNullOrWhiteSpace(defaultUnit))
                {
                    string existingUnit = GetString(row, "unit", "io_device", "iodevice", "device");
                    if (existingUnit.Length == 0)
                    {
                        RemoveKeys(copy, "unit", "io_device", "iodevice", "device");
                        copy["unit"] = defaultUnit.Trim();
                    }
                }

                result.Add(copy);
            }

            return result;
        }

        private static void RemoveKeys(Dictionary<string, object> row, params string[] aliases)
        {
            List<string> toRemove = new List<string>();
            foreach (string key in row.Keys)
            {
                foreach (string alias in aliases)
                {
                    if (string.Equals(key.Trim(), alias, StringComparison.OrdinalIgnoreCase))
                    {
                        toRemove.Add(key);
                        break;
                    }
                }
            }

            foreach (string key in toRemove)
            {
                row.Remove(key);
            }
        }

        private ToolResult ExecuteImport(
            string projectName,
            List<Dictionary<string, object>> rawRows,
            string conflictPolicy,
            string defaultCluster,
            bool dryRun,
            string detectedFormat,
            List<object> skippedRows,
            List<string> vendorWarnings)
        {
            ChainResult chain = BuildChain(projectName);
            LoadedTable ownVariable = LoadOwnTable(chain.Own, DomainTableCatalog.Get(DomainTable.VariableTags), "NAME", "variable_tags");
            chain.Own.VariableTable = ownVariable;
            LoadChainOptionalTables(chain);

            List<object> issues = new List<object>();
            List<object> duplicateEntries = new List<object>();
            List<object> conflictEntries = new List<object>();

            // First pass: extraction (alarm/trend table needs drive loads).
            List<RowPlan> plans = new List<RowPlan>();
            for (int i = 0; i < rawRows.Count; i++)
            {
                RowPlan plan = ExtractRowPlan(rawRows[i], i, issues);
                plans.Add(plan);
            }

            LoadedTable ownDigital = null;
            LoadedTable ownAnalog = null;
            LoadedTable ownAdvanced = null;
            LoadedTable ownTrend = null;
            bool needDigital = plans.Any(p => p.Alarm != null && p.Alarm.Kind == "digital");
            bool needAnalog = plans.Any(p => p.Alarm != null && p.Alarm.Kind == "analog");
            bool needTrend = plans.Any(p => p.Trend != null);

            if (needDigital)
            {
                ownDigital = LoadOwnTable(chain.Own, DomainTableCatalog.Get(DomainTable.DigitalAlarm), "TAG", "digital_alarm");
                chain.Own.DigitalTable = ownDigital;
            }
            else
            {
                ownDigital = LoadOwnOptionalTable(chain.Own, DomainTableCatalog.Get(DomainTable.DigitalAlarm));
            }

            if (needAnalog)
            {
                ownAnalog = LoadOwnTable(chain.Own, DomainTableCatalog.Get(DomainTable.AnalogAlarm), "TAG", "analog_alarm");
                chain.Own.AnalogTable = ownAnalog;
            }
            else
            {
                ownAnalog = LoadOwnOptionalTable(chain.Own, DomainTableCatalog.Get(DomainTable.AnalogAlarm));
            }

            ownAdvanced = LoadOwnOptionalTable(chain.Own, DomainTableCatalog.Get(DomainTable.AdvancedAlarm));

            if (needTrend)
            {
                ownTrend = LoadOwnTable(chain.Own, DomainTableCatalog.Get(DomainTable.Trend), "NAME", "trend");
                chain.Own.TrendTable = ownTrend;
            }
            else
            {
                ownTrend = LoadOwnOptionalTable(chain.Own, DomainTableCatalog.Get(DomainTable.Trend));
            }

            ReferenceSets references = BuildReferenceSets(chain);
            HashSet<string> includeTagNames = BuildIncludeNames(chain, 0);
            HashSet<string> includeAlarmNames = BuildIncludeNames(chain, 1);
            HashSet<string> includeTrendNames = BuildIncludeNames(chain, 2);

            Dictionary<string, List<DbfRecord>> ownTagsByName = IndexByName(ownVariable, "NAME");
            Dictionary<string, List<DbfRecord>> ownDigitalByTag = IndexByName(ownDigital, "TAG");
            Dictionary<string, List<DbfRecord>> ownAnalogByTag = IndexByName(ownAnalog, "TAG");
            Dictionary<string, List<DbfRecord>> ownAdvancedByTag = IndexByName(ownAdvanced, "TAG");
            Dictionary<string, List<DbfRecord>> ownTrendsByName = IndexByName(ownTrend, "NAME");
            Dictionary<string, List<DbfRecord>> ownAddressIndex = BuildAddressIndex(ownVariable);

            foreach (RowPlan plan in plans)
            {
                ResolvePlan(plan, ownTagsByName, ownDigitalByTag, ownAnalogByTag, ownAdvancedByTag,
                    ownTrendsByName, includeTagNames, includeAlarmNames, includeTrendNames,
                    references, defaultCluster, ownVariable,
                    ownDigital, ownAnalog, ownTrend,
                    issues, duplicateEntries);
            }

            // Issue #81: non-blocking protocol address warnings for every
            // imported row (canonical and vendor), resolved through the
            // target unit's PROTOCOL across the Include chain. Warnings
            // ride both dry-run and live responses and never block writes.
            List<string> protocolWarnings = new List<string>();
            foreach (RowPlan plan in plans)
            {
                if (plan.Unit.Length == 0)
                {
                    continue;
                }

                string protocol;
                if (!references.ProtocolByUnitUpper.TryGetValue(plan.Unit.ToUpperInvariant(), out protocol)
                    || protocol.Length == 0)
                {
                    continue;
                }

                foreach (string warning in ProtocolAddressValidator.Validate(protocol, plan.Addr, plan.Type))
                {
                    protocolWarnings.Add("protocol_address_warning: Variable Tag '" + plan.Name
                        + "' on IO Device '" + plan.Unit + "' (PROTOCOL=" + protocol
                        + ", TYPE=" + plan.Type + "): " + warning);
                }
            }

            CollectIntraBatchDuplicates(plans, issues, duplicateEntries);
            CollectExistingAddressCollisions(plans, ownAddressIndex, issues, duplicateEntries);
            ResolveConflictActions(plans, conflictPolicy, issues, conflictEntries);

            if (issues.Count > 0)
            {
                List<string> mergedWarnings = new List<string>();
                if (vendorWarnings != null)
                {
                    mergedWarnings.AddRange(vendorWarnings);
                }

                mergedWarnings.AddRange(chain.Warnings);
                mergedWarnings.AddRange(protocolWarnings);
                Dictionary<string, object> details = new Dictionary<string, object>
                {
                    { "project_name", chain.Own.Name },
                    { "dry_run", dryRun },
                    { "conflict_policy", conflictPolicy },
                    { "rows_parsed", plans.Count },
                    { "detected_format", detectedFormat ?? "canonical" },
                    { "skipped_rows", skippedRows ?? new List<object>() },
                    { "warnings", mergedWarnings.Cast<object>().ToList() },
                    { "issues", issues }
                };
                if (duplicateEntries.Count > 0)
                {
                    details["duplicates"] = duplicateEntries;
                }

                if (conflictEntries.Count > 0)
                {
                    details["conflicts"] = conflictEntries;
                }

                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "import_io_list failed validation; no values were written.",
                    details);
            }

            List<string> warnings = new List<string>();
            if (vendorWarnings != null)
            {
                warnings.AddRange(vendorWarnings);
            }

            warnings.AddRange(chain.Warnings);
            warnings.AddRange(protocolWarnings);

            if (dryRun)
            {
                return BuildDryRunResult(chain, plans, warnings, conflictPolicy, detectedFormat, skippedRows);
            }

            return BuildLiveResult(chain, plans, warnings, conflictPolicy,
                ownVariable, ownDigital, ownAnalog, ownTrend, detectedFormat, skippedRows);
        }

        // ------------------------------------------------------------------
        // Row extraction
        // ------------------------------------------------------------------

        private static RowPlan ExtractRowPlan(Dictionary<string, object> row, int rowIndex, List<object> issues)
        {
            RowPlan plan = new RowPlan { RowIndex = rowIndex };
            plan.Name = GetString(row, "name", "tag_name", "tagname");
            plan.Type = GetString(row, "type", "data_type", "datatype");
            plan.Unit = GetString(row, "unit", "io_device", "iodevice", "device");
            plan.Addr = GetString(row, "addr", "address");
            plan.ClusterSupplied = GetString(row, "cluster");
            plan.Equip = GetString(row, "equip", "equipment");
            plan.Item = GetString(row, "item");
            plan.Comment = GetString(row, "comment", "description");
            plan.RawZero = GetString(row, "raw_zero");
            plan.RawFull = GetString(row, "raw_full");
            plan.EngZero = GetString(row, "eng_zero");
            plan.EngFull = GetString(row, "eng_full");
            plan.EngUnits = GetString(row, "eng_units", "eng_unit");
            plan.Format = GetString(row, "format");
            plan.TagDeadband = GetString(row, "deadband");

            plan.Alarm = ExtractAlarmSpec(row, rowIndex, issues);
            plan.Trend = ExtractTrendSpec(row, rowIndex, issues);
            return plan;
        }

        private static AlarmSpec ExtractAlarmSpec(Dictionary<string, object> row, int rowIndex, List<object> issues)
        {
            // Flat CSV-style fields.
            AlarmSpec flat = new AlarmSpec
            {
                KindRaw = GetString(row, "alarm_kind", "alarm_type"),
                Name = GetString(row, "alarm_name"),
                Desc = FirstNonEmpty(GetString(row, "alarm_desc", "alarm_description"), string.Empty),
                DisplayName = GetString(row, "alarm_display_name"),
                Category = GetString(row, "alarm_category"),
                High = GetString(row, "alarm_high"),
                HighHigh = GetString(row, "alarm_high_high"),
                Low = GetString(row, "alarm_low"),
                LowLow = GetString(row, "alarm_low_low"),
                Deadband = GetString(row, "alarm_deadband"),
                StateDesc = GetString(row, "alarm_state_desc", "alarm_state_description"),
                Format = GetString(row, "alarm_format"),
                Cluster = GetString(row, "alarm_cluster"),
                Equip = GetString(row, "alarm_equip", "alarm_equipment"),
                Item = GetString(row, "alarm_item"),
                Area = GetString(row, "alarm_area"),
                Comment = GetString(row, "alarm_comment"),
                Delay = GetString(row, "alarm_delay"),
                VarB = GetString(row, "alarm_var_b"),
                Setpoint = GetString(row, "alarm_setpoint"),
                Deviation = GetString(row, "alarm_deviation"),
                Rate = GetString(row, "alarm_rate")
            };
            bool flatHasAlarm =
                !string.IsNullOrWhiteSpace(flat.KindRaw) || !string.IsNullOrWhiteSpace(flat.Name)
                || !string.IsNullOrWhiteSpace(flat.Desc) || !string.IsNullOrWhiteSpace(flat.DisplayName)
                || !string.IsNullOrWhiteSpace(flat.Category) || !string.IsNullOrWhiteSpace(flat.High)
                || !string.IsNullOrWhiteSpace(flat.HighHigh) || !string.IsNullOrWhiteSpace(flat.Low)
                || !string.IsNullOrWhiteSpace(flat.LowLow) || !string.IsNullOrWhiteSpace(flat.Deadband)
                || !string.IsNullOrWhiteSpace(flat.StateDesc) || !string.IsNullOrWhiteSpace(flat.Format)
                || !string.IsNullOrWhiteSpace(flat.Cluster) || !string.IsNullOrWhiteSpace(flat.Equip)
                || !string.IsNullOrWhiteSpace(flat.Item) || !string.IsNullOrWhiteSpace(flat.Area)
                || !string.IsNullOrWhiteSpace(flat.Comment) || !string.IsNullOrWhiteSpace(flat.Delay)
                || !string.IsNullOrWhiteSpace(flat.Setpoint) || !string.IsNullOrWhiteSpace(flat.Deviation)
                || !string.IsNullOrWhiteSpace(flat.Rate);

            bool? enabled = null;
            object flatEnabledRaw;
            if (TryGetRaw(row, new[] { "alarm_enabled" }, out flatEnabledRaw))
            {
                bool parsed;
                if (TryParseBool(flatEnabledRaw, out parsed))
                {
                    enabled = parsed;
                }
            }

            // Nested object.
            AlarmSpec nested = null;
            bool nestedPresent = false;
            object alarmRaw;
            if (TryGetRaw(row, new[] { "alarm" }, out alarmRaw) && alarmRaw != null)
            {
                Dictionary<string, object> alarmDict = TopologyToolArguments.AsDictionary(alarmRaw);
                if (alarmDict == null)
                {
                    issues.Add(Issue(rowIndex, null, "alarm", null,
                        "Field 'alarm' must be an object with kind/name/desc/category/thresholds or null."));
                }
                else
                {
                    nestedPresent = true;
                    nested = new AlarmSpec
                    {
                        KindRaw = GetString(alarmDict, "kind", "type", "alarm_kind", "alarm_type"),
                        Name = GetString(alarmDict, "name", "alarm_name", "tag"),
                        Desc = GetString(alarmDict, "desc", "description", "alarm_desc"),
                        DisplayName = GetString(alarmDict, "display_name", "alarm_display_name"),
                        Category = GetString(alarmDict, "category", "alarm_category"),
                        High = GetString(alarmDict, "high", "alarm_high", "high_limit"),
                        HighHigh = GetString(alarmDict, "high_high", "highhigh", "alarm_high_high"),
                        Low = GetString(alarmDict, "low", "alarm_low", "low_limit"),
                        LowLow = GetString(alarmDict, "low_low", "lowlow", "alarm_low_low"),
                        Deadband = GetString(alarmDict, "deadband", "alarm_deadband"),
                        StateDesc = GetString(alarmDict, "state_desc", "state_description", "alarm_state_desc"),
                        Format = GetString(alarmDict, "format", "alarm_format"),
                        Cluster = GetString(alarmDict, "cluster", "alarm_cluster"),
                        Equip = GetString(alarmDict, "equip", "equipment", "alarm_equip", "alarm_equipment"),
                        Item = GetString(alarmDict, "item", "alarm_item"),
                        Area = GetString(alarmDict, "area", "alarm_area"),
                        Comment = GetString(alarmDict, "comment", "alarm_comment"),
                        Delay = GetString(alarmDict, "delay", "alarm_delay"),
                        VarB = GetString(alarmDict, "var_b", "alarm_var_b"),
                        Setpoint = GetString(alarmDict, "setpoint", "alarm_setpoint"),
                        Deviation = GetString(alarmDict, "deviation", "alarm_deviation"),
                        Rate = GetString(alarmDict, "rate", "alarm_rate")
                    };
                    object nestedEnabledRaw;
                    if (TryGetRaw(alarmDict, new[] { "enabled" }, out nestedEnabledRaw))
                    {
                        bool parsed;
                        if (TryParseBool(nestedEnabledRaw, out parsed))
                        {
                            enabled = parsed;
                        }
                    }
                }
            }

            if (enabled.HasValue && !enabled.Value)
            {
                return null;
            }

            AlarmSpec spec;
            if (nestedPresent)
            {
                spec = nested;
                OverlayIfEmpty(spec, flat);
            }
            else if (flatHasAlarm)
            {
                spec = flat;
            }
            else
            {
                return null;
            }

            // Kind resolution.
            string kind = (spec.KindRaw ?? string.Empty).Trim().ToLowerInvariant();
            if (kind.Length == 0)
            {
                bool hasAnalogField =
                    !string.IsNullOrWhiteSpace(spec.High) || !string.IsNullOrWhiteSpace(spec.HighHigh)
                    || !string.IsNullOrWhiteSpace(spec.Low) || !string.IsNullOrWhiteSpace(spec.LowLow)
                    || !string.IsNullOrWhiteSpace(spec.Deadband) || !string.IsNullOrWhiteSpace(spec.Setpoint)
                    || !string.IsNullOrWhiteSpace(spec.Deviation) || !string.IsNullOrWhiteSpace(spec.Rate);
                kind = hasAnalogField ? "analog" : "digital";
                spec.KindRaw = kind;
            }

            spec.Kind = kind;
            return spec;
        }

        private static void OverlayIfEmpty(AlarmSpec target, AlarmSpec overlay)
        {
            if (string.IsNullOrWhiteSpace(target.KindRaw)) target.KindRaw = overlay.KindRaw;
            if (string.IsNullOrWhiteSpace(target.Name)) target.Name = overlay.Name;
            if (string.IsNullOrWhiteSpace(target.Desc)) target.Desc = overlay.Desc;
            if (string.IsNullOrWhiteSpace(target.DisplayName)) target.DisplayName = overlay.DisplayName;
            if (string.IsNullOrWhiteSpace(target.Category)) target.Category = overlay.Category;
            if (string.IsNullOrWhiteSpace(target.High)) target.High = overlay.High;
            if (string.IsNullOrWhiteSpace(target.HighHigh)) target.HighHigh = overlay.HighHigh;
            if (string.IsNullOrWhiteSpace(target.Low)) target.Low = overlay.Low;
            if (string.IsNullOrWhiteSpace(target.LowLow)) target.LowLow = overlay.LowLow;
            if (string.IsNullOrWhiteSpace(target.Deadband)) target.Deadband = overlay.Deadband;
            if (string.IsNullOrWhiteSpace(target.StateDesc)) target.StateDesc = overlay.StateDesc;
            if (string.IsNullOrWhiteSpace(target.Format)) target.Format = overlay.Format;
            if (string.IsNullOrWhiteSpace(target.Cluster)) target.Cluster = overlay.Cluster;
            if (string.IsNullOrWhiteSpace(target.Equip)) target.Equip = overlay.Equip;
            if (string.IsNullOrWhiteSpace(target.Item)) target.Item = overlay.Item;
            if (string.IsNullOrWhiteSpace(target.Area)) target.Area = overlay.Area;
            if (string.IsNullOrWhiteSpace(target.Comment)) target.Comment = overlay.Comment;
            if (string.IsNullOrWhiteSpace(target.Delay)) target.Delay = overlay.Delay;
            if (string.IsNullOrWhiteSpace(target.VarB)) target.VarB = overlay.VarB;
            if (string.IsNullOrWhiteSpace(target.Setpoint)) target.Setpoint = overlay.Setpoint;
            if (string.IsNullOrWhiteSpace(target.Deviation)) target.Deviation = overlay.Deviation;
            if (string.IsNullOrWhiteSpace(target.Rate)) target.Rate = overlay.Rate;
        }

        private static TrendSpec ExtractTrendSpec(Dictionary<string, object> row, int rowIndex, List<object> issues)
        {
            TrendSpec flat = new TrendSpec
            {
                Name = GetString(row, "trend_name"),
                SamplePeriod = GetString(row, "trend_sample_period"),
                HistoryPeriod = FirstNonEmpty(
                    GetString(row, "trend_history_period"),
                    GetString(row, "trend_period")),
                Type = GetString(row, "trend_type"),
                Comment = GetString(row, "trend_comment"),
                Format = GetString(row, "trend_format"),
                EngUnits = GetString(row, "trend_eng_units"),
                EngZero = GetString(row, "trend_eng_zero"),
                EngFull = GetString(row, "trend_eng_full"),
                Deadband = GetString(row, "trend_deadband"),
                Area = GetString(row, "trend_area"),
                Cluster = GetString(row, "trend_cluster"),
                Equip = GetString(row, "trend_equip", "trend_equipment"),
                Item = GetString(row, "trend_item")
            };
            bool flatHasTrend =
                !string.IsNullOrWhiteSpace(flat.Name) || !string.IsNullOrWhiteSpace(flat.SamplePeriod)
                || !string.IsNullOrWhiteSpace(flat.HistoryPeriod) || !string.IsNullOrWhiteSpace(flat.Type)
                || !string.IsNullOrWhiteSpace(flat.Comment) || !string.IsNullOrWhiteSpace(flat.Format)
                || !string.IsNullOrWhiteSpace(flat.EngUnits) || !string.IsNullOrWhiteSpace(flat.EngZero)
                || !string.IsNullOrWhiteSpace(flat.EngFull) || !string.IsNullOrWhiteSpace(flat.Deadband)
                || !string.IsNullOrWhiteSpace(flat.Area) || !string.IsNullOrWhiteSpace(flat.Cluster)
                || !string.IsNullOrWhiteSpace(flat.Equip) || !string.IsNullOrWhiteSpace(flat.Item);

            bool? enabled = null;
            object enabledRaw;
            if (TryGetRaw(row, new[] { "trend_enabled" }, out enabledRaw))
            {
                bool parsed;
                if (TryParseBool(enabledRaw, out parsed))
                {
                    enabled = parsed;
                }
            }

            TrendSpec nested = null;
            bool nestedPresent = false;
            object trendRaw;
            if (TryGetRaw(row, new[] { "trend" }, out trendRaw) && trendRaw != null)
            {
                Dictionary<string, object> trendDict = TopologyToolArguments.AsDictionary(trendRaw);
                if (trendDict == null)
                {
                    issues.Add(Issue(rowIndex, null, "trend", null,
                        "Field 'trend' must be an object with enabled/name/sample_period/history_period/type or null."));
                }
                else
                {
                    nestedPresent = true;
                    nested = new TrendSpec
                    {
                        Name = GetString(trendDict, "name", "trend_name"),
                        SamplePeriod = GetString(trendDict, "sample_period", "sampleperiod", "trend_sample_period"),
                        HistoryPeriod = FirstNonEmpty(
                            GetString(trendDict, "history_period", "trend_history_period"),
                            GetString(trendDict, "period", "trend_period")),
                        Type = GetString(trendDict, "type", "trend_type"),
                        Comment = GetString(trendDict, "comment", "trend_comment"),
                        Format = GetString(trendDict, "format", "trend_format"),
                        EngUnits = GetString(trendDict, "eng_units", "trend_eng_units"),
                        EngZero = GetString(trendDict, "eng_zero", "trend_eng_zero"),
                        EngFull = GetString(trendDict, "eng_full", "trend_eng_full"),
                        Deadband = GetString(trendDict, "deadband", "trend_deadband"),
                        Area = GetString(trendDict, "area", "trend_area"),
                        Cluster = GetString(trendDict, "cluster", "trend_cluster"),
                        Equip = GetString(trendDict, "equip", "equipment", "trend_equip", "trend_equipment"),
                        Item = GetString(trendDict, "item", "trend_item")
                    };
                    object nestedEnabledRaw;
                    if (TryGetRaw(trendDict, new[] { "enabled" }, out nestedEnabledRaw))
                    {
                        bool parsed;
                        if (TryParseBool(nestedEnabledRaw, out parsed))
                        {
                            enabled = parsed;
                        }
                    }
                }
            }

            if (enabled.HasValue && !enabled.Value)
            {
                return null;
            }

            if (nestedPresent)
            {
                OverlayTrendIfEmpty(nested, flat);
                return nested;
            }

            if (flatHasTrend || enabled.HasValue)
            {
                // enabled==true with no other fields still requests a default trend.
                return enabled.HasValue && enabled.Value ? flat : (flatHasTrend ? flat : null);
            }

            return null;
        }

        private static void OverlayTrendIfEmpty(TrendSpec target, TrendSpec overlay)
        {
            if (string.IsNullOrWhiteSpace(target.Name)) target.Name = overlay.Name;
            if (string.IsNullOrWhiteSpace(target.SamplePeriod)) target.SamplePeriod = overlay.SamplePeriod;
            if (string.IsNullOrWhiteSpace(target.HistoryPeriod)) target.HistoryPeriod = overlay.HistoryPeriod;
            if (string.IsNullOrWhiteSpace(target.Type)) target.Type = overlay.Type;
            if (string.IsNullOrWhiteSpace(target.Comment)) target.Comment = overlay.Comment;
            if (string.IsNullOrWhiteSpace(target.Format)) target.Format = overlay.Format;
            if (string.IsNullOrWhiteSpace(target.EngUnits)) target.EngUnits = overlay.EngUnits;
            if (string.IsNullOrWhiteSpace(target.EngZero)) target.EngZero = overlay.EngZero;
            if (string.IsNullOrWhiteSpace(target.EngFull)) target.EngFull = overlay.EngFull;
            if (string.IsNullOrWhiteSpace(target.Deadband)) target.Deadband = overlay.Deadband;
            if (string.IsNullOrWhiteSpace(target.Area)) target.Area = overlay.Area;
            if (string.IsNullOrWhiteSpace(target.Cluster)) target.Cluster = overlay.Cluster;
            if (string.IsNullOrWhiteSpace(target.Equip)) target.Equip = overlay.Equip;
            if (string.IsNullOrWhiteSpace(target.Item)) target.Item = overlay.Item;
        }

        // ------------------------------------------------------------------
        // Per-row resolution + validation
        // ------------------------------------------------------------------

        private static void ResolvePlan(
            RowPlan plan,
            Dictionary<string, List<DbfRecord>> ownTagsByName,
            Dictionary<string, List<DbfRecord>> ownDigitalByTag,
            Dictionary<string, List<DbfRecord>> ownAnalogByTag,
            Dictionary<string, List<DbfRecord>> ownAdvancedByTag,
            Dictionary<string, List<DbfRecord>> ownTrendsByName,
            HashSet<string> includeTagNames,
            HashSet<string> includeAlarmNames,
            HashSet<string> includeTrendNames,
            ReferenceSets references,
            string defaultCluster,
            LoadedTable ownVariable,
            LoadedTable ownDigital,
            LoadedTable ownAnalog,
            LoadedTable ownTrend,
            List<object> issues,
            List<object> duplicateEntries)
        {
            int idx = plan.RowIndex;
            plan.Name = (plan.Name ?? string.Empty).Trim();
            plan.Type = (plan.Type ?? string.Empty).Trim().ToUpperInvariant();
            plan.Unit = (plan.Unit ?? string.Empty).Trim();
            plan.Addr = (plan.Addr ?? string.Empty).Trim();

            if (plan.Name.Length == 0)
            {
                issues.Add(Issue(idx, plan.Name, "name", "NAME", "Field 'name' is required and must be non-empty."));
            }

            if (plan.Type.Length == 0)
            {
                issues.Add(Issue(idx, plan.Name, "type", "TYPE", "Field 'type' is required; valid types are: " + string.Join(", ", ValidTypes) + "."));
            }
            else if (!IsValidType(plan.Type))
            {
                issues.Add(Issue(idx, plan.Name, "type", "TYPE",
                    "Field 'type' value '" + plan.Type + "' is not a valid Citect type; valid types are: " + string.Join(", ", ValidTypes) + "."));
            }

            if (plan.Unit.Length == 0)
            {
                issues.Add(Issue(idx, plan.Name, "unit", "UNIT", "Field 'unit' (IO Device) is required and must reference an existing IO Device in UNITS.DBF in the Project or its Include chain."));
            }
            else if (!references.UnitNamesUpper.Contains(plan.Unit.ToUpperInvariant()))
            {
                Dictionary<string, object> issue = Issue(idx, plan.Name, "unit", "UNIT",
                    "Field 'unit' references IO Device '" + plan.Unit + "', which does not exist as a live units row NAME in the Project or its Include chain.");
                issue["referenced_table"] = "io_device";
                issue["referenced_key"] = new Dictionary<string, object> { { "NAME", plan.Unit } };
                issues.Add(issue);
            }

            if (plan.Addr.Length == 0)
            {
                issues.Add(Issue(idx, plan.Name, "addr", "ADDR", "Field 'addr' is required and must be non-empty."));
            }

            // Existing tag lookup.
            List<DbfRecord> tagMatches = Lookup(ownTagsByName, plan.Name);
            if (tagMatches.Count > 1)
            {
                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "kind", "own_duplicate" },
                    { "name", plan.Name },
                    { "row_index", idx },
                    { "count", tagMatches.Count },
                    { "record_indexes", tagMatches.Select(r => (object)r.Index).ToList() }
                });
                issues.Add(Issue(idx, plan.Name, "name", "NAME",
                    "Variable Tag '" + plan.Name + "' matches " + tagMatches.Count + " live rows in the own Project; the import target is ambiguous."));
            }
            else if (tagMatches.Count == 1)
            {
                plan.ExistingTag = tagMatches[0];
            }
            else if (plan.Name.Length > 0 && includeTagNames.Contains(plan.Name.ToUpperInvariant()))
            {
                plan.IncludeOnlyTag = true;
            }

            // Cluster resolution.
            if (!string.IsNullOrWhiteSpace(plan.ClusterSupplied))
            {
                plan.ClusterResolved = plan.ClusterSupplied.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(defaultCluster))
            {
                plan.ClusterResolved = defaultCluster.Trim();
            }
            else if (plan.ExistingTag != null)
            {
                string existingCluster = FieldString(plan.ExistingTag.Values, "CLUSTER");
                plan.ClusterResolved = existingCluster;
            }
            else if (references.ClusterDisplayByUpper.Count == 1)
            {
                plan.ClusterResolved = references.ClusterDisplayByUpper.Values.First();
            }
            else
            {
                plan.ClusterResolved = string.Empty;
            }

            if (plan.ClusterResolved.Length > 0
                && !references.ClusterNamesUpper.Contains(plan.ClusterResolved.ToUpperInvariant()))
            {
                Dictionary<string, object> issue = Issue(idx, plan.Name, "cluster", "CLUSTER",
                    "Field 'cluster' references Cluster '" + plan.ClusterResolved + "', which does not exist as a live cluster row NAME in the Project or its Include chain.");
                issue["referenced_table"] = "cluster";
                issue["referenced_key"] = new Dictionary<string, object> { { "NAME", plan.ClusterResolved } };
                issues.Add(issue);
            }

            if (plan.Equip.Length > 0
                && !references.EquipmentNamesUpper.Contains(plan.Equip.ToUpperInvariant()))
            {
                Dictionary<string, object> issue = Issue(idx, plan.Name, "equip", "EQUIP",
                    "Field 'equip' references Equipment '" + plan.Equip + "', which does not exist as a live equip row NAME in the Project or its Include chain.");
                issue["referenced_table"] = "equipment";
                issue["referenced_key"] = new Dictionary<string, object> { { "NAME", plan.Equip } };
                issues.Add(issue);
            }

            ValidateNumericIfPresent(plan, "raw_zero", "RAW_ZERO", plan.RawZero, issues);
            ValidateNumericIfPresent(plan, "raw_full", "RAW_FULL", plan.RawFull, issues);
            ValidateNumericIfPresent(plan, "eng_zero", "ENG_ZERO", plan.EngZero, issues);
            ValidateNumericIfPresent(plan, "eng_full", "ENG_FULL", plan.EngFull, issues);
            ValidateNumericIfPresent(plan, "deadband", "DEADBAND", plan.TagDeadband, issues);

            // Alarm resolution + validation.
            if (plan.Alarm != null)
            {
                AlarmSpec alarm = plan.Alarm;
                plan.AlarmName = !string.IsNullOrWhiteSpace(alarm.Name) ? alarm.Name.Trim() : plan.Name;
                plan.AlarmClusterSupplied = (alarm.Cluster ?? string.Empty).Trim();
                plan.AlarmSubtypeWire = alarm.Kind;

                if (alarm.Kind != "digital" && alarm.Kind != "analog")
                {
                    issues.Add(Issue(idx, plan.Name, "alarm_kind", null,
                        "Field 'alarm.kind' value '" + alarm.KindRaw + "' is not supported; valid alarm kinds are: digital, analog."));
                    plan.AlarmTable = ownDigital;
                }
                else if (alarm.Kind == "digital")
                {
                    plan.AlarmTable = ownDigital;
                    if (!string.IsNullOrWhiteSpace(alarm.High) || !string.IsNullOrWhiteSpace(alarm.HighHigh)
                        || !string.IsNullOrWhiteSpace(alarm.Low) || !string.IsNullOrWhiteSpace(alarm.LowLow))
                    {
                        issues.Add(Issue(idx, plan.Name, "alarm", null,
                            "Analog thresholds (alarm_high/alarm_high_high/alarm_low/alarm_low_low) are only valid for alarm kind 'analog'."));
                    }
                }
                else
                {
                    plan.AlarmTable = ownAnalog;
                }

                if (!string.IsNullOrWhiteSpace(alarm.Category)
                    && !references.CategoryNamesUpper.Contains(alarm.Category.Trim().ToUpperInvariant()))
                {
                    Dictionary<string, object> issue = Issue(idx, plan.Name, "alarm_category", "CATEGORY",
                        "Field 'alarm.category' references Alarm Category '" + alarm.Category.Trim() + "', which does not exist as a live category.DBF CATEGORY in the Project or its Include chain.");
                    issue["referenced_table"] = "alarm_category";
                    issue["referenced_key"] = new Dictionary<string, object> { { "CATEGORY", alarm.Category.Trim() } };
                    issues.Add(issue);
                }

                if (!string.IsNullOrWhiteSpace(alarm.Cluster)
                    && !references.ClusterNamesUpper.Contains(alarm.Cluster.Trim().ToUpperInvariant()))
                {
                    issues.Add(Issue(idx, plan.Name, "alarm_cluster", "CLUSTER",
                        "Field 'alarm.cluster' references Cluster '" + alarm.Cluster.Trim() + "', which does not exist in the Project or its Include chain."));
                }

                string alarmEquip = !string.IsNullOrWhiteSpace(alarm.Equip) ? alarm.Equip.Trim() : plan.Equip;
                if (alarmEquip.Length > 0
                    && !references.EquipmentNamesUpper.Contains(alarmEquip.ToUpperInvariant()))
                {
                    issues.Add(Issue(idx, plan.Name, "alarm_equip", "EQUIP",
                        "Field 'alarm.equip' references Equipment '" + alarmEquip + "', which does not exist in the Project or its Include chain."));
                }

                if (alarm.Kind == "analog")
                {
                    ValidateNumericAlarm(plan, "alarm_high", "HIGH", alarm.High, issues, idx);
                    ValidateNumericAlarm(plan, "alarm_high_high", "HIGHHIGH", alarm.HighHigh, issues, idx);
                    ValidateNumericAlarm(plan, "alarm_low", "LOW", alarm.Low, issues, idx);
                    ValidateNumericAlarm(plan, "alarm_low_low", "LOWLOW", alarm.LowLow, issues, idx);
                    ValidateNumericAlarm(plan, "alarm_deadband", "DEADBAND", alarm.Deadband, issues, idx);
                    ValidateNumericIfPresent(plan, "alarm_setpoint", "SETPOINT", alarm.Setpoint, issues);
                    ValidateNumericIfPresent(plan, "alarm_deviation", "DEVIATION", alarm.Deviation, issues);
                    ValidateNumericIfPresent(plan, "alarm_rate", "RATE", alarm.Rate, issues);
                    ValidateThresholdOrder(plan, alarm, issues);
                }
                else if (alarm.Kind == "digital")
                {
                    ValidateNumericIfPresent(plan, "alarm_deadband", "DEADBAND", alarm.Deadband, issues);
                    ValidateNumericIfPresent(plan, "alarm_delay", "DELAY", alarm.Delay, issues);
                }

                // Existing alarm lookup (target subtype + cross-subtype).
                Dictionary<string, List<DbfRecord>> targetIndex =
                    alarm.Kind == "analog" ? ownAnalogByTag : ownDigitalByTag;
                List<DbfRecord> targetMatches = Lookup(targetIndex, plan.AlarmName);
                List<DbfRecord> crossMatches = new List<DbfRecord>();
                if (alarm.Kind == "analog")
                {
                    crossMatches.AddRange(Lookup(ownDigitalByTag, plan.AlarmName));
                    crossMatches.AddRange(Lookup(ownAdvancedByTag, plan.AlarmName));
                }
                else if (alarm.Kind == "digital")
                {
                    crossMatches.AddRange(Lookup(ownAnalogByTag, plan.AlarmName));
                    crossMatches.AddRange(Lookup(ownAdvancedByTag, plan.AlarmName));
                }

                if (crossMatches.Count > 0)
                {
                    // Recorded on the plan via a synthetic marker on ExistingAlarm
                    // sentinel: use IncludeOnlyAlarm=false and store cross in a
                    // dedicated way through AlarmTable=null marker handled in
                    // ResolveConflictActions by re-checking indexes. Simpler:
                    // stash cross matches in TagStorage-independent field by
                    // setting ExistingAlarm to first cross record and flagging
                    // via AlarmSubtypeWire mismatch is unreliable, so we keep
                    // the full indexes available in ResolveConflictActions
                    // through re-lookup there. Here only target is stored.
                    plan.ExistingAlarm = null;
                    // Mark cross-subtype presence by a dedicated storage key
                    // stripped before writing (never a real DBF field named
                    // __cross_subtype__ in the target tables).
                    plan.AlarmStorage["__cross_subtype__"] = crossMatches.Count.ToString(CultureInfo.InvariantCulture);
                }
                else if (targetMatches.Count > 1)
                {
                    duplicateEntries.Add(new Dictionary<string, object>
                    {
                        { "kind", "own_duplicate_alarm" },
                        { "name", plan.AlarmName },
                        { "row_index", idx },
                        { "count", targetMatches.Count }
                    });
                    issues.Add(Issue(idx, plan.Name, "alarm_name", "TAG",
                        "Alarm '" + plan.AlarmName + "' matches " + targetMatches.Count + " live rows in the own Project; the import target is ambiguous."));
                }
                else if (targetMatches.Count == 1)
                {
                    plan.ExistingAlarm = targetMatches[0];
                }
                else if (plan.AlarmName.Length > 0 && includeAlarmNames.Contains(plan.AlarmName.ToUpperInvariant()))
                {
                    plan.IncludeOnlyAlarm = true;
                }
            }

            // Trend resolution + validation.
            if (plan.Trend != null)
            {
                TrendSpec trend = plan.Trend;
                plan.TrendName = !string.IsNullOrWhiteSpace(trend.Name) ? trend.Name.Trim() : plan.Name;

                ValidateDurationIfPresent(plan, "trend_sample_period", "SAMPLEPER", trend.SamplePeriod, issues);
                ValidateDurationIfPresent(plan, "trend_history_period", "PERIOD", trend.HistoryPeriod, issues);
                ValidateNumericIfPresent(plan, "trend_deadband", "DEADBAND", trend.Deadband, issues);
                ValidateNumericIfPresent(plan, "trend_eng_zero", "ENG_ZERO", trend.EngZero, issues);
                ValidateNumericIfPresent(plan, "trend_eng_full", "ENG_FULL", trend.EngFull, issues);

                if (!string.IsNullOrWhiteSpace(trend.Cluster)
                    && !references.ClusterNamesUpper.Contains(trend.Cluster.Trim().ToUpperInvariant()))
                {
                    issues.Add(Issue(idx, plan.Name, "trend_cluster", "CLUSTER",
                        "Field 'trend.cluster' references Cluster '" + trend.Cluster.Trim() + "', which does not exist in the Project or its Include chain."));
                }

                string trendEquip = !string.IsNullOrWhiteSpace(trend.Equip) ? trend.Equip.Trim() : plan.Equip;
                if (trendEquip.Length > 0
                    && !references.EquipmentNamesUpper.Contains(trendEquip.ToUpperInvariant()))
                {
                    issues.Add(Issue(idx, plan.Name, "trend_equip", "EQUIP",
                        "Field 'trend.equip' references Equipment '" + trendEquip + "', which does not exist in the Project or its Include chain."));
                }

                List<DbfRecord> trendMatches = Lookup(ownTrendsByName, plan.TrendName);
                if (trendMatches.Count > 1)
                {
                    duplicateEntries.Add(new Dictionary<string, object>
                    {
                        { "kind", "own_duplicate_trend" },
                        { "name", plan.TrendName },
                        { "row_index", idx },
                        { "count", trendMatches.Count }
                    });
                    issues.Add(Issue(idx, plan.Name, "trend_name", "NAME",
                        "Trend '" + plan.TrendName + "' matches " + trendMatches.Count + " live rows in the own Project; the import target is ambiguous."));
                }
                else if (trendMatches.Count == 1)
                {
                    plan.ExistingTrend = trendMatches[0];
                }
                else if (plan.TrendName.Length > 0 && includeTrendNames.Contains(plan.TrendName.ToUpperInvariant()))
                {
                    plan.IncludeOnlyTrend = true;
                }
            }

            // Storage maps (also drive width validation).
            plan.TagStorage = BuildTagStorage(plan);
            if (plan.Alarm != null)
            {
                string crossMarker;
                bool hasCross = plan.AlarmStorage.TryGetValue("__cross_subtype__", out crossMarker);
                plan.AlarmStorage = BuildAlarmStorage(plan);
                if (hasCross)
                {
                    plan.AlarmStorage["__cross_subtype__"] = crossMarker;
                }
            }

            if (plan.Trend != null)
            {
                plan.TrendStorage = BuildTrendStorage(plan, ownTrend);
            }

            CollectWidthIssues(ownVariable, plan.TagStorage, plan, "name", issues, excludeKeys: null);
            if (plan.Alarm != null && plan.AlarmTable != null)
            {
                CollectWidthIssues(plan.AlarmTable, plan.AlarmStorage, plan, "alarm", issues, excludeKeys: new HashSet<string> { "__cross_subtype__" });
            }

            if (plan.Trend != null && ownTrend != null)
            {
                CollectWidthIssues(ownTrend, plan.TrendStorage, plan, "trend", issues, excludeKeys: null);
            }
        }

        private static Dictionary<string, string> BuildTagStorage(RowPlan plan)
        {
            Dictionary<string, string> storage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (plan.Name.Length > 0) storage["NAME"] = plan.Name;
            if (plan.Type.Length > 0) storage["TYPE"] = plan.Type;
            if (plan.Unit.Length > 0) storage["UNIT"] = plan.Unit;
            if (plan.Addr.Length > 0) storage["ADDR"] = plan.Addr;
            if (plan.ClusterResolved.Length > 0) storage["CLUSTER"] = plan.ClusterResolved;
            AddIfNonEmpty(storage, "EQUIP", plan.Equip);
            AddIfNonEmpty(storage, "ITEM", plan.Item);
            AddIfNonEmpty(storage, "COMMENT", plan.Comment);
            AddIfNonEmpty(storage, "RAW_ZERO", plan.RawZero);
            AddIfNonEmpty(storage, "RAW_FULL", plan.RawFull);
            AddIfNonEmpty(storage, "ENG_ZERO", plan.EngZero);
            AddIfNonEmpty(storage, "ENG_FULL", plan.EngFull);
            AddIfNonEmpty(storage, "ENG_UNITS", plan.EngUnits);
            AddIfNonEmpty(storage, "FORMAT", plan.Format);
            AddIfNonEmpty(storage, "DEADBAND", plan.TagDeadband);
            return storage;
        }

        private static Dictionary<string, string> BuildAlarmStorage(RowPlan plan)
        {
            Dictionary<string, string> storage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            AlarmSpec alarm = plan.Alarm;
            bool create = plan.ExistingAlarm == null;
            bool analog = alarm.Kind == "analog";

            storage["TAG"] = plan.AlarmName;
            storage[analog ? "VAR" : "VAR_A"] = plan.Name;

            string displayName;
            if (!string.IsNullOrWhiteSpace(alarm.DisplayName))
            {
                displayName = alarm.DisplayName.Trim();
            }
            else if (analog && !string.IsNullOrWhiteSpace(alarm.Desc))
            {
                displayName = alarm.Desc.Trim();
            }
            else if (analog && !string.IsNullOrWhiteSpace(alarm.StateDesc))
            {
                displayName = alarm.StateDesc.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(alarm.Name))
            {
                displayName = alarm.Name.Trim();
            }
            else if (create)
            {
                displayName = plan.AlarmName;
            }
            else
            {
                string fallbackDesc = !string.IsNullOrWhiteSpace(alarm.Desc) ? alarm.Desc.Trim()
                    : (!string.IsNullOrWhiteSpace(alarm.StateDesc) ? alarm.StateDesc.Trim() : string.Empty);
                displayName = fallbackDesc;
            }

            if (displayName.Length > 0)
            {
                storage["NAME"] = displayName;
            }
            else if (create && plan.AlarmName.Length > 0)
            {
                storage["NAME"] = plan.AlarmName;
            }

            if (!analog)
            {
                string desc = !string.IsNullOrWhiteSpace(alarm.Desc) ? alarm.Desc.Trim()
                    : (!string.IsNullOrWhiteSpace(alarm.StateDesc) ? alarm.StateDesc.Trim() : string.Empty);
                if (desc.Length > 0 || create)
                {
                    storage["DESC"] = desc;
                }

                if (!string.IsNullOrWhiteSpace(alarm.VarB))
                {
                    storage["VAR_B"] = alarm.VarB.Trim();
                }

                if (!string.IsNullOrWhiteSpace(alarm.Delay))
                {
                    storage["DELAY"] = alarm.Delay.Trim();
                }
            }
            else
            {
                AddIfNonEmpty(storage, "HIGHHIGH", alarm.HighHigh);
                AddIfNonEmpty(storage, "HIGH", alarm.High);
                AddIfNonEmpty(storage, "LOW", alarm.Low);
                AddIfNonEmpty(storage, "LOWLOW", alarm.LowLow);
                AddIfNonEmpty(storage, "DEADBAND", alarm.Deadband);
                AddIfNonEmpty(storage, "SETPOINT", alarm.Setpoint);
                AddIfNonEmpty(storage, "DEVIATION", alarm.Deviation);
                AddIfNonEmpty(storage, "RATE", alarm.Rate);
                if (!string.IsNullOrWhiteSpace(alarm.Format))
                {
                    storage["FORMAT"] = alarm.Format.Trim();
                }
                else if (create && !string.IsNullOrWhiteSpace(plan.Format))
                {
                    storage["FORMAT"] = plan.Format.Trim();
                }
            }

            if (!string.IsNullOrWhiteSpace(alarm.Category))
            {
                storage["CATEGORY"] = alarm.Category.Trim();
            }

            if (!string.IsNullOrWhiteSpace(alarm.Cluster))
            {
                storage["CLUSTER"] = alarm.Cluster.Trim();
            }
            else if (create && plan.ClusterResolved.Length > 0)
            {
                storage["CLUSTER"] = plan.ClusterResolved;
            }

            if (!string.IsNullOrWhiteSpace(alarm.Equip))
            {
                storage["EQUIP"] = alarm.Equip.Trim();
            }
            else if (create && plan.Equip.Length > 0)
            {
                storage["EQUIP"] = plan.Equip;
            }

            if (!string.IsNullOrWhiteSpace(alarm.Item))
            {
                storage["ITEM"] = alarm.Item.Trim();
            }
            else if (create && plan.Item.Length > 0)
            {
                storage["ITEM"] = plan.Item;
            }

            if (!string.IsNullOrWhiteSpace(alarm.Area))
            {
                storage["AREA"] = alarm.Area.Trim();
            }

            if (!string.IsNullOrWhiteSpace(alarm.Comment))
            {
                storage["COMMENT"] = alarm.Comment.Trim();
            }
            else if (create && plan.Comment.Length > 0)
            {
                storage["COMMENT"] = plan.Comment;
            }

            if (analog && !string.IsNullOrWhiteSpace(alarm.Deadband))
            {
                storage["DEADBAND"] = alarm.Deadband.Trim();
            }

            return storage;
        }

        private static Dictionary<string, string> BuildTrendStorage(RowPlan plan, LoadedTable ownTrend)
        {
            Dictionary<string, string> storage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            TrendSpec trend = plan.Trend;
            bool create = plan.ExistingTrend == null;

            storage["NAME"] = plan.TrendName;
            storage["EXPR"] = plan.Name;

            if (!string.IsNullOrWhiteSpace(trend.Cluster))
            {
                storage["CLUSTER"] = trend.Cluster.Trim();
            }
            else if (create && plan.ClusterResolved.Length > 0)
            {
                storage["CLUSTER"] = plan.ClusterResolved;
            }

            string equip = !string.IsNullOrWhiteSpace(trend.Equip) ? trend.Equip.Trim() : (create ? plan.Equip : string.Empty);
            if (equip.Length > 0) storage["EQUIP"] = equip;
            string item = !string.IsNullOrWhiteSpace(trend.Item) ? trend.Item.Trim() : (create ? plan.Item : string.Empty);
            if (item.Length > 0) storage["ITEM"] = item;

            if (!string.IsNullOrWhiteSpace(trend.SamplePeriod)) storage["SAMPLEPER"] = trend.SamplePeriod.Trim();
            if (!string.IsNullOrWhiteSpace(trend.HistoryPeriod)) storage["PERIOD"] = trend.HistoryPeriod.Trim();
            if (!string.IsNullOrWhiteSpace(trend.Type))
            {
                storage["TYPE"] = trend.Type.Trim();
            }
            else if (create)
            {
                storage["TYPE"] = "TRN_PERIODIC";
            }

            string comment = !string.IsNullOrWhiteSpace(trend.Comment) ? trend.Comment.Trim()
                : (create ? plan.Comment : string.Empty);
            if (comment.Length > 0) storage["COMMENT"] = comment;

            string format = !string.IsNullOrWhiteSpace(trend.Format) ? trend.Format.Trim()
                : (create ? plan.Format : string.Empty);
            if (format.Length > 0) storage["FORMAT"] = format;

            string engUnits = !string.IsNullOrWhiteSpace(trend.EngUnits) ? trend.EngUnits.Trim()
                : (create ? plan.EngUnits : string.Empty);
            if (engUnits.Length > 0) storage["ENG_UNITS"] = engUnits;

            string engZero = !string.IsNullOrWhiteSpace(trend.EngZero) ? trend.EngZero.Trim()
                : (create ? plan.EngZero : string.Empty);
            if (engZero.Length > 0) storage["ENG_ZERO"] = engZero;

            string engFull = !string.IsNullOrWhiteSpace(trend.EngFull) ? trend.EngFull.Trim()
                : (create ? plan.EngFull : string.Empty);
            if (engFull.Length > 0) storage["ENG_FULL"] = engFull;

            string deadband = !string.IsNullOrWhiteSpace(trend.Deadband) ? trend.Deadband.Trim()
                : (create ? plan.TagDeadband : string.Empty);
            if (deadband.Length > 0) storage["DEADBAND"] = deadband;

            if (!string.IsNullOrWhiteSpace(trend.Area)) storage["AREA"] = trend.Area.Trim();

            if (create && ownTrend != null)
            {
                DbfFieldDefinition stormethodField = ownTrend.Table.FindField("STORMETHOD");
                if (stormethodField != null
                    && Encoding.GetEncoding(1252).GetByteCount(DefaultStormMethod) <= stormethodField.Width)
                {
                    storage["STORMETHOD"] = DefaultStormMethod;
                }
            }

            return storage;
        }

        private static void ValidateThresholdOrder(RowPlan plan, AlarmSpec alarm, List<object> issues)
        {
            List<KeyValuePair<string, double>> ordered = new List<KeyValuePair<string, double>>();
            CollectThreshold(ordered, "alarm_low_low", alarm.LowLow);
            CollectThreshold(ordered, "alarm_low", alarm.Low);
            CollectThreshold(ordered, "alarm_high", alarm.High);
            CollectThreshold(ordered, "alarm_high_high", alarm.HighHigh);
            for (int i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].Value < ordered[i - 1].Value)
                {
                    issues.Add(Issue(plan.RowIndex, plan.Name, "alarm", null,
                        "Analog alarm thresholds must be ordered low_low <= low <= high <= high_high; "
                        + ordered[i - 1].Key + " (" + ordered[i - 1].Value.ToString(CultureInfo.InvariantCulture)
                        + ") is greater than " + ordered[i].Key + " ("
                        + ordered[i].Value.ToString(CultureInfo.InvariantCulture) + ")."));
                    return;
                }
            }
        }

        private static void CollectThreshold(List<KeyValuePair<string, double>> ordered, string field, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            double parsed;
            if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            {
                ordered.Add(new KeyValuePair<string, double>(field, parsed));
            }
        }

        private static void ValidateNumericAlarm(RowPlan plan, string field, string dbfField, string value, List<object> issues, int rowIndex)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            double parsed;
            if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            {
                issues.Add(Issue(rowIndex, plan.Name, field, dbfField,
                    "Field '" + field + "' value '" + value.Trim() + "' must be a number (invariant culture) when non-empty."));
            }
        }

        private static void ValidateNumericIfPresent(RowPlan plan, string field, string dbfField, string value, List<object> issues)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            double parsed;
            if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            {
                issues.Add(Issue(plan.RowIndex, plan.Name, field, dbfField,
                    "Field '" + field + "' value '" + value.Trim() + "' must be a number (invariant culture) when non-empty."));
            }
        }

        private static void ValidateDurationIfPresent(RowPlan plan, string field, string dbfField, string value, List<object> issues)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            string trimmed = value.Trim();
            double parsed;
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            {
                return;
            }

            if (IsTrendTimeShape(trimmed))
            {
                return;
            }

            issues.Add(Issue(plan.RowIndex, plan.Name, field, dbfField,
                "Field '" + field + "' value '" + trimmed + "' must be a number (invariant culture) or an hh:mm:ss time value when non-empty."));
        }

        private static bool IsTrendTimeShape(string value)
        {
            string[] parts = value.Split(':');
            if (parts.Length != 3)
            {
                return false;
            }

            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].Length < 1 || parts[i].Length > 2)
                {
                    return false;
                }
            }

            int hours;
            int minutes;
            int seconds;
            return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
                && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                && minutes <= 59 && seconds <= 59;
        }

        private static void CollectIntraBatchDuplicates(List<RowPlan> plans, List<object> issues, List<object> duplicateEntries)
        {
            Dictionary<string, List<int>> byName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<int>> byAddress = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> addressDisplay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<int>> byAlarm = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<int>> byTrend = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

            foreach (RowPlan plan in plans)
            {
                if (plan.Name.Length > 0)
                {
                    AddToMap(byName, plan.Name.ToUpperInvariant(), plan.RowIndex);
                }

                if (plan.Unit.Length > 0 && plan.Addr.Length > 0)
                {
                    string key = AddressKey(plan.ClusterResolved, plan.Unit, plan.Addr);
                    AddToMap(byAddress, key, plan.RowIndex);
                    if (!addressDisplay.ContainsKey(key))
                    {
                        addressDisplay[key] = plan.ClusterResolved + "|" + plan.Unit + "|" + plan.Addr;
                    }
                }

                if (plan.Alarm != null && plan.AlarmName.Length > 0)
                {
                    AddToMap(byAlarm, plan.AlarmName.ToUpperInvariant(), plan.RowIndex);
                }

                if (plan.Trend != null && plan.TrendName.Length > 0)
                {
                    AddToMap(byTrend, plan.TrendName.ToUpperInvariant(), plan.RowIndex);
                }
            }

            foreach (KeyValuePair<string, List<int>> pair in byName)
            {
                if (pair.Value.Count < 2) continue;
                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "kind", "batch_duplicate_name" },
                    { "name", pair.Key },
                    { "row_indexes", pair.Value.Cast<object>().ToList() }
                });
                foreach (int dupIndex in pair.Value.Skip(1))
                {
                    issues.Add(Issue(dupIndex, pair.Key, "name", "NAME",
                        "Variable Tag name '" + pair.Key + "' appears more than once in the import batch (rows "
                        + string.Join(", ", pair.Value) + ", case-insensitive)."));
                }
            }

            foreach (KeyValuePair<string, List<int>> pair in byAddress)
            {
                if (pair.Value.Count < 2) continue;
                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "kind", "batch_duplicate_address" },
                    { "cluster_unit_addr", addressDisplay[pair.Key] },
                    { "row_indexes", pair.Value.Cast<object>().ToList() }
                });
                foreach (int dupIndex in pair.Value.Skip(1))
                {
                    issues.Add(Issue(dupIndex, null, "addr", "ADDR",
                        "Duplicate (cluster, unit, addr) '" + addressDisplay[pair.Key]
                        + "' in the import batch (rows " + string.Join(", ", pair.Value)
                        + "); each PLC address may be imported only once per batch."));
                }
            }

            foreach (KeyValuePair<string, List<int>> pair in byAlarm)
            {
                if (pair.Value.Count < 2) continue;
                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "kind", "batch_duplicate_alarm" },
                    { "name", pair.Key },
                    { "row_indexes", pair.Value.Cast<object>().ToList() }
                });
                foreach (int dupIndex in pair.Value.Skip(1))
                {
                    issues.Add(Issue(dupIndex, null, "alarm_name", "TAG",
                        "Generated Alarm name '" + pair.Key + "' appears more than once in the import batch (rows "
                        + string.Join(", ", pair.Value) + ", case-insensitive)."));
                }
            }

            foreach (KeyValuePair<string, List<int>> pair in byTrend)
            {
                if (pair.Value.Count < 2) continue;
                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "kind", "batch_duplicate_trend" },
                    { "name", pair.Key },
                    { "row_indexes", pair.Value.Cast<object>().ToList() }
                });
                foreach (int dupIndex in pair.Value.Skip(1))
                {
                    issues.Add(Issue(dupIndex, null, "trend_name", "NAME",
                        "Generated Trend name '" + pair.Key + "' appears more than once in the import batch (rows "
                        + string.Join(", ", pair.Value) + ", case-insensitive)."));
                }
            }
        }

        private static void CollectExistingAddressCollisions(
            List<RowPlan> plans,
            Dictionary<string, List<DbfRecord>> ownAddressIndex,
            List<object> issues,
            List<object> duplicateEntries)
        {
            foreach (RowPlan plan in plans)
            {
                if (plan.Unit.Length == 0 || plan.Addr.Length == 0 || plan.Name.Length == 0)
                {
                    continue;
                }

                string key = AddressKey(plan.ClusterResolved, plan.Unit, plan.Addr);
                List<DbfRecord> existing;
                if (!ownAddressIndex.TryGetValue(key, out existing) || existing.Count == 0)
                {
                    continue;
                }

                bool collidesWithOther = existing.Any(r =>
                    !string.Equals(FieldString(r.Values, "NAME"), plan.Name, StringComparison.OrdinalIgnoreCase));
                if (!collidesWithOther)
                {
                    continue;
                }

                if (plan.ExistingTag != null)
                {
                    string existingKey = AddressKey(
                        FieldString(plan.ExistingTag.Values, "CLUSTER"),
                        FieldString(plan.ExistingTag.Values, "UNIT"),
                        FieldString(plan.ExistingTag.Values, "ADDR"));
                    if (string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "kind", "existing_address_duplicate" },
                    { "name", plan.Name },
                    { "row_index", plan.RowIndex },
                    { "cluster_unit_addr", plan.ClusterResolved + "|" + plan.Unit + "|" + plan.Addr },
                    { "existing_names", existing.Select(r => (object)FieldString(r.Values, "NAME")).ToList() }
                });
                issues.Add(Issue(plan.RowIndex, plan.Name, "addr", "ADDR",
                    "Variable Tag '" + plan.Name + "' uses (cluster, unit, addr) '"
                    + plan.ClusterResolved + "|" + plan.Unit + "|" + plan.Addr
                    + "' which is already used by existing Variable Tag(s) "
                    + string.Join(", ", existing.Select(r => FieldString(r.Values, "NAME")))
                    + " in the Project."));
            }
        }

        private static string AddressKey(string cluster, string unit, string addr)
        {
            return (cluster ?? string.Empty).Trim().ToUpperInvariant() + "|"
                + (unit ?? string.Empty).Trim().ToUpperInvariant() + "|"
                + (addr ?? string.Empty).Trim().ToUpperInvariant();
        }

        private static void ResolveConflictActions(
            List<RowPlan> plans,
            string conflictPolicy,
            List<object> issues,
            List<object> conflictEntries)
        {
            foreach (RowPlan plan in plans)
            {
                // Tag.
                if (plan.ExistingTag != null)
                {
                    if (conflictPolicy == "upsert") plan.TagAction = ActionUpdate;
                    else if (conflictPolicy == "skip") plan.TagAction = ActionSkip;
                    else
                    {
                        plan.TagAction = ActionSkip;
                        AddConflict(plan, "tag", plan.Name, issues, conflictEntries);
                    }
                }
                else if (plan.IncludeOnlyTag)
                {
                    if (conflictPolicy == "skip")
                    {
                        plan.TagAction = ActionSkip;
                    }
                    else if (conflictPolicy == "fail")
                    {
                        plan.TagAction = ActionSkip;
                        AddConflict(plan, "tag", plan.Name, issues, conflictEntries);
                    }
                    else
                    {
                        plan.TagAction = ActionCreate;
                        issues.Add(Issue(plan.RowIndex, plan.Name, "name", "NAME",
                            "Variable Tag '" + plan.Name + "' already exists live in an Include Project; creating it in the own Project would shadow the Include row."));
                    }
                }
                else
                {
                    plan.TagAction = ActionCreate;
                }

                // Alarm.
                if (plan.Alarm != null)
                {
                    string crossMarker;
                    bool hasCross = plan.AlarmStorage.TryGetValue("__cross_subtype__", out crossMarker)
                        && crossMarker != null && crossMarker.Length > 0;
                    if (hasCross)
                    {
                        if (conflictPolicy == "skip")
                        {
                            plan.AlarmAction = ActionSkip;
                        }
                        else if (conflictPolicy == "fail")
                        {
                            plan.AlarmAction = ActionSkip;
                            AddConflict(plan, "alarm", plan.AlarmName, issues, conflictEntries);
                        }
                        else
                        {
                            plan.AlarmAction = ActionCreate;
                            issues.Add(Issue(plan.RowIndex, plan.Name, "alarm_name", "TAG",
                                "Alarm '" + plan.AlarmName + "' already exists live on a different alarm subtype row in the own Project; alarm identity (TAG) is project-wide across subtypes."));
                        }
                    }
                    else if (plan.ExistingAlarm != null)
                    {
                        if (conflictPolicy == "upsert") plan.AlarmAction = ActionUpdate;
                        else if (conflictPolicy == "skip") plan.AlarmAction = ActionSkip;
                        else
                        {
                            plan.AlarmAction = ActionSkip;
                            AddConflict(plan, "alarm", plan.AlarmName, issues, conflictEntries);
                        }
                    }
                    else if (plan.IncludeOnlyAlarm)
                    {
                        if (conflictPolicy == "skip")
                        {
                            plan.AlarmAction = ActionSkip;
                        }
                        else if (conflictPolicy == "fail")
                        {
                            plan.AlarmAction = ActionSkip;
                            AddConflict(plan, "alarm", plan.AlarmName, issues, conflictEntries);
                        }
                        else
                        {
                            plan.AlarmAction = ActionCreate;
                            issues.Add(Issue(plan.RowIndex, plan.Name, "alarm_name", "TAG",
                                "Alarm '" + plan.AlarmName + "' already exists live in an Include Project; creating it in the own Project would shadow the Include row."));
                        }
                    }
                    else
                    {
                        plan.AlarmAction = ActionCreate;
                    }
                }

                // Trend.
                if (plan.Trend != null)
                {
                    if (plan.ExistingTrend != null)
                    {
                        if (conflictPolicy == "upsert") plan.TrendAction = ActionUpdate;
                        else if (conflictPolicy == "skip") plan.TrendAction = ActionSkip;
                        else
                        {
                            plan.TrendAction = ActionSkip;
                            AddConflict(plan, "trend", plan.TrendName, issues, conflictEntries);
                        }
                    }
                    else if (plan.IncludeOnlyTrend)
                    {
                        if (conflictPolicy == "skip")
                        {
                            plan.TrendAction = ActionSkip;
                        }
                        else if (conflictPolicy == "fail")
                        {
                            plan.TrendAction = ActionSkip;
                            AddConflict(plan, "trend", plan.TrendName, issues, conflictEntries);
                        }
                        else
                        {
                            plan.TrendAction = ActionCreate;
                            issues.Add(Issue(plan.RowIndex, plan.Name, "trend_name", "NAME",
                                "Trend '" + plan.TrendName + "' already exists live in an Include Project; creating it in the own Project would shadow the Include row."));
                        }
                    }
                    else
                    {
                        plan.TrendAction = ActionCreate;
                    }
                }
            }
        }

        private static void AddConflict(RowPlan plan, string entity, string targetName, List<object> issues, List<object> conflictEntries)
        {
            conflictEntries.Add(new Dictionary<string, object>
            {
                { "row_index", plan.RowIndex },
                { "name", plan.Name },
                { "entity", entity },
                { "target_name", targetName }
            });
            string field = entity == "tag" ? "name" : (entity == "alarm" ? "alarm_name" : "trend_name");
            string dbfField = entity == "tag" ? "NAME" : (entity == "alarm" ? "TAG" : "NAME");
            issues.Add(Issue(plan.RowIndex, plan.Name, field, dbfField,
                "conflict_policy 'fail': " + entity + " '" + targetName + "' (import row " + plan.RowIndex
                + ", tag '" + plan.Name + "') already exists in the Project; the entire import was refused with zero writes."));
        }

        // ------------------------------------------------------------------
        // Results and live write
        // ------------------------------------------------------------------

        private static List<object> BuildPlannedChanges(List<RowPlan> plans)
        {
            List<object> planned = new List<object>();
            foreach (RowPlan plan in plans)
            {
                planned.Add(new Dictionary<string, object>
                {
                    { "row_index", plan.RowIndex },
                    { "entity", "tag" },
                    { "name", plan.Name },
                    { "target_name", plan.Name },
                    { "action", plan.TagAction },
                    { "type", plan.Type },
                    { "unit", plan.Unit },
                    { "addr", plan.Addr },
                    { "cluster", plan.ClusterResolved }
                });
                if (plan.Alarm != null)
                {
                    planned.Add(new Dictionary<string, object>
                    {
                        { "row_index", plan.RowIndex },
                        { "entity", "alarm" },
                        { "name", plan.Name },
                        { "target_name", plan.AlarmName },
                        { "action", plan.AlarmAction },
                        { "kind", plan.Alarm.Kind },
                        { "alarm_name", plan.AlarmName }
                    });
                }

                if (plan.Trend != null)
                {
                    planned.Add(new Dictionary<string, object>
                    {
                        { "row_index", plan.RowIndex },
                        { "entity", "trend" },
                        { "name", plan.Name },
                        { "target_name", plan.TrendName },
                        { "action", plan.TrendAction },
                        { "trend_name", plan.TrendName }
                    });
                }
            }

            return planned;
        }

        private static ToolResult BuildDryRunResult(ChainResult chain, List<RowPlan> plans, List<string> warnings, string conflictPolicy, string detectedFormat, List<object> skippedRows)
        {
            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "dry_run", true },
                { "conflict_policy", conflictPolicy },
                { "detected_format", detectedFormat ?? "canonical" },
                { "skipped_rows", skippedRows ?? new List<object>() },
                { "skipped_rows_count", skippedRows != null ? skippedRows.Count : 0 },
                { "rows_parsed", plans.Count },
                { "tags_to_create", plans.Count(p => p.TagAction == ActionCreate) },
                { "tags_to_update", plans.Count(p => p.TagAction == ActionUpdate) },
                { "tags_to_skip", plans.Count(p => p.TagAction == ActionSkip) },
                { "alarms_to_create", plans.Count(p => p.Alarm != null && p.AlarmAction == ActionCreate) },
                { "alarms_to_update", plans.Count(p => p.Alarm != null && p.AlarmAction == ActionUpdate) },
                { "alarms_to_skip", plans.Count(p => p.Alarm != null && p.AlarmAction == ActionSkip) },
                { "trends_to_create", plans.Count(p => p.Trend != null && p.TrendAction == ActionCreate) },
                { "trends_to_update", plans.Count(p => p.Trend != null && p.TrendAction == ActionUpdate) },
                { "trends_to_skip", plans.Count(p => p.Trend != null && p.TrendAction == ActionSkip) },
                { "warnings", warnings.Cast<object>().ToList() },
                { "planned_changes", BuildPlannedChanges(plans) }
            };
            return ToolResult.Success(data, warnings);
        }

        private ToolResult BuildLiveResult(
            ChainResult chain,
            List<RowPlan> plans,
            List<string> warnings,
            string conflictPolicy,
            LoadedTable ownVariable,
            LoadedTable ownDigital,
            LoadedTable ownAnalog,
            LoadedTable ownTrend,
            string detectedFormat,
            List<object> skippedRows)
        {
            string operationId = Guid.NewGuid().ToString("N");
            string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);

            List<LoadedTable> affected = new List<LoadedTable>();
            if (plans.Any(p => p.TagAction == ActionCreate || p.TagAction == ActionUpdate))
            {
                affected.Add(ownVariable);
            }

            if (plans.Any(p => p.Alarm != null && p.Alarm.Kind == "digital"
                && (p.AlarmAction == ActionCreate || p.AlarmAction == ActionUpdate)))
            {
                affected.Add(ownDigital);
            }

            if (plans.Any(p => p.Alarm != null && p.Alarm.Kind == "analog"
                && (p.AlarmAction == ActionCreate || p.AlarmAction == ActionUpdate)))
            {
                affected.Add(ownAnalog);
            }

            if (plans.Any(p => p.Trend != null
                && (p.TrendAction == ActionCreate || p.TrendAction == ActionUpdate)))
            {
                affected.Add(ownTrend);
            }

            // Single multi-table Snapshot Backup BEFORE any write.
            List<string> backups = new List<string>();
            foreach (LoadedTable table in affected)
            {
                backups.Add(BackupTable(chain.Own.Name, table, operationId, operationTimestamp));
            }

            List<string> tagsCreated = new List<string>();
            List<string> tagsUpdated = new List<string>();
            List<string> tagsSkipped = new List<string>();
            List<string> alarmsCreated = new List<string>();
            List<string> alarmsUpdated = new List<string>();
            List<string> alarmsSkipped = new List<string>();
            List<string> trendsCreated = new List<string>();
            List<string> trendsUpdated = new List<string>();
            List<string> trendsSkipped = new List<string>();

            foreach (RowPlan plan in plans)
            {
                if (plan.TagAction == ActionCreate)
                {
                    ApplyCreate(ownVariable, plan.TagStorage);
                    tagsCreated.Add(plan.Name);
                }
                else if (plan.TagAction == ActionUpdate)
                {
                    ApplyUpdate(ownVariable, plan.ExistingTag, plan.TagStorage);
                    tagsUpdated.Add(plan.Name);
                }
                else if (plan.TagAction == ActionSkip)
                {
                    tagsSkipped.Add(plan.Name);
                }

                if (plan.Alarm != null)
                {
                    LoadedTable alarmTable = plan.Alarm.Kind == "analog" ? ownAnalog : ownDigital;
                    if (plan.AlarmAction == ActionCreate)
                    {
                        ApplyCreate(alarmTable, WithoutMarker(plan.AlarmStorage));
                        alarmsCreated.Add(plan.AlarmName);
                    }
                    else if (plan.AlarmAction == ActionUpdate)
                    {
                        ApplyUpdate(alarmTable, plan.ExistingAlarm, WithoutMarker(plan.AlarmStorage));
                        alarmsUpdated.Add(plan.AlarmName);
                    }
                    else if (plan.AlarmAction == ActionSkip)
                    {
                        alarmsSkipped.Add(plan.AlarmName);
                    }
                }

                if (plan.Trend != null)
                {
                    if (plan.TrendAction == ActionCreate)
                    {
                        ApplyCreate(ownTrend, plan.TrendStorage);
                        trendsCreated.Add(plan.TrendName);
                    }
                    else if (plan.TrendAction == ActionUpdate)
                    {
                        ApplyUpdate(ownTrend, plan.ExistingTrend, plan.TrendStorage);
                        trendsUpdated.Add(plan.TrendName);
                    }
                    else if (plan.TrendAction == ActionSkip)
                    {
                        trendsSkipped.Add(plan.TrendName);
                    }
                }
            }

            var swapped = new List<Tuple<LoadedTable, string>>();
            try
            {
                for (int i = 0; i < affected.Count; i++)
                {
                    LoadedTable table = affected[i];
                    WriteTableAtomically(table, chain.Own.Directory);
                    swapped.Add(Tuple.Create(table, backups[i]));
                    DeleteStaleIndex(chain.Own.Directory, table.ActualFileName);
                }
            }
            catch
            {
                for (int i = swapped.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        RestoreTableFromSnapshot(swapped[i].Item2, swapped[i].Item1.FilePath, chain.Own.Directory);
                        DeleteStaleIndex(chain.Own.Directory, swapped[i].Item1.ActualFileName);
                    }
                    catch (Exception)
                    {
                        // Best-effort rollback of remaining swapped tables.
                    }
                }

                throw;
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "dry_run", false },
                { "conflict_policy", conflictPolicy },
                { "detected_format", detectedFormat ?? "canonical" },
                { "skipped_rows", skippedRows ?? new List<object>() },
                { "skipped_rows_count", skippedRows != null ? skippedRows.Count : 0 },
                { "rows_parsed", plans.Count },
                { "operation_id", operationId },
                { "backup_id", operationId },
                { "backups", backups.Cast<object>().ToList() },
                { "backup_ids", backups.Cast<object>().ToList() },
                { "tables", affected.Select(t => (object)t.Definition.WireName).ToList() },
                { "dbf_files", affected.Select(t => (object)t.ActualFileName).ToList() },
                { "planned_changes", BuildPlannedChanges(plans) },
                { "warnings", warnings.Cast<object>().ToList() },

                { "tags_created", tagsCreated.Cast<object>().ToList() },
                { "tags_updated", tagsUpdated.Cast<object>().ToList() },
                { "tags_skipped", tagsSkipped.Cast<object>().ToList() },
                { "tags_created_count", tagsCreated.Count },
                { "tags_updated_count", tagsUpdated.Count },
                { "tags_skipped_count", tagsSkipped.Count },
                { "tags_to_create", tagsCreated.Count },
                { "tags_to_update", tagsUpdated.Count },
                { "tags_to_skip", tagsSkipped.Count },

                { "alarms_created", alarmsCreated.Cast<object>().ToList() },
                { "alarms_updated", alarmsUpdated.Cast<object>().ToList() },
                { "alarms_skipped", alarmsSkipped.Cast<object>().ToList() },
                { "alarms_created_count", alarmsCreated.Count },
                { "alarms_updated_count", alarmsUpdated.Count },
                { "alarms_skipped_count", alarmsSkipped.Count },
                { "alarms_to_create", alarmsCreated.Count },
                { "alarms_to_update", alarmsUpdated.Count },
                { "alarms_to_skip", alarmsSkipped.Count },

                { "trends_created", trendsCreated.Cast<object>().ToList() },
                { "trends_updated", trendsUpdated.Cast<object>().ToList() },
                { "trends_skipped", trendsSkipped.Cast<object>().ToList() },
                { "trends_created_count", trendsCreated.Count },
                { "trends_updated_count", trendsUpdated.Count },
                { "trends_skipped_count", trendsSkipped.Count },
                { "trends_to_create", trendsCreated.Count },
                { "trends_to_update", trendsUpdated.Count },
                { "trends_to_skip", trendsSkipped.Count },

                { "created", tagsCreated.Cast<object>().ToList() },
                { "updated", tagsUpdated.Cast<object>().ToList() },
                { "skipped", tagsSkipped.Cast<object>().ToList() },
                { "created_count", tagsCreated.Count },
                { "updated_count", tagsUpdated.Count },
                { "skipped_count", tagsSkipped.Count }
            };
            return ToolResult.Success(data, warnings);
        }

        private static Dictionary<string, string> WithoutMarker(Dictionary<string, string> storage)
        {
            Dictionary<string, string> clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> pair in storage)
            {
                if (!string.Equals(pair.Key, "__cross_subtype__", StringComparison.Ordinal))
                {
                    clean[pair.Key] = pair.Value;
                }
            }

            return clean;
        }

        private static void ApplyCreate(LoadedTable table, Dictionary<string, string> storage)
        {
            byte[] raw = table.Table.CreateBlankRecordBytes();
            foreach (KeyValuePair<string, string> entry in storage)
            {
                DbfFieldDefinition field = table.Table.FindField(entry.Key);
                if (field != null)
                {
                    table.Table.ApplyFieldValue(raw, field, entry.Value);
                }
            }

            table.Table.Records.Add(new DbfRecord(table.Table.Records.Count, false, raw, table.Table.DecodeRecord(raw)));
        }

        private static void ApplyUpdate(LoadedTable table, DbfRecord existing, Dictionary<string, string> storage)
        {
            byte[] raw = (byte[])existing.RawBytes.Clone();
            foreach (KeyValuePair<string, string> entry in storage)
            {
                DbfFieldDefinition field = table.Table.FindField(entry.Key);
                if (field != null)
                {
                    table.Table.ApplyFieldValue(raw, field, entry.Value);
                }
            }

            existing.RawBytes = raw;
            existing.Values = table.Table.DecodeRecord(raw);
        }

        // ------------------------------------------------------------------
        // Input parsing (rows / csv_content / file_path)
        // ------------------------------------------------------------------

        private static ParsedInput CanonicalParsed(List<Dictionary<string, object>> rows)
        {
            return new ParsedInput
            {
                Rows = rows ?? new List<Dictionary<string, object>>(),
                DetectedFormat = "canonical",
                SkippedObjects = new List<object>(),
                VendorWarnings = new List<string>()
            };
        }

        private static ParsedInput VendorParsed(VendorParseResult result)
        {
            return new ParsedInput
            {
                Rows = result.Rows,
                DetectedFormat = result.DetectedFormat,
                SkippedObjects = result.SkippedAsObjects(),
                VendorWarnings = result.Warnings
            };
        }

        private static string DetectXmlFormat(string xml, string projectName, string field)
        {
            XDocument document;
            try
            {
                document = VendorXml.LoadSecure(xml, "XML");
            }
            catch (VendorPlcParseException ex)
            {
                throw InputValidation(projectName, ex.Message, field);
            }

            XElement root = document.Root;
            if (root == null)
            {
                throw InputValidation(projectName, "XML content has no root element.", field);
            }

            string rootName = root.Name.LocalName ?? string.Empty;
            if (string.Equals(rootName, "RSLogix5000Content", StringComparison.OrdinalIgnoreCase))
            {
                return "l5x";
            }

            if (string.Equals(rootName, "Document", StringComparison.OrdinalIgnoreCase))
            {
                return "tia_xml";
            }

            foreach (XElement descendant in root.DescendantsAndSelf())
            {
                string local = descendant.Name.LocalName ?? string.Empty;
                if (local.StartsWith("SW.Tags.", StringComparison.OrdinalIgnoreCase)
                    || local.StartsWith("SW.Blocks.", StringComparison.OrdinalIgnoreCase))
                {
                    return "tia_xml";
                }
            }

            throw InputValidation(
                projectName,
                "XML content root '" + rootName + "' is neither a Rockwell L5X export "
                + "(<RSLogix5000Content>) nor a Siemens SimaticML export (<Document>).",
                field);
        }

        private static ParsedInput ParseVendorXml(
            string xml,
            string detectedFormat,
            string projectName,
            string field,
            string defaultUnit,
            string tagPrefix,
            int maxArrayElements,
            bool s7NtSyntax)
        {
            try
            {
                VendorParseResult result = string.Equals(detectedFormat, "l5x", StringComparison.OrdinalIgnoreCase)
                    ? RockwellL5xParser.Parse(xml, defaultUnit, tagPrefix, maxArrayElements)
                    : SiemensTiaParser.ParseXml(xml, defaultUnit, tagPrefix, s7NtSyntax);
                return VendorParsed(result);
            }
            catch (VendorPlcParseException ex)
            {
                ParsedInput empty = new ParsedInput
                {
                    DetectedFormat = detectedFormat,
                    SkippedObjects = new List<object>(),
                    VendorWarnings = new List<string>()
                };
                throw VendorValidation(projectName, ex.Message, field, detectedFormat, empty);
            }
        }

        private static ParsedInput ParseVendorCsv(
            string content,
            string projectName,
            string field,
            string defaultUnit,
            string tagPrefix,
            bool s7NtSyntax)
        {
            try
            {
                return VendorParsed(SiemensTiaParser.ParseCsv(content, defaultUnit, tagPrefix, s7NtSyntax));
            }
            catch (VendorPlcParseException ex)
            {
                ParsedInput empty = new ParsedInput
                {
                    DetectedFormat = "tia_csv",
                    SkippedObjects = new List<object>(),
                    VendorWarnings = new List<string>()
                };
                throw VendorValidation(projectName, ex.Message, field, "tia_csv", empty);
            }
        }

        private static ParsedInput ParseCsvContent(
            string content,
            string projectName,
            string field,
            string explicitFormat,
            string defaultUnit,
            string tagPrefix,
            bool s7NtSyntax)
        {
            string candidate = SiemensTiaParser.IsTiaCsvContent(content) ? "tia_csv" : "canonical";
            EnsureExplicitFormatMatches(projectName, explicitFormat, candidate, field);
            if (string.Equals(candidate, "tia_csv", StringComparison.OrdinalIgnoreCase))
            {
                return ParseVendorCsv(content, projectName, field, defaultUnit, tagPrefix, s7NtSyntax);
            }

            return CanonicalParsed(ParseCsv(content, projectName));
        }

        private static ParsedInput ParseInput(
            IReadOnlyDictionary<string, object> arguments,
            string projectName,
            string explicitFormat,
            string defaultUnit,
            string tagPrefix,
            int maxArrayElements,
            bool s7NtSyntax)
        {
            bool hasRows = HasArgument(arguments, "rows");
            bool hasCsv = HasArgument(arguments, "csv_content");
            bool hasXml = HasArgument(arguments, "xml_content");
            bool hasFile = HasArgument(arguments, "file_path");
            int modeCount = (hasRows ? 1 : 0) + (hasCsv ? 1 : 0) + (hasXml ? 1 : 0) + (hasFile ? 1 : 0);
            if (modeCount != 1)
            {
                throw TopologyToolArguments.Validation(
                    "Exactly one of 'rows', 'csv_content', 'xml_content', or 'file_path' must be provided.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "input_mode" },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Exactly one of 'rows', 'csv_content', 'xml_content', or 'file_path' must be provided; got "
                                + modeCount + ".", "rows"))
                        }
                    }));
            }

            if (hasRows)
            {
                EnsureExplicitFormatMatches(projectName, explicitFormat, "canonical", "rows");
                object value = arguments["rows"];
                List<object> items = ToObjectList(value);
                if (items == null)
                {
                    throw InputValidation(projectName, "Argument 'rows' must be an array of row objects.", "rows");
                }

                return CanonicalParsed(RowsFromObjects(items, projectName, "rows"));
            }

            if (hasXml)
            {
                object value = arguments["xml_content"];
                string text = value as string;
                if (text == null)
                {
                    throw InputValidation(projectName, "Argument 'xml_content' must be a string.", "xml_content");
                }

                if (string.IsNullOrWhiteSpace(text))
                {
                    throw InputValidation(projectName, "Argument 'xml_content' must not be empty.", "xml_content");
                }

                string candidate = DetectXmlFormat(text, projectName, "xml_content");
                EnsureExplicitFormatMatches(projectName, explicitFormat, candidate, "xml_content");
                return ParseVendorXml(text, candidate, projectName, "xml_content", defaultUnit, tagPrefix, maxArrayElements, s7NtSyntax);
            }

            if (hasCsv)
            {
                object value = arguments["csv_content"];
                string text = value as string;
                if (text == null)
                {
                    throw InputValidation(projectName, "Argument 'csv_content' must be a string.", "csv_content");
                }

                return ParseCsvContent(text, projectName, "csv_content", explicitFormat, defaultUnit, tagPrefix, s7NtSyntax);
            }

            // file_path.
            object fileValue = arguments["file_path"];
            string filePath = fileValue as string;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw InputValidation(projectName, "Argument 'file_path' must be a non-empty string path.", "file_path");
            }

            filePath = filePath.Trim();
            string extension = Path.GetExtension(filePath);
            if (!string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(extension, ".l5x", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(extension, ".xml", StringComparison.OrdinalIgnoreCase))
            {
                throw InputValidation(projectName,
                    "Argument 'file_path' must point to a .csv, .json, .l5x, or .xml file; got extension '"
                    + (extension ?? string.Empty) + "'.", "file_path");
            }

            if (!File.Exists(filePath))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "I/O list file '" + filePath + "' was not found.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "file_path", filePath },
                        { "reason", "not_found" },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "I/O list file '" + filePath + "' does not exist.", "file_path"))
                        }
                    });
            }

            string content;
            try
            {
                content = File.ReadAllText(filePath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                throw InputValidation(projectName,
                    "I/O list file '" + filePath + "' could not be read: " + ex.Message, "file_path");
            }

            if (string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
            {
                EnsureExplicitFormatMatches(projectName, explicitFormat, "canonical", "file_path");
                return CanonicalParsed(ParseJsonFile(content, projectName));
            }

            if (string.Equals(extension, ".csv", StringComparison.OrdinalIgnoreCase))
            {
                return ParseCsvContent(content, projectName, "file_path", explicitFormat, defaultUnit, tagPrefix, s7NtSyntax);
            }

            // .l5x / .xml: inspect the root element for auto-detection.
            string xmlCandidate = DetectXmlFormat(content, projectName, "file_path");
            EnsureExplicitFormatMatches(projectName, explicitFormat, xmlCandidate, "file_path");
            return ParseVendorXml(content, xmlCandidate, projectName, "file_path", defaultUnit, tagPrefix, maxArrayElements, s7NtSyntax);
        }

        private static ToolException InputValidation(string projectName, string message, string field)
        {
            return TopologyToolArguments.Validation(
                message,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, field)) }
                }));
        }

        private static bool HasArgument(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            return arguments.TryGetValue(name, out value) && value != null;
        }

        private static List<object> ToObjectList(object value)
        {
            if (value == null || value is string)
            {
                return null;
            }

            if (TopologyToolArguments.AsDictionary(value) != null)
            {
                return null;
            }

            IEnumerable enumerable = value as IEnumerable;
            if (enumerable == null)
            {
                return null;
            }

            List<object> items = new List<object>();
            foreach (object item in enumerable)
            {
                items.Add(item);
            }

            return items;
        }

        private static List<Dictionary<string, object>> RowsFromObjects(List<object> items, string projectName, string sourceField)
        {
            if (items.Count == 0)
            {
                throw InputValidation(projectName,
                    "Argument '" + sourceField + "' must contain at least one row.", sourceField);
            }

            List<object> issues = new List<object>();
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            for (int i = 0; i < items.Count; i++)
            {
                Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(items[i]);
                if (dict == null)
                {
                    issues.Add(Issue(i, null, sourceField, null,
                        sourceField + "[" + i + "] must be an object of canonical I/O fields."));
                    continue;
                }

                rows.Add(dict);
            }

            if (issues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "I/O list rows failed validation; no values were written.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", issues }
                    });
            }

            return rows;
        }

        private static List<Dictionary<string, object>> ParseJsonFile(string content, string projectName)
        {
            object root;
            try
            {
                JavaScriptSerializer serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = int.MaxValue;
                root = serializer.Deserialize<object>(content);
            }
            catch (Exception ex)
            {
                throw InputValidation(projectName,
                    "JSON I/O list file is malformed: " + ex.Message, "file_path");
            }

            List<object> items = ToObjectList(root);
            if (items == null)
            {
                Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(root);
                if (dict != null)
                {
                    object rowsValue;
                    if (TryGetRaw(dict, new[] { "rows" }, out rowsValue))
                    {
                        items = ToObjectList(rowsValue);
                    }
                }
            }

            if (items == null)
            {
                throw InputValidation(projectName,
                    "JSON I/O list file must be a JSON array of row objects or an object with a 'rows' array.", "file_path");
            }

            return RowsFromObjects(items, projectName, "file_path");
        }

        private static List<Dictionary<string, object>> ParseCsv(string content, string projectName)
        {
            List<List<string>> records = ParseCsvRecords(content, projectName);
            List<List<string>> nonBlank = new List<List<string>>();
            foreach (List<string> record in records)
            {
                bool allBlank = true;
                foreach (string field in record)
                {
                    if (!string.IsNullOrWhiteSpace(field))
                    {
                        allBlank = false;
                        break;
                    }
                }

                if (!allBlank)
                {
                    nonBlank.Add(record);
                }
            }

            if (nonBlank.Count == 0)
            {
                throw InputValidation(projectName,
                    "CSV I/O list must contain a header row and at least one data row.", "csv_content");
            }

            List<string> headers = new List<string>();
            HashSet<string> seenHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<object> headerIssues = new List<object>();
            foreach (string rawHeader in nonBlank[0])
            {
                string header = (rawHeader ?? string.Empty).Trim();
                if (header.Length > 0 && header[0] == '\uFEFF')
                {
                    header = header.Substring(1).Trim();
                }

                if (header.Length == 0)
                {
                    headerIssues.Add(TopologyToolArguments.Issue("CSV header names must not be empty.", "csv_content"));
                    headers.Add(header);
                    continue;
                }

                if (!seenHeaders.Add(header))
                {
                    headerIssues.Add(TopologyToolArguments.Issue(
                        "CSV header '" + header + "' appears more than once (case-insensitive).", "csv_content"));
                }

                headers.Add(header);
            }

            if (headerIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "CSV I/O list header failed validation; no values were written.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", headerIssues }
                    });
            }

            if (nonBlank.Count < 2)
            {
                throw InputValidation(projectName,
                    "CSV I/O list must contain at least one data row below the header.", "csv_content");
            }

            List<object> issues = new List<object>();
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            for (int r = 1; r < nonBlank.Count; r++)
            {
                List<string> record = nonBlank[r];
                int dataIndex = r - 1;
                if (record.Count > headers.Count)
                {
                    issues.Add(Issue(dataIndex, null, "csv_content", null,
                        "CSV data row " + (dataIndex + 1) + " has " + record.Count
                        + " fields but the header defines " + headers.Count + "; quote fields containing commas."));
                    continue;
                }

                Dictionary<string, object> row = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (int c = 0; c < headers.Count; c++)
                {
                    string value = c < record.Count ? record[c] : string.Empty;
                    row[headers[c]] = value;
                }

                rows.Add(row);
            }

            if (issues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "CSV I/O list failed parsing; no values were written.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", issues }
                    });
            }

            if (rows.Count == 0)
            {
                throw InputValidation(projectName,
                    "CSV I/O list must contain at least one data row below the header.", "csv_content");
            }

            return rows;
        }

        private static List<List<string>> ParseCsvRecords(string content, string projectName)
        {
            List<List<string>> records = new List<List<string>>();
            List<string> row = new List<string>();
            StringBuilder field = new StringBuilder();
            bool inQuotes = false;
            bool fieldStarted = false;

            for (int i = 0; i < content.Length; i++)
            {
                char c = content[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < content.Length && content[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        field.Append(c);
                    }

                    continue;
                }

                if (c == '"' && field.Length == 0 && !fieldStarted)
                {
                    inQuotes = true;
                    fieldStarted = true;
                }
                else if (c == ',')
                {
                    row.Add(field.ToString());
                    field.Length = 0;
                    fieldStarted = false;
                }
                else if (c == '\r')
                {
                    if (i + 1 < content.Length && content[i + 1] == '\n')
                    {
                        i++;
                    }

                    row.Add(field.ToString());
                    records.Add(row);
                    row = new List<string>();
                    field.Length = 0;
                    fieldStarted = false;
                }
                else if (c == '\n')
                {
                    row.Add(field.ToString());
                    records.Add(row);
                    row = new List<string>();
                    field.Length = 0;
                    fieldStarted = false;
                }
                else
                {
                    field.Append(c);
                    fieldStarted = true;
                }
            }

            if (inQuotes)
            {
                throw InputValidation(projectName,
                    "CSV I/O list contains an unterminated quoted field.", "csv_content");
            }

            if (field.Length > 0 || fieldStarted || row.Count > 0)
            {
                row.Add(field.ToString());
                records.Add(row);
            }

            return records;
        }

        // ------------------------------------------------------------------
        // Reference sets / indexes
        // ------------------------------------------------------------------

        private sealed class ReferenceSets
        {
            public readonly HashSet<string> UnitNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> ProtocolByUnitUpper =
                new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly HashSet<string> ClusterNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> ClusterDisplayByUpper =
                new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly HashSet<string> EquipmentNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> CategoryNamesUpper = new HashSet<string>(StringComparer.Ordinal);
        }

        private static ReferenceSets BuildReferenceSets(ChainResult chain)
        {
            ReferenceSets references = new ReferenceSets();
            foreach (ChainProject project in chain.Projects)
            {
                LoadedTable units; bool found; string parseError;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.IoDevice), out units, out found, out parseError))
                {
                    AddLiveNames(units, "NAME", references.UnitNamesUpper, null);
                    AddLiveUnitProtocols(units, references.ProtocolByUnitUpper);
                }

                LoadedTable clusterTable;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.Cluster), out clusterTable, out found, out parseError))
                {
                    AddLiveNames(clusterTable, "NAME", references.ClusterNamesUpper, references.ClusterDisplayByUpper);
                }

                LoadedTable equipTable;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.Equipment), out equipTable, out found, out parseError))
                {
                    AddLiveNames(equipTable, "NAME", references.EquipmentNamesUpper, null);
                }

                LoadedTable categoryTable;
                if (TryLoadCategoryTable(project.Directory, out categoryTable))
                {
                    AddLiveNames(categoryTable, "CATEGORY", references.CategoryNamesUpper, null);
                }
            }

            return references;
        }

        private static void AddLiveNames(
            LoadedTable loaded,
            string fieldName,
            HashSet<string> target,
            Dictionary<string, string> displayByUpper)
        {
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, fieldName);
                if (name.Length > 0)
                {
                    string upper = name.ToUpperInvariant();
                    target.Add(upper);
                    if (displayByUpper != null && !displayByUpper.ContainsKey(upper))
                    {
                        displayByUpper[upper] = name;
                    }
                }
            }
        }

        /// <summary>First live PROTOCOL per unit NAME (upper-cased) across the chain; own Project wins (chain order).</summary>
        private static void AddLiveUnitProtocols(LoadedTable loaded, Dictionary<string, string> target)
        {
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, "NAME");
                if (name.Length == 0)
                {
                    continue;
                }

                string key = name.ToUpperInvariant();
                if (!target.ContainsKey(key))
                {
                    target[key] = FieldString(record.Values, "PROTOCOL").ToUpperInvariant();
                }
            }
        }

        private static bool TryLoadCategoryTable(string projectDirectory, out LoadedTable loaded)
        {
            bool found;
            string parseError;
            if (TryLoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.AlarmCategory), out loaded, out found, out parseError))
            {
                return true;
            }

            // Some projects ship the alarm-category table as ALMCAT.DBF.
            return TryLoadTableByFileName(
                projectDirectory,
                DomainTableCatalog.Get(DomainTable.AlarmCategory),
                "almcat.dbf",
                out loaded, out found, out parseError);
        }

        private static Dictionary<string, List<DbfRecord>> IndexByName(LoadedTable loaded, string fieldName)
        {
            Dictionary<string, List<DbfRecord>> map = new Dictionary<string, List<DbfRecord>>(StringComparer.OrdinalIgnoreCase);
            if (loaded == null)
            {
                return map;
            }

            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, fieldName);
                if (name.Length == 0)
                {
                    continue;
                }

                List<DbfRecord> list;
                if (!map.TryGetValue(name, out list))
                {
                    list = new List<DbfRecord>();
                    map[name] = list;
                }

                list.Add(record);
            }

            return map;
        }

        private static Dictionary<string, List<DbfRecord>> BuildAddressIndex(LoadedTable variable)
        {
            Dictionary<string, List<DbfRecord>> map = new Dictionary<string, List<DbfRecord>>(StringComparer.OrdinalIgnoreCase);
            foreach (DbfRecord record in variable.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string unit = FieldString(record.Values, "UNIT");
                string addr = FieldString(record.Values, "ADDR");
                if (unit.Length == 0 || addr.Length == 0)
                {
                    continue;
                }

                string key = AddressKey(FieldString(record.Values, "CLUSTER"), unit, addr);
                List<DbfRecord> list;
                if (!map.TryGetValue(key, out list))
                {
                    list = new List<DbfRecord>();
                    map[key] = list;
                }

                list.Add(record);
            }

            return map;
        }

        private static List<DbfRecord> Lookup(Dictionary<string, List<DbfRecord>> map, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return new List<DbfRecord>();
            }

            List<DbfRecord> list;
            return map.TryGetValue(name.Trim(), out list) ? list : new List<DbfRecord>();
        }

        private static HashSet<string> BuildIncludeNames(ChainResult chain, int kind)
        {
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn)
                {
                    continue;
                }

                if (kind == 0 && project.VariableTable != null)
                {
                    AddNames(project.VariableTable, "NAME", names);
                }
                else if (kind == 1)
                {
                    if (project.DigitalTable != null) AddNames(project.DigitalTable, "TAG", names);
                    if (project.AnalogTable != null) AddNames(project.AnalogTable, "TAG", names);
                    if (project.AdvancedTable != null) AddNames(project.AdvancedTable, "TAG", names);
                }
                else if (kind == 2 && project.TrendTable != null)
                {
                    AddNames(project.TrendTable, "NAME", names);
                }
            }

            return names;
        }

        private static void AddNames(LoadedTable loaded, string fieldName, HashSet<string> names)
        {
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, fieldName);
                if (name.Length > 0)
                {
                    names.Add(name);
                }
            }
        }

        // ------------------------------------------------------------------
        // Include chain (mirrors VariableTagService)
        // ------------------------------------------------------------------

        private sealed class ChainProject
        {
            public string Name;
            public string Directory;
            public int SearchOrder;
            public bool IsOwn;
            public LoadedTable VariableTable;
            public LoadedTable DigitalTable;
            public LoadedTable AnalogTable;
            public LoadedTable AdvancedTable;
            public LoadedTable TrendTable;
        }

        private sealed class ChainResult
        {
            public ChainProject Own;
            public List<ChainProject> Projects;
            public List<string> Warnings;
        }

        private sealed class RegistryRowInfo
        {
            public string Name;
            public string Path;
        }

        private sealed class RegistryInfo
        {
            public readonly Dictionary<string, RegistryRowInfo> Rows =
                new Dictionary<string, RegistryRowInfo>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class ChainWalkState
        {
            public RegistryInfo Registry;
            public string UserRoot;
            public List<ChainProject> Projects = new List<ChainProject>();
            public List<string> Warnings = new List<string>();
            public HashSet<string> WarningKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> StackKeys = new List<string>();
            public List<string> StackDisplay = new List<string>();
        }

        private ChainResult BuildChain(string projectName)
        {
            List<string> warnings = new List<string>();
            RegistryInfo registry = LoadRegistryOrNull(warnings);
            string ownDirectory;
            string ownDisplayName;
            ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);

            ChainWalkState state = new ChainWalkState
            {
                Registry = registry,
                UserRoot = ResolveUserRootOrNull(),
                Warnings = warnings
            };
            EnterChainNode(state, projectName, null, ownDirectory, ownDisplayName, isRoot: true);

            ChainProject own = state.Projects.FirstOrDefault(p => p.IsOwn);
            return new ChainResult
            {
                Own = own,
                Projects = state.Projects,
                Warnings = state.Warnings
            };
        }

        private void EnterChainNode(
            ChainWalkState state,
            string nameAsWritten,
            string parentDisplay,
            string preselectedDirectory,
            string preselectedDisplay,
            bool isRoot)
        {
            string trimmed = (nameAsWritten ?? string.Empty).Trim();
            string key = trimmed.ToUpperInvariant();

            if (!isRoot && state.StackKeys.Contains(key))
            {
                int start = state.StackKeys.IndexOf(key);
                List<string> cyclePath = new List<string>();
                for (int i = start; i < state.StackDisplay.Count; i++)
                {
                    cyclePath.Add(state.StackDisplay[i]);
                }

                cyclePath.Add(preselectedDisplay ?? trimmed);
                AddWarning(state, "circular:" + key,
                    "include_chain_circular: Include '" + trimmed + "' referenced by '" + parentDisplay
                    + "' forms a circular Include chain (" + string.Join(" -> ", cyclePath) + ").");
                return;
            }

            if (state.Visited.Contains(key))
            {
                return;
            }

            string directory = preselectedDirectory;
            string display = preselectedDisplay;
            if (directory == null)
            {
                string reason;
                directory = ResolveChainDirectory(trimmed, state.Registry, state.UserRoot, out reason, out display);
                if (directory == null)
                {
                    state.Visited.Add(key);
                    AddWarning(state, "broken:" + key + ":" + reason,
                        "include_chain_broken: Include '" + trimmed + "' referenced by '" + parentDisplay
                        + "' could not be resolved (" + reason + ").");
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(display))
            {
                display = trimmed;
            }

            ChainProject project = new ChainProject
            {
                Name = display,
                Directory = directory,
                SearchOrder = state.Projects.Count,
                IsOwn = isRoot
            };
            state.Projects.Add(project);
            state.Visited.Add(key);

            List<string> includes;
            string includeFailure;
            if (!TryLoadIncludes(directory, out includes, out includeFailure))
            {
                AddWarning(state, "noincludes:" + key,
                    "include_chain_broken: Project '" + display + "' has no readable INCLUDE.DBF ("
                    + includeFailure + "); its Includes could not be traversed.");
                return;
            }

            state.StackKeys.Add(key);
            state.StackDisplay.Add(display);
            foreach (string includeName in includes)
            {
                EnterChainNode(state, includeName, display, null, null, isRoot: false);
            }

            state.StackKeys.RemoveAt(state.StackKeys.Count - 1);
            state.StackDisplay.RemoveAt(state.StackDisplay.Count - 1);
        }

        private static void AddWarning(ChainWalkState state, string dedupeKey, string warning)
        {
            if (state.WarningKeys.Add(dedupeKey))
            {
                state.Warnings.Add(warning);
            }
        }

        private bool TryLoadIncludes(string projectDirectory, out List<string> includeNames, out string failure)
        {
            includeNames = new List<string>();
            failure = null;
            string filePath = FindFileCaseInsensitive(projectDirectory, IncludeDbfFileName);
            if (filePath == null)
            {
                failure = "include_table_missing";
                return false;
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                failure = "include_table_unreadable: " + ex.Message;
                return false;
            }

            if (table.FindField("NAME") == null)
            {
                failure = "include_table_unreadable: INCLUDE.DBF has no NAME field";
                return false;
            }

            foreach (DbfRecord record in table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, "NAME");
                if (name.Length > 0)
                {
                    includeNames.Add(name);
                }
            }

            return true;
        }

        private void LoadChainOptionalTables(ChainResult chain)
        {
            HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn)
                {
                    continue;
                }

                LoadedTable loaded;
                bool found;
                string parseError;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.VariableTags), out loaded, out found, out parseError))
                {
                    project.VariableTable = loaded;
                }
                else
                {
                    string warning = !found
                        ? "include_chain_broken: Include Project '" + project.Name + "' has no variable.DBF; its Variable Tags were skipped."
                        : "include_chain_broken: Include Project '" + project.Name + "' variable.DBF is not readable (" + parseError + "); its Variable Tags were skipped.";
                    if (warned.Add(project.Name))
                    {
                        chain.Warnings.Add(warning);
                    }
                }

                LoadedTable alarmLoaded;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.DigitalAlarm), out alarmLoaded, out found, out parseError))
                {
                    project.DigitalTable = alarmLoaded;
                }

                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.AnalogAlarm), out alarmLoaded, out found, out parseError))
                {
                    project.AnalogTable = alarmLoaded;
                }

                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.AdvancedAlarm), out alarmLoaded, out found, out parseError))
                {
                    project.AdvancedTable = alarmLoaded;
                }

                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.Trend), out alarmLoaded, out found, out parseError))
                {
                    project.TrendTable = alarmLoaded;
                }
            }
        }

        private void ResolveOwnDirectory(string projectName, RegistryInfo registry, out string directory, out string displayName)
        {
            string reason;
            directory = ResolveChainDirectory(projectName, registry, out reason, out displayName);
            if (directory == null)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectName + "' was not found.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", reason }
                    });
            }
        }

        private string ResolveChainDirectory(
            string name,
            RegistryInfo registry,
            out string reason,
            out string displayName)
        {
            return ResolveChainDirectory(name, registry, ResolveUserRootOrNull(), out reason, out displayName);
        }

        private string ResolveChainDirectory(
            string name,
            RegistryInfo registry,
            string userRoot,
            out string reason,
            out string displayName)
        {
            reason = null;
            displayName = null;
            RegistryRowInfo row = null;
            bool registered = registry != null && registry.Rows.TryGetValue(name, out row);
            if (registered)
            {
                displayName = row.Name;
            }

            string fromHost = null;
            try
            {
                fromHost = _context != null && _context.HostEnvironment != null
                    ? _context.HostEnvironment.ResolveProjectDirectory(name)
                    : null;
            }
            catch (Exception)
            {
                fromHost = null;
            }

            if (!string.IsNullOrWhiteSpace(fromHost) && Directory.Exists(fromHost))
            {
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = DirectoryLeafName(fromHost, name);
                }

                return fromHost;
            }

            if (registered && !string.IsNullOrWhiteSpace(row.Path))
            {
                string fromRegistry = TrimTrailingSeparators(row.Path.Trim());
                if (Directory.Exists(fromRegistry))
                {
                    return fromRegistry;
                }
            }

            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, name);
                if (Directory.Exists(candidate))
                {
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        displayName = DirectoryLeafName(candidate, name);
                    }

                    return candidate;
                }

                string enumerated = FindDirectoryCaseInsensitive(userRoot, name);
                if (enumerated != null)
                {
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        displayName = DirectoryLeafName(enumerated, name);
                    }

                    return enumerated;
                }
            }

            if (registered)
            {
                reason = string.IsNullOrWhiteSpace(row.Path) ? "path_blank_or_unresolvable" : "directory_missing";
            }
            else
            {
                reason = "not_registered";
            }

            return null;
        }

        private static string DirectoryLeafName(string directory, string fallback)
        {
            string trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(leaf) ? fallback : leaf;
        }

        private static string FindDirectoryCaseInsensitive(string parentDirectory, string name)
        {
            if (string.IsNullOrWhiteSpace(parentDirectory) || !Directory.Exists(parentDirectory))
            {
                return null;
            }

            foreach (string directory in Directory.GetDirectories(parentDirectory))
            {
                if (string.Equals(Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), name, StringComparison.OrdinalIgnoreCase))
                {
                    return directory;
                }
            }

            return null;
        }

        private RegistryInfo LoadRegistryOrNull(List<string> warnings = null)
        {
            RegistryInfo registry = new RegistryInfo();
            string userRoot = ResolveUserRootOrNull();
            if (string.IsNullOrWhiteSpace(userRoot))
            {
                return registry;
            }

            string masterPath = FindFileCaseInsensitive(userRoot, MasterDbfFileName);
            if (masterPath == null)
            {
                return registry;
            }

            try
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(masterPath);
                if (table.FindField("NAME") == null || table.FindField("PATH") == null)
                {
                    if (warnings != null)
                    {
                        warnings.Add("include_chain_broken: MASTER.DBF project registry does not have NAME/PATH fields; directories were resolved via the host environment and User root.");
                    }

                    return registry;
                }

                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string name = FieldString(record.Values, "NAME");
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    RegistryRowInfo row = new RegistryRowInfo
                    {
                        Name = name,
                        Path = FieldString(record.Values, "PATH")
                    };
                    if (!registry.Rows.ContainsKey(name))
                    {
                        registry.Rows[name] = row;
                    }
                }
            }
            catch (DbfFormatException ex)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: MASTER.DBF project registry could not be read (" + ex.Message + "); directories were resolved via the host environment and User root.");
                }
            }

            return registry;
        }

        private string ResolveUserRootOrNull()
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                return null;
            }

            try
            {
                ResolvedPath resolved = _context.HostEnvironment.ResolveUserRootPath();
                if (resolved != null && !string.IsNullOrWhiteSpace(resolved.Path))
                {
                    return resolved.Path;
                }
            }
            catch (Exception)
            {
                // Fall through to the plain resolver.
            }

            try
            {
                return _context.HostEnvironment.ResolveUserRoot();
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Table loading
        // ------------------------------------------------------------------

        private sealed class LoadedTable
        {
            public DomainTableDefinition Definition;
            public string FilePath;
            public string ActualFileName;
            public DbfTableFile Table;
        }

        private LoadedTable LoadOwnTable(ChainProject own, DomainTableDefinition definition, string requiredField, string wireName)
        {
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTable(own.Directory, definition, out loaded, out found, out parseError))
            {
                if (loaded.Table.FindField(requiredField) == null)
                {
                    string message = "Table '" + wireName + "' is not a readable dBASE III file: "
                        + loaded.ActualFileName + " has no " + requiredField + " field.";
                    throw TopologyToolArguments.Validation(
                        message,
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", own.Name },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(loaded.ActualFileName + " must contain a " + requiredField + " field.", "dbf_file")) }
                        }));
                }

                return loaded;
            }

            if (!found)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Table '" + wireName + "' (" + definition.CanonicalDbfFileName + ") was not found in the Project.",
                    new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", definition.CanonicalDbfFileName },
                        { "project_name", own.Name },
                        { "reason", "table_missing" }
                    });
            }

            throw TopologyToolArguments.Validation(
                "Table '" + wireName + "' is not a readable dBASE III file: " + parseError,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "table", definition.WireName },
                    { "dbf_file", definition.CanonicalDbfFileName },
                    { "project_name", own.Name },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(parseError)) }
                }));
        }

        private static LoadedTable LoadOwnOptionalTable(ChainProject own, DomainTableDefinition definition)
        {
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTable(own.Directory, definition, out loaded, out found, out parseError))
            {
                return loaded;
            }

            return null;
        }

        private static bool TryLoadTable(
            string projectDirectory,
            DomainTableDefinition definition,
            out LoadedTable loaded,
            out bool fileFound,
            out string parseError)
        {
            return TryLoadTableByFileName(projectDirectory, definition, definition.CanonicalDbfFileName, out loaded, out fileFound, out parseError);
        }

        private static bool TryLoadTableByFileName(
            string projectDirectory,
            DomainTableDefinition definition,
            string expectedFileName,
            out LoadedTable loaded,
            out bool fileFound,
            out string parseError)
        {
            loaded = null;
            fileFound = false;
            parseError = null;
            string filePath = FindFileCaseInsensitive(projectDirectory, expectedFileName);
            if (filePath == null)
            {
                return false;
            }

            fileFound = true;
            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                parseError = ex.Message;
                return false;
            }

            loaded = new LoadedTable
            {
                Definition = definition,
                FilePath = filePath,
                ActualFileName = Path.GetFileName(filePath),
                Table = table
            };
            return true;
        }

        private static string FindFileCaseInsensitive(string directory, string fileName)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return null;
            }

            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        // ------------------------------------------------------------------
        // Write guards, backup, atomic write, index invalidation
        // ------------------------------------------------------------------

        private ProjectWriteLock AcquireWriteLockOrThrow(string projectName)
        {
            if (SystemProjectClassifier.IsSystemProject(projectName))
            {
                throw new ToolException(
                    ToolErrorCode.SystemProjectReadonly,
                    "Project '" + projectName + "' is a System Project and is read-only.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "system_project" }
                    });
            }

            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "import_io_list requires a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectStudioRunning())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; configuration-table writes are blocked (Studio Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "studio_running" }
                    });
            }

            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; configuration-table writes are blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" }
                    });
            }

            ProjectLockOwnerInfo owner;
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), projectName, out owner);
            if (writeLock == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Project '" + projectName + "' is already being written by another CitechMCP process (write lock held).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "project_write_lock_held" },
                        { "lock_file", owner != null ? owner.LockFilePath : null },
                        { "owner_pid", owner != null && owner.OwnerPid.HasValue ? (object)owner.OwnerPid.Value : null },
                        { "owner_timestamp", owner != null ? owner.OwnerTimestamp : null },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "The per-Project write lock is held by another process; retry after it completes.", "project_name"))
                        }
                    });
            }

            return writeLock;
        }

        private string ResolveLocksDirectory()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.LocksDirectoryOverride))
            {
                return _context.LocksDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "locks");
        }

        private string ResolveBackupsRoot()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.BackupsDirectoryOverride))
            {
                return _context.BackupsDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "backups");
        }

        private string BackupTable(string projectName, LoadedTable loaded, string operationId, string operationTimestamp)
        {
            string backupDirectory = Path.Combine(ResolveBackupsRoot(), projectName.Trim());
            string candidate = SnapshotBackupStore.CopySnapshot(loaded.FilePath, backupDirectory, loaded.ActualFileName, operationId, operationTimestamp);
            SnapshotBackupStore.PruneSource(backupDirectory, loaded.ActualFileName);
            return candidate;
        }

        private static void WriteTableAtomically(LoadedTable loaded, string projectDirectory)
        {
            byte[] bytes = loaded.Table.ToBytes();
            string tempPath = Path.Combine(
                projectDirectory,
                loaded.ActualFileName + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(loaded.FilePath))
                {
                    File.Replace(tempPath, loaded.FilePath, null);
                }
                else
                {
                    File.Move(tempPath, loaded.FilePath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup; the swapped target is durable.
                }
            }
        }

        private static void RestoreTableFromSnapshot(string snapshotPath, string targetPath, string projectDirectory)
        {
            if (string.IsNullOrWhiteSpace(snapshotPath) || !File.Exists(snapshotPath))
            {
                return;
            }

            string tempPath = Path.Combine(
                projectDirectory,
                Path.GetFileName(targetPath) + ".citechmcp-rb-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.Copy(snapshotPath, tempPath, overwrite: true);
                if (File.Exists(targetPath))
                {
                    File.Replace(tempPath, targetPath, null);
                }
                else
                {
                    File.Move(tempPath, targetPath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort rollback temp cleanup.
                }
            }
        }

        private void DeleteStaleIndex(string projectDirectory, string actualFileName)
        {
            if (!Directory.Exists(projectDirectory))
            {
                return;
            }

            string stem = Path.GetFileNameWithoutExtension(actualFileName);
            string expected = stem + ".ndx";
            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetFileName(file), expected, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                }
            }

            ProjectIndexHelper.TryRebuildAfterWrite(_context, projectDirectory, actualFileName);
        }

        private static void ValidateSingleSegmentProjectName(string projectName)
        {
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'project_name' must be a single Project name without path separators.", "project_name"))
                        }
                    }));
            }
        }

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------

        private static Dictionary<string, object> Issue(
            int rowIndex,
            string name,
            string field,
            string dbfField,
            string message)
        {
            Dictionary<string, object> issue = new Dictionary<string, object>
            {
                { "row_index", rowIndex },
                { "name", name },
                { "message", message }
            };
            if (field != null)
            {
                issue["field"] = field;
            }

            if (dbfField != null)
            {
                issue["dbf_field"] = dbfField;
            }

            return issue;
        }

        private static void CollectWidthIssues(
            LoadedTable table,
            Dictionary<string, string> storage,
            RowPlan plan,
            string entity,
            List<object> issues,
            HashSet<string> excludeKeys)
        {
            foreach (KeyValuePair<string, string> entry in storage)
            {
                if (excludeKeys != null && excludeKeys.Contains(entry.Key))
                {
                    continue;
                }

                DbfFieldDefinition field = table.Table.FindField(entry.Key);
                if (field == null)
                {
                    issues.Add(Issue(plan.RowIndex, plan.Name, entity, entry.Key,
                        "DBF field '" + entry.Key + "' does not exist in the live " + table.ActualFileName + " header."));
                    continue;
                }

                try
                {
                    table.Table.EncodeField(field, entry.Value);
                }
                catch (DbfFieldEncodeException ex)
                {
                    Dictionary<string, object> issue = Issue(plan.RowIndex, plan.Name, entity, field.Name, ex.Message);
                    issue["width"] = ex.Width;
                    if (ex.ByteLength >= 0)
                    {
                        issue["byte_length"] = ex.ByteLength;
                    }

                    issues.Add(issue);
                }
            }
        }

        private static bool IsValidType(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            foreach (string valid in ValidTypes)
            {
                if (string.Equals(valid, value.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void AddIfNonEmpty(Dictionary<string, string> storage, string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                storage[key] = value.Trim();
            }
        }

        private static string FirstNonEmpty(string first, string second)
        {
            return !string.IsNullOrWhiteSpace(first) ? first : (second ?? string.Empty);
        }

        private static bool TryGetRaw(IReadOnlyDictionary<string, object> row, string[] aliases, out object value)
        {
            value = null;
            if (row == null)
            {
                return false;
            }

            foreach (string alias in aliases)
            {
                foreach (KeyValuePair<string, object> entry in row)
                {
                    if (string.Equals((entry.Key ?? string.Empty).Trim(), alias, StringComparison.OrdinalIgnoreCase))
                    {
                        value = entry.Value;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryGetRaw(Dictionary<string, object> row, string[] aliases, out object value)
        {
            return TryGetRaw((IReadOnlyDictionary<string, object>)row, aliases, out value);
        }

        private static string GetString(IReadOnlyDictionary<string, object> row, params string[] aliases)
        {
            object value;
            if (!TryGetRaw(row, aliases, out value) || value == null)
            {
                return string.Empty;
            }

            if (value is string)
            {
                return ((string)value).Trim();
            }

            if (value is IDictionary || value is IEnumerable)
            {
                return string.Empty;
            }

            return TopologyToolArguments.Stringify(value).Trim();
        }

        private static bool TryParseBool(object value, out bool result)
        {
            result = false;
            if (value == null)
            {
                return false;
            }

            if (value is bool)
            {
                result = (bool)value;
                return true;
            }

            string text = value as string;
            if (text != null)
            {
                string trimmed = text.Trim().ToLowerInvariant();
                if (trimmed == "true" || trimmed == "1" || trimmed == "yes" || trimmed == "y")
                {
                    result = true;
                    return true;
                }

                if (trimmed == "false" || trimmed == "0" || trimmed == "no" || trimmed == "n")
                {
                    result = false;
                    return true;
                }

                return false;
            }

            if (value is sbyte || value is byte || value is short || value is ushort
                || value is int || value is uint || value is long || value is ulong
                || value is float || value is double || value is decimal)
            {
                result = TopologyToolArguments.Stringify(value) != "0";
                return true;
            }

            // Newtonsoft JValue etc.: stringify then retry as text.
            string stringified = TopologyToolArguments.Stringify(value).Trim();
            if (!string.Equals(stringified, value.ToString(), StringComparison.Ordinal))
            {
                return TryParseBool(stringified, out result);
            }

            return bool.TryParse(stringified, out result);
        }

        private static void AddToMap(Dictionary<string, List<int>> map, string key, int rowIndex)
        {
            List<int> list;
            if (!map.TryGetValue(key, out list))
            {
                list = new List<int>();
                map[key] = list;
            }

            list.Add(rowIndex);
        }

        private static string FieldString(IReadOnlyDictionary<string, object> values, string fieldName)
        {
            object value = null;
            if (values == null || !values.TryGetValue(fieldName, out value))
            {
                if (values != null)
                {
                    foreach (KeyValuePair<string, object> pair in values)
                    {
                        if (string.Equals(pair.Key, fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            value = pair.Value;
                            break;
                        }
                    }
                }
            }

            return TopologyToolArguments.Stringify(value).Trim();
        }

        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            string trimmed = path.Trim();
            while (trimmed.Length > 3
                && (trimmed.EndsWith("\\", StringComparison.Ordinal) || trimmed.EndsWith("/", StringComparison.Ordinal)))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }

            return trimmed;
        }
    }
}
