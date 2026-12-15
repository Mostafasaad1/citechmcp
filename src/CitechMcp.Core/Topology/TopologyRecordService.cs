using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Topology
{
    /// <summary>
    /// Project Engineering service behind the generic Topology tools
    /// (<c>describe_table</c>, <c>list_records</c>, <c>upsert_record</c>,
    /// <c>delete_record</c>), <c>provision_standalone_topology</c>, and
    /// <c>provision_io_device</c>.
    /// Owns the DBF read/write path, identity-key
    /// matching, Topology reference validation, dependent-delete handling,
    /// and the write-guard chain (System Project block, Studio Lockout,
    /// per-Project write lock, full in-memory validation, Snapshot Backup,
    /// atomic same-directory swap, stale .ndx removal).
    ///
    /// Lock-held failures use the frozen <c>validation_failed</c> code: the
    /// V1 enum has no concurrency code, and the details carry
    /// <c>reason="project_write_lock_held"</c> plus best-effort owner
    /// pid/timestamp.
    ///
    /// Snapshot Backup file scheme (grouped later by the backup-lifecycle
    /// ticket): under <c>%LOCALAPPDATA%\CitechMcp\backups\&lt;project&gt;\</c>,
    /// each affected file is copied to
    /// <c>&lt;dbfFileName&gt;.yyyyMMdd-HHmmssfff.&lt;operationId8&gt;.bak</c>
    /// where operationId8 is the first 8 hex characters of the per-call
    /// operation GUID shared by every file of one mutating call (also
    /// returned as <c>operation_id</c> in the tool data).
    /// </summary>
    public sealed class TopologyRecordService
    {
        private const int DefaultListLimit = 500;
        private const int MaxListLimit = 5000;
        private const string KeySeparator = "";

        private readonly ToolContext _context;

        public TopologyRecordService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // describe_table
        // ------------------------------------------------------------------

        public ToolResult DescribeTable(IReadOnlyDictionary<string, object> arguments)
        {
            DomainTableDefinition definition = ParseTable(arguments, topologyOnly: false);
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string projectDirectory = ResolveProjectDirectory(projectName);
            string resolvedProjectName = projectName;

            LoadedTable loaded = LoadTable(projectDirectory, definition);
            List<object> fields = new List<object>();
            foreach (DbfFieldDefinition field in loaded.Table.Fields)
            {
                fields.Add(new Dictionary<string, object>
                {
                    { "name", field.Name },
                    { "width", field.Width },
                    { "type", field.FieldType.ToString() }
                });
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "table", definition.WireName },
                { "dbf_file", loaded.ActualFileName },
                { "project_name", resolvedProjectName },
                { "fields", fields },
                { "record_count", loaded.Table.Records.Count }
            };
            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // list_records
        // ------------------------------------------------------------------

        public ToolResult ListRecords(IReadOnlyDictionary<string, object> arguments)
        {
            DomainTableDefinition definition = ParseTable(arguments, topologyOnly: true);
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            bool includeDeleted = TopologyToolArguments.GetBool(arguments, "include_deleted", false);
            int limit = TopologyToolArguments.GetInt(arguments, "limit", DefaultListLimit);
            int offset = TopologyToolArguments.GetInt(arguments, "offset", 0);
            if (limit < 0 || offset < 0)
            {
                throw TopologyToolArguments.Validation(
                    "Arguments 'limit' and 'offset' must not be negative.",
                    TopologyToolArguments.DetailsWithIssues(
                        new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "project_name", projectName },
                            {
                                "issues", TopologyToolArguments.Issues(
                                    TopologyToolArguments.Issue("Argument 'limit' must not be negative.", "limit"),
                                    TopologyToolArguments.Issue("Argument 'offset' must not be negative.", "offset"))
                            }
                        }));
            }

            if (limit > MaxListLimit)
            {
                limit = MaxListLimit;
            }

            string projectDirectory = ResolveProjectDirectory(projectName);
            LoadedTable loaded = LoadTable(projectDirectory, definition);

            Dictionary<string, object> filter = ReadFilterArgument(arguments);
            Dictionary<string, object> canonicalFilter = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (filter != null)
            {
                List<object> issues = new List<object>();
                foreach (KeyValuePair<string, object> entry in filter)
                {
                    DbfFieldDefinition field = loaded.Table.FindField(entry.Key);
                    if (field == null)
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Unknown filter field '" + entry.Key + "' for table '" + definition.WireName + "'.", entry.Key));
                    }
                    else
                    {
                        canonicalFilter[field.Name] = entry.Value;
                    }
                }

                if (issues.Count > 0)
                {
                    throw TopologyToolArguments.Validation(
                        "Filter contains unknown field(s) for table '" + definition.WireName + "'.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "issues", issues }
                        }));
                }
            }

            List<DbfRecord> visible = new List<DbfRecord>();
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted && !includeDeleted)
                {
                    continue;
                }

                if (!MatchesFilter(record, canonicalFilter))
                {
                    continue;
                }

                visible.Add(record);
            }

            List<object> duplicateKeys = FindDuplicateKeys(definition, visible.Where(r => !r.IsDeleted));
            List<string> warnings = new List<string>();
            if (duplicateKeys.Count > 0)
            {
                warnings.Add("duplicate_key: table '" + definition.WireName + "' contains "
                    + duplicateKeys.Count + " duplicate identity key(s) among the returned rows.");
            }

            visible.Sort(delegate (DbfRecord left, DbfRecord right)
            {
                int byKey = CompareRecordsByKey(definition, left, right);
                return byKey != 0 ? byKey : left.Index.CompareTo(right.Index);
            });

            int totalCount = visible.Count;
            List<DbfRecord> page = visible.Skip(offset).Take(limit).ToList();

            List<object> records = new List<object>();
            foreach (DbfRecord record in page)
            {
                Dictionary<string, object> row = new Dictionary<string, object>();
                foreach (DbfFieldDefinition field in loaded.Table.Fields)
                {
                    object value;
                    row[field.Name] = record.Values.TryGetValue(field.Name, out value) ? value : null;
                }

                if (includeDeleted)
                {
                    row["_deleted"] = record.IsDeleted;
                }

                records.Add(row);
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "table", definition.WireName },
                { "dbf_file", loaded.ActualFileName },
                { "project_name", projectName },
                { "records", records },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "include_deleted", includeDeleted },
                { "duplicate_keys", duplicateKeys }
            };
            return ToolResult.Success(data, warnings);
        }

        // ------------------------------------------------------------------
        // upsert_record
        // ------------------------------------------------------------------

        public ToolResult UpsertRecord(IReadOnlyDictionary<string, object> arguments)
        {
            DomainTableDefinition definition = ParseTable(arguments, topologyOnly: true);
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            Dictionary<string, object> inputRecord = TopologyToolArguments.RequireDictionary(arguments, "record");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string projectDirectory = ResolveProjectDirectory(projectName);
                LoadedTable loaded = LoadTable(projectDirectory, definition);

                // Unknown / duplicated field names.
                List<object> issues = new List<object>();
                Dictionary<string, object> patch = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, DbfFieldDefinition> patchFields = new Dictionary<string, DbfFieldDefinition>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, object> entry in inputRecord)
                {
                    DbfFieldDefinition field = loaded.Table.FindField(entry.Key);
                    if (field == null)
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Unknown field '" + entry.Key + "' for table '" + definition.WireName + "'.", entry.Key));
                        continue;
                    }

                    if (patch.ContainsKey(field.Name))
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Field '" + field.Name + "' was supplied more than once (case-insensitively).", field.Name));
                        continue;
                    }

                    patch[field.Name] = entry.Value;
                    patchFields[field.Name] = field;
                }

                if (issues.Count > 0)
                {
                    throw ValidationWithIssues(definition, loaded, projectName, issues);
                }

                // Full non-empty identity key is required to identify/create the row.
                List<object> keyIssues = new List<object>();
                foreach (string keyField in definition.IdentityKeyFields)
                {
                    object keyValue;
                    if (!patch.TryGetValue(keyField, out keyValue))
                    {
                        keyIssues.Add(TopologyToolArguments.Issue(
                            "Identity key field '" + keyField + "' is required for table '" + definition.WireName + "'.", keyField));
                    }
                    else if (TopologyToolArguments.Stringify(keyValue).Trim().Length == 0)
                    {
                        keyIssues.Add(TopologyToolArguments.Issue(
                            "Identity key field '" + keyField + "' must be non-empty.", keyField));
                    }
                }

                if (keyIssues.Count > 0)
                {
                    throw ValidationWithIssues(definition, loaded, projectName, keyIssues);
                }

                string patchKeyTuple = KeyTupleFromValues(definition, patch);
                List<DbfRecord> matches = loaded.Table.Records
                    .Where(r => !r.IsDeleted && KeyTupleFromValues(definition, r.Values) == patchKeyTuple)
                    .ToList();
                if (matches.Count > 1)
                {
                    throw DuplicateKeyException(definition, loaded, patch, matches);
                }

                DbfRecord existing = matches.Count == 1 ? matches[0] : null;

                // Merged row: existing values kept for omitted fields, explicit
                // empty/null clears, new rows start from blanks.
                Dictionary<string, object> merged = existing != null
                    ? new Dictionary<string, object>(existing.Values)
                    : loaded.Table.DecodeRecord(loaded.Table.CreateBlankRecordBytes());
                foreach (KeyValuePair<string, object> entry in patch)
                {
                    merged[entry.Key] = entry.Value;
                }

                ValidateMergedRow(definition, loaded, merged, projectDirectory);

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(projectName, loaded, operationId, operationTimestamp)
                };

                DbfRecord targetRecord;
                if (existing != null)
                {
                    byte[] raw = (byte[])existing.RawBytes.Clone();
                    foreach (KeyValuePair<string, object> entry in patch)
                    {
                        loaded.Table.ApplyFieldValue(raw, patchFields[entry.Key], entry.Value);
                    }

                    existing.RawBytes = raw;
                    existing.Values = merged;
                    targetRecord = existing;
                }
                else
                {
                    byte[] raw = loaded.Table.CreateBlankRecordBytes();
                    foreach (KeyValuePair<string, object> entry in patch)
                    {
                        loaded.Table.ApplyFieldValue(raw, patchFields[entry.Key], entry.Value);
                    }

                    targetRecord = new DbfRecord(loaded.Table.Records.Count, false, raw, merged);
                    loaded.Table.Records.Add(targetRecord);
                }

                WriteTableAtomically(loaded, projectDirectory);
                DeleteStaleIndex(projectDirectory, loaded.ActualFileName);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "table", definition.WireName },
                    { "dbf_file", loaded.ActualFileName },
                    { "project_name", projectName },
                    { "operation_id", operationId },
                    { "action", existing != null ? "updated" : "created" },
                    { "key", KeyDictionary(definition, merged) },
                    { "record", merged },
                    { "backups", backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // delete_record
        // ------------------------------------------------------------------

        public ToolResult DeleteRecord(IReadOnlyDictionary<string, object> arguments)
        {
            DomainTableDefinition definition = ParseTable(arguments, topologyOnly: true);
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            Dictionary<string, object> inputKey = ReadKeyArgument(arguments, definition);
            bool force = TopologyToolArguments.GetBool(arguments, "force", false);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string projectDirectory = ResolveProjectDirectory(projectName);
                LoadedTable loaded = LoadTable(projectDirectory, definition);
                Dictionary<DomainTable, LoadedTable> loadedByTable = new Dictionary<DomainTable, LoadedTable>
                {
                    { definition.Table, loaded }
                };

                // Normalize and validate the identity-key input.
                List<object> keyIssues = new List<object>();
                Dictionary<string, object> requestedKey = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, object> entry in inputKey)
                {
                    DbfFieldDefinition field = loaded.Table.FindField(entry.Key);
                    if (field == null)
                    {
                        keyIssues.Add(TopologyToolArguments.Issue(
                            "Unknown key field '" + entry.Key + "' for table '" + definition.WireName + "'.", entry.Key));
                    }
                    else
                    {
                        requestedKey[field.Name] = entry.Value;
                    }
                }

                foreach (string keyField in definition.IdentityKeyFields)
                {
                    object value;
                    if (!requestedKey.TryGetValue(keyField, out value))
                    {
                        keyIssues.Add(TopologyToolArguments.Issue(
                            "Identity key field '" + keyField + "' is required for table '" + definition.WireName + "'.", keyField));
                    }
                    else if (TopologyToolArguments.Stringify(value).Trim().Length == 0)
                    {
                        keyIssues.Add(TopologyToolArguments.Issue(
                            "Identity key field '" + keyField + "' must be non-empty.", keyField));
                    }
                }

                if (keyIssues.Count > 0)
                {
                    throw ValidationWithIssues(definition, loaded, projectName, keyIssues);
                }

                string keyTuple = KeyTupleFromValues(definition, requestedKey);
                List<DbfRecord> matches = loaded.Table.Records
                    .Where(r => !r.IsDeleted && KeyTupleFromValues(definition, r.Values) == keyTuple)
                    .ToList();
                if (matches.Count == 0)
                {
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "No live '" + definition.WireName + "' record matches the supplied key.",
                        new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectName },
                            { "key", KeyDictionary(definition, requestedKey) }
                        });
                }

                if (matches.Count > 1)
                {
                    throw DuplicateKeyException(definition, loaded, requestedKey, matches);
                }

                DbfRecord target = matches[0];

                Dictionary<DomainTable, Dictionary<int, DbfRecord>> toDelete = new Dictionary<DomainTable, Dictionary<int, DbfRecord>>();
                List<ManifestEntry> directDependents = new List<ManifestEntry>();
                CollectDeleteClosure(definition, target, projectDirectory, loadedByTable, toDelete, directDependents, isTarget: true);

                if (directDependents.Count > 0 && !force)
                {
                    List<object> dependentData = directDependents.Select(m => (object)m.ToDictionary()).ToList();
                    List<object> cascadeData = BuildManifest(definition, target, toDelete, loadedByTable)
                        .Where(m => !(m.TableEnum == definition.Table && m.RecordIndex == target.Index))
                        .Select(m => (object)m.ToDictionary())
                        .ToList();
                    throw new ToolException(
                        ToolErrorCode.DependentRecordsExist,
                        "Cannot delete '" + definition.WireName + "' record because dependent Topology records exist. Pass force=true to cascade the logical delete.",
                        new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectName },
                            { "key", KeyDictionary(definition, target.Values) },
                            { "dependents", dependentData },
                            { "dependent_count", dependentData.Count },
                            { "cascade_dependents", cascadeData },
                            { "force", false }
                        });
                }

                List<ManifestEntry> manifest = BuildManifest(definition, target, toDelete, loadedByTable);
                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);

                List<LoadedTable> affectedTables = toDelete.Keys
                    .Select(t => loadedByTable[t])
                    .ToList();
                List<string> backups = new List<string>();
                foreach (LoadedTable affected in affectedTables)
                {
                    backups.Add(BackupTable(projectName, affected, operationId, operationTimestamp));
                }

                foreach (KeyValuePair<DomainTable, Dictionary<int, DbfRecord>> pair in toDelete)
                {
                    LoadedTable affected = loadedByTable[pair.Key];
                    foreach (DbfRecord record in pair.Value.Values)
                    {
                        byte[] raw = (byte[])record.RawBytes.Clone();
                        DbfTableFile.SetRecordDeleted(raw, true);
                        record.RawBytes = raw;
                        record.IsDeleted = true;
                    }

                    WriteTableAtomically(affected, projectDirectory);
                    DeleteStaleIndex(projectDirectory, affected.ActualFileName);
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "table", definition.WireName },
                    { "dbf_file", loaded.ActualFileName },
                    { "project_name", projectName },
                    { "operation_id", operationId },
                    { "action", "deleted" },
                    { "force", force },
                    { "key", KeyDictionary(definition, target.Values) },
                    { "deleted", manifest.Select(m => (object)m.ToDictionary()).ToList() },
                    { "deleted_count", manifest.Count },
                    { "backups", backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // provision_standalone_topology (ticket #7)
        //
        // Ensure-semantics batch over the five standalone Topology tables
        // plus the IO Server (SCANNER) table under ONE lock acquisition
        // and ONE operation_id. Ensured
        // (conflict-checked) fields: Cluster NAME; Computer NAME+DNSNAME;
        // role NAME+MODE("Primary")+NETADDR(dns); IO Server
        // NAME(=computer_name)+NETADDR(dns). A live
        // row with the same identity key and matching ensured fields is
        // reused with no write to its table; a missing row is created; a
        // same-key row differing in an ensured field fails the whole batch
        // before any write, listing conflicts per record. Creation-only
        // defaults (never conflict-checked, never patched onto existing
        // rows): CLUSTER = cluster_name on role rows (blank CLUSTER on an
        // existing row, as in the Example fixture, reuses; a non-blank
        // CLUSTER naming a different Cluster conflicts), COMMENT texts
        // from the researched fixtures, and ALLOW_RPC=TRUE on role rows
        // (creation-only: Tab-starter rows ship ALLOW_RPC=FALSE and must
        // reuse, not conflict — see method body). No Board/Port/
        // IO Device rows and no alarm/trend tag configuration are created.
        // The IO Server row is named after the Computer because
        // provision_io_device writes that name into UNITS.SERVER, and the
        // compiler requires every UNITS.SERVER value to exist in the
        // SCANNER (IO servers) table — live ticket #17 Phase P evidence:
        // W1037 "IO server ... is not defined" plus E2100 on the
        // provisioned memory device. Projects without a SCANNER.DBF file
        // skip the ensure (no plan) rather than failing the batch.
        // ------------------------------------------------------------------

        private sealed class StandaloneRecordPlan
        {
            public DomainTableDefinition Definition { get; set; }

            public LoadedTable Loaded { get; set; }

            /// <summary>Overlay applied to a blank record when the row is created (ensured + creation-default fields).</summary>
            public Dictionary<string, object> Target { get; set; }

            /// <summary>Conflict-checked fields for an existing row with the same identity key.</summary>
            public Dictionary<string, object> Ensured { get; set; }

            /// <summary>Full blank-decoded row overlaid with Target; validated before any write.</summary>
            public Dictionary<string, object> CreationRow { get; set; }

            public DbfRecord Existing { get; set; }

            public bool IsRoleServer { get; set; }
        }

        public ToolResult ProvisionStandaloneTopology(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string clusterName = TopologyToolArguments.RequireString(arguments, "cluster_name");
            string computerName = TopologyToolArguments.RequireString(arguments, "computer_name");
            string dnsName = OptionalNameWithDefault(arguments, "dns_name", "localhost");
            string alarmServerName = OptionalNameWithDefault(arguments, "alarm_server_name", "AlarmServer1");
            string trendServerName = OptionalNameWithDefault(arguments, "trend_server_name", "TrendServer1");
            string reportServerName = OptionalNameWithDefault(arguments, "report_server_name", "ReportServer1");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string projectDirectory = ResolveProjectDirectory(projectName);

                LoadedTable clusterTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Cluster));
                LoadedTable computerTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Computer));
                LoadedTable alarmTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.AlarmServer));
                LoadedTable trendTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.TrendServer));
                LoadedTable reportTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.ReportServer));
                LoadedTable scannerTable;
                bool scannerPresent = TryLoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Scanner), out scannerTable);

                List<StandaloneRecordPlan> plans = new List<StandaloneRecordPlan>();
                plans.Add(MakePlan(
                    DomainTableCatalog.Get(DomainTable.Cluster), clusterTable,
                    new Dictionary<string, object>
                    {
                        { "NAME", clusterName },
                        { "COMMENT", string.Empty }
                    },
                    new Dictionary<string, object> { { "NAME", clusterName } },
                    isRoleServer: false));
                plans.Add(MakePlan(
                    DomainTableCatalog.Get(DomainTable.Computer), computerTable,
                    new Dictionary<string, object>
                    {
                        { "NAME", computerName },
                        { "COMMENT", "Stand alone server for running SCADA server processes" },
                        { "DNSNAME", dnsName }
                    },
                    new Dictionary<string, object>
                    {
                        { "NAME", computerName },
                        { "DNSNAME", dnsName }
                    },
                    isRoleServer: false));
                plans.Add(RoleServerPlan(DomainTableCatalog.Get(DomainTable.AlarmServer), alarmTable, alarmServerName, clusterName, dnsName, "Primary Alarm Server"));
                plans.Add(RoleServerPlan(DomainTableCatalog.Get(DomainTable.TrendServer), trendTable, trendServerName, clusterName, dnsName, "Primary Trend Server"));
                plans.Add(RoleServerPlan(DomainTableCatalog.Get(DomainTable.ReportServer), reportTable, reportServerName, clusterName, dnsName, "Primary Report Server"));
                StandaloneRecordPlan scannerPlan = null;
                if (scannerPresent)
                {
                    scannerPlan = ScannerPlan(scannerTable, computerName, clusterName, dnsName);
                    plans.Add(scannerPlan);
                }

                // Full in-memory validation of every planned row (widths /
                // ANSI encoding / types) plus references against current
                // tables PLUS planned rows, before anything is written.
                List<object> overflowIssues = new List<object>();
                List<object> validationIssues = new List<object>();
                foreach (StandaloneRecordPlan plan in plans)
                {
                    CollectEncodeIssues(plan, overflowIssues, validationIssues);
                }

                validationIssues.AddRange(ValidateStandaloneClusterReferences(plans));

                // Ensure/conflict classification against live rows.
                List<object> conflicts = new List<object>();
                List<object> conflictIssues = new List<object>();
                foreach (StandaloneRecordPlan plan in plans)
                {
                    ClassifyStandalonePlan(plan, clusterName, conflicts, conflictIssues);
                }

                if (conflicts.Count > 0 || validationIssues.Count > 0 || conflictIssues.Count > 0)
                {
                    List<object> allIssues = new List<object>();
                    allIssues.AddRange(validationIssues);
                    allIssues.AddRange(conflictIssues);
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", allIssues },
                        { "conflicts", conflicts }
                    };
                    if (overflowIssues.Count > 0)
                    {
                        List<object> withOverflow = new List<object>(overflowIssues);
                        withOverflow.AddRange(allIssues);
                        details["issues"] = withOverflow;
                        throw new ToolException(
                            ToolErrorCode.FieldOverflow,
                            "One or more provisioned values exceed their DBF width in system ANSI encoding; no values were written.",
                            details);
                    }

                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Standalone Topology provisioning failed validation or found conflicting existing records; no values were written.",
                        details);
                }

                if (overflowIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.FieldOverflow,
                        "One or more provisioned values exceed their DBF width in system ANSI encoding; no values were written.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "issues", overflowIssues },
                            { "conflicts", conflicts }
                        });
                }

                // One snapshot set with a single shared operation_id for
                // every written table, then atomic swaps + .ndx removal
                // per written table. Reused tables are never touched.
                List<StandaloneRecordPlan> toCreate = plans.Where(p => p.Existing == null).ToList();
                string operationId = null;
                List<string> backups = new List<string>();
                if (toCreate.Count > 0)
                {
                    operationId = Guid.NewGuid().ToString("N");
                    string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                    List<LoadedTable> affectedTables = new List<LoadedTable>();
                    foreach (StandaloneRecordPlan plan in toCreate)
                    {
                        if (!affectedTables.Contains(plan.Loaded))
                        {
                            affectedTables.Add(plan.Loaded);
                        }
                    }

                    foreach (LoadedTable affected in affectedTables)
                    {
                        backups.Add(BackupTable(projectName, affected, operationId, operationTimestamp));
                    }

                    foreach (StandaloneRecordPlan plan in toCreate)
                    {
                        byte[] raw = plan.Loaded.Table.CreateBlankRecordBytes();
                        foreach (KeyValuePair<string, object> entry in plan.Target)
                        {
                            DbfFieldDefinition field = plan.Loaded.Table.FindField(entry.Key);
                            plan.Loaded.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        plan.Loaded.Table.Records.Add(new DbfRecord(plan.Loaded.Table.Records.Count, false, raw, plan.CreationRow));
                    }

                    foreach (LoadedTable affected in affectedTables)
                    {
                        WriteTableAtomically(affected, projectDirectory);
                        DeleteStaleIndex(projectDirectory, affected.ActualFileName);
                    }
                }

                List<object> created = new List<object>();
                List<object> reused = new List<object>();
                foreach (StandaloneRecordPlan plan in plans)
                {
                    Dictionary<string, object> identifier = new Dictionary<string, object>
                    {
                        { "table", plan.Definition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", KeyDictionary(plan.Definition, plan.Target) }
                    };
                    if (plan.Existing == null)
                    {
                        created.Add(identifier);
                    }
                    else
                    {
                        reused.Add(identifier);
                    }
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "cluster_name", clusterName },
                    { "computer_name", computerName },
                    { "dns_name", dnsName },
                    { "alarm_server_name", alarmServerName },
                    { "trend_server_name", trendServerName },
                    { "report_server_name", reportServerName },
                    { "io_server_name", computerName },
                    {
                        "cluster", new Dictionary<string, object>
                        {
                            { "name", clusterName },
                            { "action", plans[0].Existing == null ? "created" : "reused" }
                        }
                    },
                    {
                        "computer", new Dictionary<string, object>
                        {
                            { "name", computerName },
                            { "dns_name", dnsName },
                            { "action", plans[1].Existing == null ? "created" : "reused" }
                        }
                    },
                    {
                        "io_server", new Dictionary<string, object>
                        {
                            { "name", computerName },
                            { "action", scannerPlan == null ? "absent" : (scannerPlan.Existing == null ? "created" : "reused") }
                        }
                    },
                    { "created", created },
                    { "reused", reused },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // provision_redundant_topology (Issue #80, V4.1 Track 3)
        //
        // Ensure-semantics batch over Cluster / Computer / AlarmServer /
        // TrendServer / ReportServer / Scanner (IO Server) rows, plus
        // optional Primary/Standby IO Device pairs (Board -> Port -> Unit
        // chain per side when the preset or raw names require it), under
        // ONE lock acquisition and ONE operation_id. Servers resolve
        // NETADDR from the referenced Computer's DNSNAME (batch computers
        // win over live rows). Alarm/Trend/Report allow at most one
        // Primary and one Standby per (cluster, role), within the batch
        // and combined with live rows (the same-NAME reuse candidate and
        // blank-CLUSTER live rows are exempt from the combined count).
        // Scanner PORT allocation per NETADDR mirrors ChooseScannerPort:
        // blank (compiler default 2082) when free, else 2279, else the
        // next free port from 2083; an explicit port colliding on the
        // same NETADDR (blank counts as 2082) fails validation. Ensured
        // (conflict-checked) fields are the identity fields plus every
        // caller-specified value; omitted optional values are
        // creation-only defaults (ALLOW_RPC=TRUE, COMMENT="") and never
        // conflict on reuse. A same-key live row with matching ensured
        // fields is reused with no write to its table; a missing row is
        // created; any conflict or validation issue fails the whole
        // batch before a single byte is written.
        // ------------------------------------------------------------------

        private sealed class RedundantRecordPlan
        {
            public DomainTableDefinition Definition { get; set; }

            public LoadedTable Loaded { get; set; }

            public Dictionary<string, object> Target { get; set; }

            public Dictionary<string, object> Ensured { get; set; }

            public Dictionary<string, object> CreationRow { get; set; }

            public DbfRecord Existing { get; set; }

            /// <summary>cluster | computer | server | board | port | io_device</summary>
            public string Category { get; set; }
        }

        private sealed class RedundantClusterSpec
        {
            public string Name;
            public string Comment;
        }

        private sealed class RedundantComputerSpec
        {
            public string Name;
            public string DnsName;
            public string Comment;
        }

        private sealed class RedundantServerSpec
        {
            public string Role;
            public string Cluster;
            public string Name;
            public string ComputerName;
            public string Mode;
            public int? Port;
            public bool? AllowRpc;
            public string Comment;
        }

        private sealed class RedundantPairSpec
        {
            public string Name;
            public string PresetName;
            public string PrimaryComputer;
            public string PrimaryBoard;
            public string PrimaryPort;
            public string StandbyComputer;
            public string StandbyBoard;
            public string StandbyPort;
            public int? Number;
            public Dictionary<string, object> PrimaryUnitOverrides;
            public Dictionary<string, object> StandbyUnitOverrides;
            public Dictionary<string, object> PrimaryBoardOverrides;
            public Dictionary<string, object> StandbyBoardOverrides;
            public Dictionary<string, object> PrimaryPortOverrides;
            public Dictionary<string, object> StandbyPortOverrides;
        }

        public ToolResult ProvisionRedundantTopology(IReadOnlyDictionary<string, object> arguments)
        {
            List<object> argumentIssues = new List<object>();
            string projectName = ReadRequiredName(arguments, "project_name", argumentIssues);
            if (projectName != null)
            {
                try
                {
                    ValidateSingleSegmentProjectName(projectName);
                }
                catch (ToolException)
                {
                    throw;
                }
            }

            List<RedundantClusterSpec> clusterSpecs = ParseRedundantClusters(arguments, argumentIssues);
            List<RedundantComputerSpec> computerSpecs = ParseRedundantComputers(arguments, argumentIssues);
            List<RedundantServerSpec> serverSpecs = ParseRedundantServers(arguments, argumentIssues);
            List<RedundantPairSpec> pairSpecs = ParseRedundantPairs(arguments, argumentIssues);

            if (projectName == null || argumentIssues.Count > 0)
            {
                Dictionary<string, object> details = new Dictionary<string, object>
                {
                    { "issues", argumentIssues }
                };
                if (projectName != null)
                {
                    details["project_name"] = projectName;
                }

                throw TopologyToolArguments.Validation(
                    "provision_redundant_topology requires project_name plus non-empty clusters[], computers[], "
                    + "and servers[] (each entry a validated object); no values were written.",
                    details);
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string projectDirectory = ResolveProjectDirectory(projectName);
                LoadedTable clusterTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Cluster));
                LoadedTable computerTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Computer));
                LoadedTable alarmTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.AlarmServer));
                LoadedTable trendTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.TrendServer));
                LoadedTable reportTable = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.ReportServer));
                LoadedTable scannerTable;
                bool scannerPresent = TryLoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Scanner), out scannerTable);
                LoadedTable ioLoaded = null;
                LoadedTable boardLoaded = null;
                LoadedTable portLoaded = null;
                bool boardsPresent = false;
                bool portsPresent = false;
                if (pairSpecs.Count > 0)
                {
                    ioLoaded = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.IoDevice));
                    boardsPresent = TryLoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Board), out boardLoaded);
                    portsPresent = TryLoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Port), out portLoaded);
                }

                List<object> validationIssues = new List<object>();
                List<object> overflowIssues = new List<object>();
                List<RedundantRecordPlan> plans = new List<RedundantRecordPlan>();

                // Canonical cluster names (batch casing wins over live) and
                // Computer DNSNAME resolution (batch wins over live).
                DomainTableDefinition clusterDefinition = DomainTableCatalog.Get(DomainTable.Cluster);
                Dictionary<string, string> canonicalClusters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (DbfRecord record in clusterTable.Table.Records)
                {
                    if (!record.IsDeleted)
                    {
                        string liveName = FieldString(record.Values, "NAME");
                        if (liveName.Length > 0 && !canonicalClusters.ContainsKey(liveName))
                        {
                            canonicalClusters[liveName] = liveName;
                        }
                    }
                }

                foreach (RedundantClusterSpec spec in clusterSpecs)
                {
                    canonicalClusters[spec.Name] = spec.Name;
                }

                DomainTableDefinition computerDefinition = DomainTableCatalog.Get(DomainTable.Computer);
                Dictionary<string, string> computerDns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (DbfRecord record in computerTable.Table.Records)
                {
                    if (!record.IsDeleted)
                    {
                        string liveName = FieldString(record.Values, "NAME");
                        if (liveName.Length > 0 && !computerDns.ContainsKey(liveName))
                        {
                            computerDns[liveName] = FieldString(record.Values, "DNSNAME");
                        }
                    }
                }

                foreach (RedundantComputerSpec spec in computerSpecs)
                {
                    computerDns[spec.Name] = spec.DnsName;
                }

                // Cluster + Computer plans.
                List<RedundantRecordPlan> clusterPlans = new List<RedundantRecordPlan>();
                foreach (RedundantClusterSpec spec in clusterSpecs)
                {
                    Dictionary<string, object> target = new Dictionary<string, object>
                    {
                        { "NAME", spec.Name },
                        { "COMMENT", spec.Comment ?? string.Empty }
                    };
                    Dictionary<string, object> ensured = new Dictionary<string, object> { { "NAME", spec.Name } };
                    if (spec.Comment != null)
                    {
                        ensured["COMMENT"] = spec.Comment;
                    }

                    RedundantRecordPlan plan = MakeRedundantPlan(
                        clusterDefinition, clusterTable, target, ensured, "cluster");
                    clusterPlans.Add(plan);
                    plans.Add(plan);
                }

                List<RedundantRecordPlan> computerPlans = new List<RedundantRecordPlan>();
                foreach (RedundantComputerSpec spec in computerSpecs)
                {
                    Dictionary<string, object> target = new Dictionary<string, object>
                    {
                        { "NAME", spec.Name },
                        { "DNSNAME", spec.DnsName },
                        { "COMMENT", spec.Comment ?? string.Empty }
                    };
                    Dictionary<string, object> ensured = new Dictionary<string, object>
                    {
                        { "NAME", spec.Name },
                        { "DNSNAME", spec.DnsName }
                    };
                    if (spec.Comment != null)
                    {
                        ensured["COMMENT"] = spec.Comment;
                    }

                    RedundantRecordPlan plan = MakeRedundantPlan(
                        computerDefinition, computerTable, target, ensured, "computer");
                    computerPlans.Add(plan);
                    plans.Add(plan);
                }

                // Server plans (with NETADDR resolution + scanner ports).
                HashSet<string> scannerUsedPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (scannerPresent)
                {
                    foreach (DbfRecord record in scannerTable.Table.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        string livePort = FieldString(record.Values, "PORT");
                        scannerUsedPorts.Add(FieldString(record.Values, "NETADDR") + "" + (livePort.Length == 0 ? "2082" : livePort));
                    }
                }

                List<RedundantRecordPlan> serverPlans = new List<RedundantRecordPlan>();
                List<RedundantServerSpec> validServerSpecs = new List<RedundantServerSpec>();
                List<string> validServerClusters = new List<string>();
                foreach (RedundantServerSpec spec in serverSpecs)
                {
                    DomainTableDefinition definition;
                    LoadedTable loaded;
                    switch (spec.Role)
                    {
                        case "alarm":
                            definition = DomainTableCatalog.Get(DomainTable.AlarmServer);
                            loaded = alarmTable;
                            break;
                        case "trend":
                            definition = DomainTableCatalog.Get(DomainTable.TrendServer);
                            loaded = trendTable;
                            break;
                        case "report":
                            definition = DomainTableCatalog.Get(DomainTable.ReportServer);
                            loaded = reportTable;
                            break;
                        default:
                            definition = DomainTableCatalog.Get(DomainTable.Scanner);
                            loaded = scannerTable;
                            break;
                    }

                    string canonicalCluster;
                    bool clusterOk = canonicalClusters.TryGetValue(spec.Cluster, out canonicalCluster);
                    if (!clusterOk)
                    {
                        validationIssues.Add(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", definition.CanonicalDbfFileName },
                            { "field", "cluster" },
                            { "message", "Server '" + spec.Name + "' references Cluster '" + spec.Cluster
                                + "', which exists neither in clusters[] nor in live CLUSTER.DBF." }
                        });
                        continue;
                    }

                    string dnsName;
                    bool computerOk = computerDns.TryGetValue(spec.ComputerName, out dnsName);
                    if (!computerOk)
                    {
                        validationIssues.Add(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", definition.CanonicalDbfFileName },
                            { "field", "computer_name" },
                            { "message", "Server '" + spec.Name + "' references Computer '" + spec.ComputerName
                                + "', which exists neither in computers[] nor in live COMPUTER.DBF." }
                        });
                        continue;
                    }

                    if (spec.Role == "io" && !scannerPresent)
                    {
                        validationIssues.Add(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", definition.CanonicalDbfFileName },
                            { "field", "role" },
                            { "message", "Server '" + spec.Name + "' is an IO Server (role \"io\") but SCANNER.DBF was not found in the Project." }
                        });
                        continue;
                    }

                    bool isIo = spec.Role == "io";
                    Dictionary<string, object> target = new Dictionary<string, object>();
                    Dictionary<string, object> ensured = new Dictionary<string, object>();
                    target["NAME"] = spec.Name;
                    ensured["NAME"] = spec.Name;
                    target["CLUSTER"] = canonicalCluster;
                    target["NETADDR"] = dnsName;
                    ensured["NETADDR"] = dnsName;
                    target["COMMENT"] = spec.Comment ?? string.Empty;
                    if (spec.Comment != null)
                    {
                        ensured["COMMENT"] = spec.Comment;
                    }

                    target["ALLOW_RPC"] = spec.AllowRpc.HasValue ? (spec.AllowRpc.Value ? "TRUE" : "FALSE") : "TRUE";
                    if (spec.AllowRpc.HasValue)
                    {
                        ensured["ALLOW_RPC"] = target["ALLOW_RPC"];
                    }

                    if (!isIo)
                    {
                        target["MODE"] = spec.Mode;
                        ensured["MODE"] = spec.Mode;
                    }

                    if (isIo)
                    {
                        List<DbfRecord> liveMatches = FindLiveMatches(definition, loaded, target);
                        DbfRecord existingSingle = liveMatches.Count == 1 ? liveMatches[0] : null;
                        if (spec.Port.HasValue)
                        {
                            string candidate = spec.Port.Value.ToString(CultureInfo.InvariantCulture);
                            string existingEff = existingSingle != null ? EffectiveScannerPort(FieldString(existingSingle.Values, "PORT")) : null;
                            bool isReusePort = existingEff != null && string.Equals(existingEff, candidate, StringComparison.OrdinalIgnoreCase);
                            string usedKey = dnsName + "" + candidate;
                            if (!isReusePort && scannerUsedPorts.Contains(usedKey))
                            {
                                validationIssues.Add(new Dictionary<string, object>
                                {
                                    { "table", definition.WireName },
                                    { "dbf_file", loaded.ActualFileName },
                                    { "field", "port" },
                                    { "message", "IO Server '" + spec.Name + "' explicit port " + candidate
                                        + " collides with an existing IO Server on NETADDR '" + dnsName + "'." }
                                });
                                continue;
                            }

                            scannerUsedPorts.Add(usedKey);
                            target["PORT"] = candidate;
                            ensured["PORT"] = candidate;
                        }
                        else if (existingSingle == null && liveMatches.Count == 0)
                        {
                            string allocated = AllocateScannerPort(scannerUsedPorts, dnsName);
                            target["PORT"] = allocated;
                        }
                    }
                    else if (spec.Port.HasValue)
                    {
                        string portText = spec.Port.Value.ToString(CultureInfo.InvariantCulture);
                        target["PORT"] = portText;
                        ensured["PORT"] = portText;
                    }

                    RedundantRecordPlan plan = MakeRedundantPlan(definition, loaded, target, ensured, "server");
                    serverPlans.Add(plan);
                    plans.Add(plan);
                    validServerSpecs.Add(spec);
                    validServerClusters.Add(canonicalCluster);
                }

                ValidateRedundantServerUniqueness(validServerSpecs, validServerClusters, alarmTable, trendTable, reportTable, validationIssues);

                // IO Device pairs.
                List<RedundantRecordPlan> pairUnitPlans = new List<RedundantRecordPlan>();
                List<string> pairWarnings = new List<string>();
                List<Dictionary<string, object>> pairSummaries = PlanRedundantPairs(
                    pairSpecs, computerDns, scannerPresent, scannerTable, serverPlans,
                    ioLoaded, boardLoaded, boardsPresent, portLoaded, portsPresent,
                    plans, pairUnitPlans, validationIssues, pairWarnings);

                // Encode validation for every planned row before any write.
                foreach (RedundantRecordPlan plan in plans)
                {
                    CollectEncodeIssues(plan.Definition, plan.Loaded, plan.CreationRow, overflowIssues, validationIssues);
                }

                // Ensure/conflict classification against live rows.
                List<object> conflicts = new List<object>();
                List<object> conflictIssues = new List<object>();
                foreach (RedundantRecordPlan plan in plans)
                {
                    ClassifyRedundantPlan(plan, conflicts, conflictIssues);
                }

                FinalizeRedundantPairSummaries(pairSummaries);

                if (conflicts.Count > 0 || validationIssues.Count > 0 || conflictIssues.Count > 0)
                {
                    List<object> allIssues = new List<object>();
                    allIssues.AddRange(validationIssues);
                    allIssues.AddRange(conflictIssues);
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", allIssues },
                        { "conflicts", conflicts }
                    };
                    if (overflowIssues.Count > 0)
                    {
                        List<object> withOverflow = new List<object>(overflowIssues);
                        withOverflow.AddRange(allIssues);
                        details["issues"] = withOverflow;
                        throw new ToolException(
                            ToolErrorCode.FieldOverflow,
                            "One or more provisioned values exceed their DBF width in system ANSI encoding; no values were written.",
                            details);
                    }

                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Redundant Topology provisioning failed validation or found conflicting existing records; no values were written.",
                        details);
                }

                if (overflowIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.FieldOverflow,
                        "One or more provisioned values exceed their DBF width in system ANSI encoding; no values were written.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "issues", overflowIssues },
                            { "conflicts", conflicts }
                        });
                }

                // One snapshot set with a single shared operation_id for
                // every written table, then atomic swaps + .ndx removal
                // per written table. Reused tables are never touched.
                List<RedundantRecordPlan> toCreate = plans.Where(p => p.Existing == null).ToList();
                string operationId = null;
                List<string> backups = new List<string>();
                if (toCreate.Count > 0)
                {
                    operationId = Guid.NewGuid().ToString("N");
                    string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                    List<LoadedTable> affectedTables = new List<LoadedTable>();
                    foreach (RedundantRecordPlan plan in toCreate)
                    {
                        if (!affectedTables.Contains(plan.Loaded))
                        {
                            affectedTables.Add(plan.Loaded);
                        }
                    }

                    foreach (LoadedTable affected in affectedTables)
                    {
                        backups.Add(BackupTable(projectName, affected, operationId, operationTimestamp));
                    }

                    foreach (RedundantRecordPlan plan in toCreate)
                    {
                        byte[] raw = plan.Loaded.Table.CreateBlankRecordBytes();
                        foreach (KeyValuePair<string, object> entry in plan.Target)
                        {
                            DbfFieldDefinition field = plan.Loaded.Table.FindField(entry.Key);
                            if (field != null)
                            {
                                plan.Loaded.Table.ApplyFieldValue(raw, field, entry.Value);
                            }
                        }

                        plan.Loaded.Table.Records.Add(new DbfRecord(plan.Loaded.Table.Records.Count, false, raw, plan.CreationRow));
                    }

                    foreach (LoadedTable affected in affectedTables)
                    {
                        WriteTableAtomically(affected, projectDirectory);
                        DeleteStaleIndex(projectDirectory, affected.ActualFileName);
                    }
                }

                List<object> clusterSummaries = new List<object>();
                for (int i = 0; i < clusterSpecs.Count; i++)
                {
                    clusterSummaries.Add(new Dictionary<string, object>
                    {
                        { "name", clusterSpecs[i].Name },
                        { "action", clusterPlans[i].Existing == null ? "created" : "reused" }
                    });
                }

                List<object> computerSummaries = new List<object>();
                for (int i = 0; i < computerSpecs.Count; i++)
                {
                    computerSummaries.Add(new Dictionary<string, object>
                    {
                        { "name", computerSpecs[i].Name },
                        { "dns_name", computerSpecs[i].DnsName },
                        { "action", computerPlans[i].Existing == null ? "created" : "reused" }
                    });
                }

                List<object> serverSummaries = new List<object>();
                for (int i = 0; i < validServerSpecs.Count; i++)
                {
                    RedundantServerSpec spec = validServerSpecs[i];
                    RedundantRecordPlan plan = serverPlans[i];
                    string dnsName;
                    computerDns.TryGetValue(spec.ComputerName, out dnsName);
                    string portText;
                    if (plan.Existing != null && !spec.Port.HasValue && spec.Role == "io")
                    {
                        portText = FieldString(plan.Existing.Values, "PORT");
                    }
                    else
                    {
                        portText = FieldString(plan.Target, "PORT");
                    }

                    serverSummaries.Add(new Dictionary<string, object>
                    {
                        { "role", spec.Role },
                        { "name", spec.Name },
                        { "cluster", validServerClusters[i] },
                        { "computer_name", spec.ComputerName },
                        { "mode", spec.Mode },
                        { "netaddr", dnsName ?? string.Empty },
                        { "port", portText },
                        { "action", plan.Existing == null ? "created" : "reused" }
                    });
                }

                int createdCount = plans.Count(p => p.Existing == null);
                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() },
                    { "clusters", clusterSummaries },
                    { "computers", computerSummaries },
                    { "servers", serverSummaries },
                    { "io_device_pairs", pairSummaries.Cast<object>().ToList() },
                    { "created_count", createdCount },
                    { "reused_count", plans.Count - createdCount },
                    { "warnings", pairWarnings.Cast<object>().ToList() }
                };
                return ToolResult.Success(data, pairWarnings);
            }
        }

        private static RedundantRecordPlan MakeRedundantPlan(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> target,
            Dictionary<string, object> ensured,
            string category)
        {
            Dictionary<string, object> creationRow = loaded.Table.DecodeRecord(loaded.Table.CreateBlankRecordBytes());
            foreach (KeyValuePair<string, object> entry in target)
            {
                DbfFieldDefinition field = loaded.Table.FindField(entry.Key);
                creationRow[field != null ? field.Name : entry.Key] = entry.Value;
            }

            return new RedundantRecordPlan
            {
                Definition = definition,
                Loaded = loaded,
                Target = target,
                Ensured = ensured,
                CreationRow = creationRow,
                Existing = null,
                Category = category
            };
        }

        private static string EffectiveScannerPort(string portText)
        {
            string trimmed = (portText ?? string.Empty).Trim();
            return trimmed.Length == 0 ? "2082" : trimmed;
        }

        private static string AllocateScannerPort(HashSet<string> usedPorts, string dnsName)
        {
            Func<string, bool> isFree = candidate =>
                !usedPorts.Contains(dnsName + "" + EffectiveScannerPort(candidate));
            string chosen;
            if (isFree(string.Empty))
            {
                chosen = string.Empty;
            }
            else if (isFree("2279"))
            {
                chosen = "2279";
            }
            else
            {
                chosen = "2279";
                for (int portNumber = 2083; portNumber < 10000; portNumber++)
                {
                    string candidate = portNumber.ToString(CultureInfo.InvariantCulture);
                    if (isFree(candidate))
                    {
                        chosen = candidate;
                        break;
                    }
                }
            }

            usedPorts.Add(dnsName + "" + EffectiveScannerPort(chosen));
            return chosen;
        }

        private void ValidateRedundantServerUniqueness(
            List<RedundantServerSpec> specs,
            List<string> canonicalClusters,
            LoadedTable alarmTable,
            LoadedTable trendTable,
            LoadedTable reportTable,
            List<object> validationIssues)
        {
            // Within-batch: at most one Primary and one Standby per
            // (cluster, role) for Alarm/Trend/Report.
            Dictionary<string, RedundantServerSpec> seen = new Dictionary<string, RedundantServerSpec>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < specs.Count; i++)
            {
                RedundantServerSpec spec = specs[i];
                if (spec.Role == "io")
                {
                    continue;
                }

                string groupKey = spec.Role + "" + canonicalClusters[i] + "" + spec.Mode;
                if (seen.ContainsKey(groupKey))
                {
                    validationIssues.Add(new Dictionary<string, object>
                    {
                        { "field", "mode" },
                        {
                            "message", "Redundant Topology allows at most one " + spec.Mode + " server per (cluster, role): '"
                                + spec.Name + "' would be a second " + spec.Mode + " " + spec.Role + " server in Cluster '"
                                + canonicalClusters[i] + "' (already planned: '" + seen[groupKey].Name + "')."
                        }
                    });
                }
                else
                {
                    seen[groupKey] = spec;
                }
            }

            // Combined with live rows: a different-NAME live row with a
            // non-blank CLUSTER equal to the spec cluster and the same
            // normalized MODE blocks the plan. The same-NAME reuse
            // candidate and blank-CLUSTER live rows are exempt.
            for (int i = 0; i < specs.Count; i++)
            {
                RedundantServerSpec spec = specs[i];
                if (spec.Role == "io")
                {
                    continue;
                }

                LoadedTable loaded = spec.Role == "alarm" ? alarmTable : (spec.Role == "trend" ? trendTable : reportTable);
                DomainTableDefinition definition = loaded.Definition;
                foreach (DbfRecord record in loaded.Table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string liveName = FieldString(record.Values, "NAME");
                    if (string.Equals(liveName, spec.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string liveCluster = FieldString(record.Values, "CLUSTER");
                    if (liveCluster.Length == 0 || !string.Equals(liveCluster, canonicalClusters[i], StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string liveMode = FieldString(record.Values, "MODE");
                    if (liveMode.Length == 0)
                    {
                        liveMode = "Primary";
                    }

                    if (string.Equals(liveMode, spec.Mode, StringComparison.OrdinalIgnoreCase))
                    {
                        validationIssues.Add(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "field", "mode" },
                            { "message", "Server '" + spec.Name + "' would be a second " + spec.Mode + " " + spec.Role
                                + " server in Cluster '" + canonicalClusters[i] + "': live server '" + liveName
                                + "' already holds that role in the Cluster." }
                        });
                        break;
                    }
                }
            }
        }

        private void ClassifyRedundantPlan(
            RedundantRecordPlan plan,
            List<object> conflicts,
            List<object> conflictIssues)
        {
            List<DbfRecord> matches = FindLiveMatches(plan.Definition, plan.Loaded, plan.Target);
            if (matches.Count > 1)
            {
                Dictionary<string, object> duplicateEntry = new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", KeyDictionary(plan.Definition, plan.Target) },
                    { "fields", new List<object>() },
                    { "duplicate_count", matches.Count },
                    { "record_indexes", matches.Select(r => (object)r.Index).ToList() },
                    { "message", "Table '" + plan.Definition.WireName + "' already contains duplicate live records for this identity key; provisioning is ambiguous and was refused." }
                };
                conflicts.Add(duplicateEntry);
                conflictIssues.Add(new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", duplicateEntry["key"] },
                    { "field", plan.Definition.IdentityKeyFields[0] },
                    { "message", (string)duplicateEntry["message"] }
                });
                plan.Existing = matches[0];
                return;
            }

            plan.Existing = matches.Count == 1 ? matches[0] : null;
            if (plan.Existing == null)
            {
                return;
            }

            List<object> fieldConflicts = new List<object>();
            foreach (KeyValuePair<string, object> ensured in plan.Ensured)
            {
                string actual = FieldString(plan.Existing.Values, ensured.Key);
                string expected = TopologyToolArguments.Stringify(ensured.Value).Trim();
                bool equal;
                if (plan.Definition.Table == DomainTable.Scanner
                    && string.Equals(ensured.Key, "PORT", StringComparison.OrdinalIgnoreCase))
                {
                    equal = string.Equals(EffectiveScannerPort(actual), EffectiveScannerPort(expected), StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    equal = ValuesEqual(actual, expected);
                }

                if (!equal)
                {
                    fieldConflicts.Add(new Dictionary<string, object>
                    {
                        { "field", ensured.Key },
                        { "expected", expected },
                        { "actual", actual },
                        {
                            "message", "Field '" + ensured.Key + "' on '" + plan.Definition.WireName + "' record '"
                                + FieldString(plan.Target, "NAME") + "' is '" + actual
                                + "' but redundant provisioning requires '" + expected + "'."
                        }
                    });
                }
            }

            if (plan.Category == "server")
            {
                // Creation assigns CLUSTER. An existing blank CLUSTER
                // carries no contrary assignment and reuses unchanged; a
                // non-blank CLUSTER naming another Cluster conflicts.
                string actualCluster = FieldString(plan.Existing.Values, "CLUSTER");
                string expectedCluster = FieldString(plan.Target, "CLUSTER");
                if (actualCluster.Length > 0 && expectedCluster.Length > 0
                    && !ValuesEqual(actualCluster, expectedCluster))
                {
                    fieldConflicts.Add(new Dictionary<string, object>
                    {
                        { "field", "CLUSTER" },
                        { "expected", expectedCluster },
                        { "actual", actualCluster },
                        {
                            "message", "Field 'CLUSTER' on '" + plan.Definition.WireName + "' record '"
                                + FieldString(plan.Target, "NAME") + "' is '" + actualCluster
                                + "' but redundant provisioning requires '" + expectedCluster + "'."
                        }
                    });
                }
            }

            if (fieldConflicts.Count > 0)
            {
                Dictionary<string, object> key = KeyDictionary(plan.Definition, plan.Existing.Values);
                conflicts.Add(new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", key },
                    { "fields", fieldConflicts },
                    { "message", "Existing '" + plan.Definition.WireName + "' record differs from the redundant Topology provisioning values; the whole batch was refused." }
                });
                foreach (Dictionary<string, object> fieldConflict in fieldConflicts.Cast<Dictionary<string, object>>())
                {
                    conflictIssues.Add(new Dictionary<string, object>
                    {
                        { "table", plan.Definition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", key },
                        { "field", fieldConflict["field"] },
                        { "message", (string)fieldConflict["message"] }
                    });
                }
            }
        }

        private List<Dictionary<string, object>> PlanRedundantPairs(
            List<RedundantPairSpec> pairSpecs,
            Dictionary<string, string> computerDns,
            bool scannerPresent,
            LoadedTable scannerTable,
            List<RedundantRecordPlan> serverPlans,
            LoadedTable ioLoaded,
            LoadedTable boardLoaded,
            bool boardsPresent,
            LoadedTable portLoaded,
            bool portsPresent,
            List<RedundantRecordPlan> plans,
            List<RedundantRecordPlan> pairUnitPlans,
            List<object> validationIssues,
            List<string> pairWarnings)
        {
            List<Dictionary<string, object>> summaries = new List<Dictionary<string, object>>();
            List<string> plannedTcpIpBoards = new List<string>();
            if (pairSpecs.Count == 0)
            {
                return summaries;
            }

            DomainTableDefinition boardDefinition = DomainTableCatalog.Get(DomainTable.Board);
            DomainTableDefinition portDefinition = DomainTableCatalog.Get(DomainTable.Port);
            DomainTableDefinition ioDefinition = DomainTableCatalog.Get(DomainTable.IoDevice);

            // NETADDRs that will have an IO Server row post-batch.
            HashSet<string> scannerNetaddrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (scannerPresent)
            {
                foreach (DbfRecord record in scannerTable.Table.Records)
                {
                    if (!record.IsDeleted)
                    {
                        scannerNetaddrs.Add(FieldString(record.Values, "NETADDR"));
                    }
                }
            }

            foreach (RedundantRecordPlan plan in serverPlans)
            {
                if (plan.Definition.Table == DomainTable.Scanner)
                {
                    scannerNetaddrs.Add(FieldString(plan.Target, "NETADDR"));
                }
            }

            Dictionary<string, RedundantRecordPlan> chainPlansByKey =
                new Dictionary<string, RedundantRecordPlan>(StringComparer.OrdinalIgnoreCase);
            HashSet<int> allocatedPairNumbers = new HashSet<int>();
            int nextNumber = NextUnitNumber(ioLoaded);

            foreach (RedundantPairSpec pair in pairSpecs)
            {
                IoDevicePresetDefinition preset = null;
                bool presetKnown = pair.PresetName == null
                    || IoDevicePresetCatalog.TryGet(pair.PresetName, out preset);
                if (!presetKnown)
                {
                    continue;
                }

                bool isRaw = preset == null;
                string presetLabel = preset != null ? preset.Name : "raw";
                bool chain = false;
                bool pairValid = true;

                if (preset != null && preset.RequiresBoardPortChain)
                {
                    chain = true;
                    if (pair.PrimaryBoard == null)
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "primary_board",
                            "Preset '" + preset.Name + "' requires primary_board for IO Device pair '" + pair.Name + "'."));
                        pairValid = false;
                    }

                    if (pair.PrimaryPort == null)
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "primary_port",
                            "Preset '" + preset.Name + "' requires primary_port for IO Device pair '" + pair.Name + "'."));
                        pairValid = false;
                    }
                }
                else if (preset != null)
                {
                    if (pair.PrimaryBoard != null)
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "primary_board",
                            "Preset '" + preset.Name + "' is boardless; primary_board must not be supplied for IO Device pair '" + pair.Name + "'."));
                        pairValid = false;
                    }

                    if (pair.PrimaryPort != null)
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "primary_port",
                            "Preset '" + preset.Name + "' is portless; primary_port must not be supplied for IO Device pair '" + pair.Name + "'."));
                        pairValid = false;
                    }

                    if (pair.PrimaryBoardOverrides != null && pair.PrimaryBoardOverrides.Count > 0)
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "primary_board_overrides",
                            "Preset '" + preset.Name + "' is boardless; primary_board_overrides must not be supplied for IO Device pair '" + pair.Name + "'."));
                        pairValid = false;
                    }

                    if (pair.PrimaryPortOverrides != null && pair.PrimaryPortOverrides.Count > 0)
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "primary_port_overrides",
                            "Preset '" + preset.Name + "' is portless; primary_port_overrides must not be supplied for IO Device pair '" + pair.Name + "'."));
                        pairValid = false;
                    }
                }
                else
                {
                    if ((pair.PrimaryBoard == null) != (pair.PrimaryPort == null))
                    {
                        string missing = pair.PrimaryBoard == null ? "primary_board" : "primary_port";
                        validationIssues.Add(PairIssue(ioDefinition, pair, missing,
                            "Raw IO Device pair '" + pair.Name + "' requires both primary_board and primary_port (chain) or neither (unit-only); '" + missing + "' is missing."));
                        pairValid = false;
                    }

                    chain = pair.PrimaryBoard != null && pair.PrimaryPort != null;
                    if (!chain)
                    {
                        if ((pair.PrimaryBoardOverrides != null && pair.PrimaryBoardOverrides.Count > 0)
                            || (pair.PrimaryPortOverrides != null && pair.PrimaryPortOverrides.Count > 0)
                            || (pair.StandbyBoardOverrides != null && pair.StandbyBoardOverrides.Count > 0)
                            || (pair.StandbyPortOverrides != null && pair.StandbyPortOverrides.Count > 0))
                        {
                            validationIssues.Add(PairIssue(ioDefinition, pair, "primary_board_overrides",
                                "Raw unit-only IO Device pair '" + pair.Name + "' must not supply board/port overrides; supply primary_board and primary_port for a chain pair."));
                            pairValid = false;
                        }
                    }
                }

                bool hasStandby = pair.StandbyComputer != null;
                if (!hasStandby && (pair.StandbyBoard != null || pair.StandbyPort != null
                    || (pair.StandbyUnitOverrides != null && pair.StandbyUnitOverrides.Count > 0)
                    || (pair.StandbyBoardOverrides != null && pair.StandbyBoardOverrides.Count > 0)
                    || (pair.StandbyPortOverrides != null && pair.StandbyPortOverrides.Count > 0)))
                {
                    validationIssues.Add(PairIssue(ioDefinition, pair, "standby_computer",
                        "IO Device pair '" + pair.Name + "' supplies standby_* fields without standby_computer."));
                    pairValid = false;
                }

                if (hasStandby && string.Equals(pair.PrimaryComputer, pair.StandbyComputer, StringComparison.OrdinalIgnoreCase))
                {
                    validationIssues.Add(PairIssue(ioDefinition, pair, "standby_computer",
                        "IO Device pair '" + pair.Name + "' primary_computer and standby_computer must be distinct Computers."));
                    pairValid = false;
                    hasStandby = false;
                }

                if (!chain && hasStandby && (pair.StandbyBoard != null || pair.StandbyPort != null))
                {
                    validationIssues.Add(PairIssue(ioDefinition, pair, "standby_board",
                        "IO Device pair '" + pair.Name + "' is not a Board/Port chain; standby_board/standby_port must not be supplied."));
                    pairValid = false;
                }

                string standbyBoard = pair.StandbyBoard ?? pair.PrimaryBoard;
                string standbyPort = pair.StandbyPort ?? pair.PrimaryPort;

                string primaryDns;
                if (!computerDns.TryGetValue(pair.PrimaryComputer, out primaryDns))
                {
                    validationIssues.Add(PairIssue(ioDefinition, pair, "primary_computer",
                        "IO Device pair '" + pair.Name + "' primary_computer '" + pair.PrimaryComputer
                        + "' exists neither in computers[] nor in live COMPUTER.DBF."));
                    pairValid = false;
                }

                string standbyDns = null;
                if (hasStandby && !computerDns.TryGetValue(pair.StandbyComputer, out standbyDns))
                {
                    validationIssues.Add(PairIssue(ioDefinition, pair, "standby_computer",
                        "IO Device pair '" + pair.Name + "' standby_computer '" + pair.StandbyComputer
                        + "' exists neither in computers[] nor in live COMPUTER.DBF."));
                    pairValid = false;
                }

                if (!scannerPresent)
                {
                    validationIssues.Add(PairIssue(ioDefinition, pair, "io_device_pairs",
                        "IO Device pair '" + pair.Name + "' requires IO Server (SCANNER) rows, but SCANNER.DBF was not found in the Project."));
                    pairValid = false;
                }
                else
                {
                    if (primaryDns != null && !scannerNetaddrs.Contains(primaryDns))
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "primary_computer",
                            "IO Device pair '" + pair.Name + "' primary_computer '" + pair.PrimaryComputer
                            + "' has no IO Server (SCANNER) row bound to NETADDR '" + primaryDns + "'."));
                        pairValid = false;
                    }

                    if (hasStandby && standbyDns != null && !scannerNetaddrs.Contains(standbyDns))
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "standby_computer",
                            "IO Device pair '" + pair.Name + "' standby_computer '" + pair.StandbyComputer
                            + "' has no IO Server (SCANNER) row bound to NETADDR '" + standbyDns + "'."));
                        pairValid = false;
                    }
                }

                if (chain && (!boardsPresent || !portsPresent))
                {
                    validationIssues.Add(PairIssue(ioDefinition, pair, "io_device_pairs",
                        "IO Device pair '" + pair.Name + "' requires a Board/Port chain but "
                        + (!boardsPresent ? "BOARDS.DBF" : "PORTS.DBF") + " was not found in the Project."));
                    pairValid = false;
                }

                if (!pairValid)
                {
                    summaries.Add(new Dictionary<string, object>
                    {
                        { "name", pair.Name },
                        { "number", null },
                        { "primary", null },
                        { "standby", null }
                    });
                    continue;
                }

                // Existing unit rows (for NUMBER adoption).
                Dictionary<string, object> primaryKeyProbe = new Dictionary<string, object>
                {
                    { "SERVER", pair.PrimaryComputer },
                    { "NAME", pair.Name }
                };
                List<DbfRecord> primaryMatches = FindLiveMatches(ioDefinition, ioLoaded, primaryKeyProbe);
                DbfRecord primaryExisting = primaryMatches.Count == 1 ? primaryMatches[0] : null;
                DbfRecord standbyExisting = null;
                if (hasStandby)
                {
                    Dictionary<string, object> standbyKeyProbe = new Dictionary<string, object>
                    {
                        { "SERVER", pair.StandbyComputer },
                        { "NAME", pair.Name }
                    };
                    List<DbfRecord> standbyMatches = FindLiveMatches(ioDefinition, ioLoaded, standbyKeyProbe);
                    standbyExisting = standbyMatches.Count == 1 ? standbyMatches[0] : null;
                }

                int primaryExistingNumber = 0;
                bool primaryHasNumber = primaryExisting != null && int.TryParse(
                    FieldString(primaryExisting.Values, "NUMBER"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out primaryExistingNumber);
                int standbyExistingNumber = 0;
                bool standbyHasNumber = standbyExisting != null && int.TryParse(
                    FieldString(standbyExisting.Values, "NUMBER"), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out standbyExistingNumber);

                int pairNumber;
                bool numberEnsuredPrimary;
                bool numberEnsuredStandby;
                if (pair.Number.HasValue)
                {
                    pairNumber = pair.Number.Value;
                    numberEnsuredPrimary = true;
                    numberEnsuredStandby = true;
                    foreach (DbfRecord record in ioLoaded.Table.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        int parsed;
                        if (!int.TryParse(FieldString(record.Values, "NUMBER"), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                            || parsed != pairNumber)
                        {
                            continue;
                        }

                        bool belongsToPair =
                            (string.Equals(FieldString(record.Values, "SERVER"), pair.PrimaryComputer, StringComparison.OrdinalIgnoreCase)
                            || (hasStandby && string.Equals(FieldString(record.Values, "SERVER"), pair.StandbyComputer, StringComparison.OrdinalIgnoreCase)))
                            && string.Equals(FieldString(record.Values, "NAME"), pair.Name, StringComparison.OrdinalIgnoreCase);
                        if (!belongsToPair)
                        {
                            validationIssues.Add(PairIssue(ioDefinition, pair, "number",
                                "IO Device pair '" + pair.Name + "' NUMBER " + pairNumber
                                + " is already used by IO Device '" + FieldString(record.Values, "NAME") + "'."));
                            break;
                        }
                    }

                    if (allocatedPairNumbers.Contains(pairNumber))
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "number",
                            "IO Device pair '" + pair.Name + "' NUMBER " + pairNumber + " is also assigned to an earlier pair in this batch."));
                    }
                }
                else if (primaryHasNumber || standbyHasNumber)
                {
                    pairNumber = primaryHasNumber ? primaryExistingNumber : standbyExistingNumber;
                    if (primaryHasNumber && standbyHasNumber && primaryExistingNumber != standbyExistingNumber)
                    {
                        validationIssues.Add(PairIssue(ioDefinition, pair, "number",
                            "IO Device pair '" + pair.Name + "' existing Primary NUMBER " + primaryExistingNumber
                            + " and Standby NUMBER " + standbyExistingNumber + " differ; a redundant pair shares one NUMBER."));
                    }

                    numberEnsuredPrimary = primaryHasNumber;
                    numberEnsuredStandby = standbyHasNumber;
                }
                else
                {
                    pairNumber = nextNumber;
                    numberEnsuredPrimary = true;
                    numberEnsuredStandby = true;
                }

                if (pairNumber >= nextNumber)
                {
                    nextNumber = pairNumber + 1;
                }

                allocatedPairNumbers.Add(pairNumber);
                string numberText = pairNumber.ToString(CultureInfo.InvariantCulture);

                string[] unitRejected = chain
                    ? new[] { "SERVER", "NAME", "NUMBER", "PORT", "MODE", "PRIORITY" }
                    : new[] { "SERVER", "NAME", "NUMBER", "MODE", "PRIORITY" };
                string unitHint = chain
                    ? "use primary_computer/standby_computer, name, number, primary_port/standby_port instead; MODE/PRIORITY derive from the Primary/Standby pair role"
                    : "use primary_computer/standby_computer, name, or number instead; MODE/PRIORITY derive from the Primary/Standby pair role";

                Dictionary<string, object> primaryUnitOverrides = CanonicalizeIoOverrides(
                    ioLoaded, ioDefinition, pair.PrimaryUnitOverrides, "primary_unit_overrides",
                    unitRejected, unitHint, validationIssues);
                Dictionary<string, object> standbyUnitOverrides = CanonicalizeIoOverrides(
                    ioLoaded, ioDefinition, pair.StandbyUnitOverrides, "standby_unit_overrides",
                    unitRejected, unitHint, validationIssues);

                Dictionary<string, object> primaryBoardOverrides = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, object> standbyBoardOverrides = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, object> primaryPortOverrides = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, object> standbyPortOverrides = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                if (chain)
                {
                    primaryBoardOverrides = CanonicalizeIoOverrides(
                        boardLoaded, boardDefinition, pair.PrimaryBoardOverrides, "primary_board_overrides",
                        new[] { "SERVER", "NAME" }, "use primary_computer or primary_board instead", validationIssues);
                    standbyBoardOverrides = CanonicalizeIoOverrides(
                        boardLoaded, boardDefinition, pair.StandbyBoardOverrides, "standby_board_overrides",
                        new[] { "SERVER", "NAME" }, "use standby_computer or standby_board instead", validationIssues);
                    primaryPortOverrides = CanonicalizeIoOverrides(
                        portLoaded, portDefinition, pair.PrimaryPortOverrides, "primary_port_overrides",
                        new[] { "SERVER", "NAME", "BOARD" }, "use primary_computer, primary_port, or primary_board instead", validationIssues);
                    standbyPortOverrides = CanonicalizeIoOverrides(
                        portLoaded, portDefinition, pair.StandbyPortOverrides, "standby_port_overrides",
                        new[] { "SERVER", "NAME", "BOARD" }, "use standby_computer, standby_port, or standby_board instead", validationIssues);
                }

                IReadOnlyDictionary<string, object> emptyFields = new Dictionary<string, object>();

                RedundantRecordPlan primaryBoardPlan = null;
                RedundantRecordPlan primaryPortPlan = null;
                RedundantRecordPlan standbyBoardPlan = null;
                RedundantRecordPlan standbyPortPlan = null;
                if (chain)
                {
                    primaryBoardPlan = AddChainPlan(
                        boardDefinition, boardLoaded,
                        BuildIoTarget(boardLoaded, boardDefinition, preset != null ? preset.BoardFields : emptyFields,
                            MergeLayeredOverrides(boardLoaded, primaryBoardOverrides, null), presetLabel, validationIssues),
                        pair.PrimaryComputer, pair.PrimaryBoard, null,
                        chainPlansByKey, plans, validationIssues, pair);
                    primaryPortPlan = AddChainPlan(
                        portDefinition, portLoaded,
                        BuildIoTarget(portLoaded, portDefinition, preset != null ? preset.PortFields : emptyFields,
                            MergeLayeredOverrides(portLoaded, primaryPortOverrides, null), presetLabel, validationIssues),
                        pair.PrimaryComputer, pair.PrimaryPort, pair.PrimaryBoard,
                        chainPlansByKey, plans, validationIssues, pair);
                    CollectTcpIpBoardWarning(
                        boardDefinition, boardLoaded, pair.PrimaryComputer, pair.PrimaryBoard,
                        primaryBoardPlan != null ? primaryBoardPlan.Target : null,
                        plannedTcpIpBoards, pairWarnings);
                }

                Dictionary<string, object> primaryUnitTarget = BuildIoTarget(
                    ioLoaded, ioDefinition, preset != null ? preset.UnitFields : emptyFields,
                    MergeLayeredOverrides(ioLoaded, primaryUnitOverrides, null), presetLabel, validationIssues);
                primaryUnitTarget[CanonicalFieldName(ioLoaded, "SERVER")] = pair.PrimaryComputer;
                primaryUnitTarget[CanonicalFieldName(ioLoaded, "NAME")] = pair.Name;
                primaryUnitTarget[CanonicalFieldName(ioLoaded, "NUMBER")] = numberText;
                primaryUnitTarget[CanonicalFieldName(ioLoaded, "MODE")] = "Primary";
                primaryUnitTarget[CanonicalFieldName(ioLoaded, "PRIORITY")] = "1";
                if (chain)
                {
                    primaryUnitTarget[CanonicalFieldName(ioLoaded, "PORT")] = pair.PrimaryPort;
                }

                Dictionary<string, object> primaryEnsured = new Dictionary<string, object>(primaryUnitTarget);
                if (!numberEnsuredPrimary)
                {
                    primaryEnsured.Remove(CanonicalFieldName(ioLoaded, "NUMBER"));
                }

                RedundantRecordPlan primaryUnitPlan = MakeRedundantPlan(
                    ioDefinition, ioLoaded, primaryUnitTarget, primaryEnsured, "io_device");
                plans.Add(primaryUnitPlan);
                pairUnitPlans.Add(primaryUnitPlan);

                RedundantRecordPlan standbyUnitPlan = null;
                if (hasStandby)
                {
                    if (chain)
                    {
                        standbyBoardPlan = AddChainPlan(
                            boardDefinition, boardLoaded,
                            BuildIoTarget(boardLoaded, boardDefinition, preset != null ? preset.BoardFields : emptyFields,
                                MergeLayeredOverrides(boardLoaded, primaryBoardOverrides, standbyBoardOverrides), presetLabel, validationIssues),
                            pair.StandbyComputer, standbyBoard, null,
                            chainPlansByKey, plans, validationIssues, pair);
                        standbyPortPlan = AddChainPlan(
                            portDefinition, portLoaded,
                            BuildIoTarget(portLoaded, portDefinition, preset != null ? preset.PortFields : emptyFields,
                                MergeLayeredOverrides(portLoaded, primaryPortOverrides, standbyPortOverrides), presetLabel, validationIssues),
                            pair.StandbyComputer, standbyPort, standbyBoard,
                            chainPlansByKey, plans, validationIssues, pair);
                        CollectTcpIpBoardWarning(
                            boardDefinition, boardLoaded, pair.StandbyComputer, standbyBoard,
                            standbyBoardPlan != null ? standbyBoardPlan.Target : null,
                            plannedTcpIpBoards, pairWarnings);
                    }

                    Dictionary<string, object> standbyUnitTarget = BuildIoTarget(
                        ioLoaded, ioDefinition, preset != null ? preset.UnitFields : emptyFields,
                        MergeLayeredOverrides(ioLoaded, primaryUnitOverrides, standbyUnitOverrides), presetLabel, validationIssues);
                    standbyUnitTarget[CanonicalFieldName(ioLoaded, "SERVER")] = pair.StandbyComputer;
                    standbyUnitTarget[CanonicalFieldName(ioLoaded, "NAME")] = pair.Name;
                    standbyUnitTarget[CanonicalFieldName(ioLoaded, "NUMBER")] = numberText;
                    standbyUnitTarget[CanonicalFieldName(ioLoaded, "MODE")] = "Standby";
                    standbyUnitTarget[CanonicalFieldName(ioLoaded, "PRIORITY")] = "2";
                    if (chain)
                    {
                        standbyUnitTarget[CanonicalFieldName(ioLoaded, "PORT")] = standbyPort;
                    }

                    Dictionary<string, object> standbyEnsured = new Dictionary<string, object>(standbyUnitTarget);
                    if (!numberEnsuredStandby)
                    {
                        standbyEnsured.Remove(CanonicalFieldName(ioLoaded, "NUMBER"));
                    }

                    standbyUnitPlan = MakeRedundantPlan(
                        ioDefinition, ioLoaded, standbyUnitTarget, standbyEnsured, "io_device");
                    plans.Add(standbyUnitPlan);
                    pairUnitPlans.Add(standbyUnitPlan);
                }

                if (isRaw)
                {
                    ValidateRedundantRawPlan(primaryBoardPlan, "TYPE", pair, validationIssues);
                    if (standbyBoardPlan != null && !ReferenceEquals(standbyBoardPlan, primaryBoardPlan))
                    {
                        ValidateRedundantRawPlan(standbyBoardPlan, "TYPE", pair, validationIssues);
                    }

                    ValidateRedundantRawPlan(primaryUnitPlan, "PROTOCOL", pair, validationIssues);
                    if (standbyUnitPlan != null)
                    {
                        ValidateRedundantRawPlan(standbyUnitPlan, "PROTOCOL", pair, validationIssues);
                    }
                }

                summaries.Add(new Dictionary<string, object>
                {
                    { "name", pair.Name },
                    { "number", numberText },
                    {
                        "primary", new Dictionary<string, object>
                        {
                            { "computer", pair.PrimaryComputer },
                            { "board", chain ? (object)pair.PrimaryBoard : null },
                            { "port", chain ? (object)pair.PrimaryPort : null },
                            { "mode", "Primary" },
                            { "priority", "1" },
                            { "action", "pending" }
                        }
                    },
                    {
                        "standby", hasStandby
                            ? (object)new Dictionary<string, object>
                            {
                                { "computer", pair.StandbyComputer },
                                { "board", chain ? (object)standbyBoard : null },
                                { "port", chain ? (object)standbyPort : null },
                                { "mode", "Standby" },
                                { "priority", "2" },
                                { "action", "pending" }
                            }
                            : null
                    },
                    { "_primary_unit_plan", primaryUnitPlan },
                    { "_standby_unit_plan", standbyUnitPlan }
                });
            }

            // Fill pair summary actions now that classification has run
            // (the caller invokes classification after planning; actions
            // are finalized in FinalizeRedundantPairSummaries).
            return summaries;
        }

        private static Dictionary<string, object> PairIssue(
            DomainTableDefinition definition, RedundantPairSpec pair, string field, string message)
        {
            return new Dictionary<string, object>
            {
                { "table", definition.WireName },
                { "dbf_file", definition.CanonicalDbfFileName },
                { "field", field },
                { "message", message }
            };
        }

        private static Dictionary<string, object> MergeLayeredOverrides(
            LoadedTable loaded,
            Dictionary<string, object> primaryOverrides,
            Dictionary<string, object> sideOverrides)
        {
            Dictionary<string, object> merged = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (primaryOverrides != null)
            {
                foreach (KeyValuePair<string, object> entry in primaryOverrides)
                {
                    merged[entry.Key] = entry.Value;
                }
            }

            if (sideOverrides != null)
            {
                foreach (KeyValuePair<string, object> entry in sideOverrides)
                {
                    merged[entry.Key] = entry.Value;
                }
            }

            return merged;
        }

        private RedundantRecordPlan AddChainPlan(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> target,
            string computerName,
            string name,
            string boardName,
            Dictionary<string, RedundantRecordPlan> chainPlansByKey,
            List<RedundantRecordPlan> plans,
            List<object> validationIssues,
            RedundantPairSpec pair)
        {
            target[CanonicalFieldName(loaded, "SERVER")] = computerName;
            target[CanonicalFieldName(loaded, "NAME")] = name;
            if (boardName != null)
            {
                target[CanonicalFieldName(loaded, "BOARD")] = boardName;
            }

            string key = definition.WireName + "" + KeyTupleFromValues(definition, target);
            RedundantRecordPlan existingPlan;
            if (chainPlansByKey.TryGetValue(key, out existingPlan))
            {
                if (!TargetsEqual(existingPlan.Target, target))
                {
                    validationIssues.Add(PairIssue(definition, pair, "NAME",
                        "IO Device pair '" + pair.Name + "' plans conflicting '" + definition.WireName
                        + "' rows for the same identity key; the batch was refused."));
                }

                return existingPlan;
            }

            RedundantRecordPlan plan = MakeRedundantPlan(
                definition, loaded, target, new Dictionary<string, object>(target),
                definition.Table == DomainTable.Board ? "board" : "port");
            chainPlansByKey[key] = plan;
            plans.Add(plan);
            return plan;
        }

        private static bool TargetsEqual(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            HashSet<string> keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string k in left.Keys)
            {
                keys.Add(k);
            }

            foreach (string k in right.Keys)
            {
                keys.Add(k);
            }

            foreach (string k in keys)
            {
                if (!ValuesEqual(FieldString(left, k), FieldString(right, k)))
                {
                    return false;
                }
            }

            return true;
        }

        private static void ValidateRedundantRawPlan(
            RedundantRecordPlan plan, string requiredField, RedundantPairSpec pair, List<object> issues)
        {
            if (plan == null)
            {
                return;
            }

            string value = FieldString(plan.Target, requiredField);
            if (value.Length == 0)
            {
                List<DbfRecord> matches = FindLiveMatches(plan.Definition, plan.Loaded, plan.Target);
                if (matches.Count == 1)
                {
                    value = FieldString(matches[0].Values, requiredField);
                }
            }

            if (value.Length == 0)
            {
                issues.Add(new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", KeyDictionary(plan.Definition, plan.Target) },
                    { "field", requiredField },
                    {
                        "message", "Field '" + requiredField + "' is required in raw provisioning for '"
                            + plan.Definition.WireName + "' record '" + FieldString(plan.Target, "NAME")
                            + "' of IO Device pair '" + pair.Name + "'."
                    }
                });
            }
        }

        private static void FinalizeRedundantPairSummaries(List<Dictionary<string, object>> summaries)
        {
            foreach (Dictionary<string, object> summary in summaries)
            {
                object primaryRaw;
                if (summary.TryGetValue("_primary_unit_plan", out primaryRaw))
                {
                    RedundantRecordPlan plan = primaryRaw as RedundantRecordPlan;
                    Dictionary<string, object> primary = summary["primary"] as Dictionary<string, object>;
                    if (plan != null && primary != null)
                    {
                        primary["action"] = plan.Existing == null ? "created" : "reused";
                    }

                    summary.Remove("_primary_unit_plan");
                }

                object standbyRaw;
                if (summary.TryGetValue("_standby_unit_plan", out standbyRaw))
                {
                    RedundantRecordPlan plan = standbyRaw as RedundantRecordPlan;
                    Dictionary<string, object> standby = summary["standby"] as Dictionary<string, object>;
                    if (plan != null && standby != null)
                    {
                        standby["action"] = plan.Existing == null ? "created" : "reused";
                    }

                    summary.Remove("_standby_unit_plan");
                }
            }
        }

        // Argument parsing --------------------------------------------------

        private static List<object> AsArgumentList(object value)
        {
            if (value == null || value is string)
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

        private static string EntryOptionalString(
            Dictionary<string, object> entry, string key, List<object> issues, string label)
        {
            object value;
            if (!entry.TryGetValue(key, out value) || value == null)
            {
                return null;
            }

            string text = value as string;
            if (text == null)
            {
                issues.Add(TopologyToolArguments.Issue("Argument '" + label + "' must be a string.", key));
                return null;
            }

            return text.Trim();
        }

        private static string EntryRequiredString(
            Dictionary<string, object> entry, string key, List<object> issues, string label)
        {
            string value = EntryOptionalString(entry, key, issues, label);
            if (string.IsNullOrEmpty(value))
            {
                issues.Add(TopologyToolArguments.Issue("Argument '" + label + "' is required and must not be empty.", key));
                return null;
            }

            return value;
        }

        private static Dictionary<string, object> EntryOptionalDictionary(
            Dictionary<string, object> entry, string key, List<object> issues, string label)
        {
            object value;
            if (!entry.TryGetValue(key, out value) || value == null)
            {
                return null;
            }

            Dictionary<string, object> dictionary = TopologyToolArguments.AsDictionary(value);
            if (dictionary == null)
            {
                issues.Add(TopologyToolArguments.Issue("Argument '" + label + "' must be an object.", key));
                return null;
            }

            return dictionary;
        }

        private static List<Dictionary<string, object>> RequiredEntryArray(
            IReadOnlyDictionary<string, object> arguments, string name, List<object> argumentIssues)
        {
            List<Dictionary<string, object>> entries = new List<Dictionary<string, object>>();
            object raw;
            if (!arguments.TryGetValue(name, out raw) || raw == null)
            {
                argumentIssues.Add(TopologyToolArguments.Issue("Argument '" + name + "' is required and must be a non-empty array.", name));
                return entries;
            }

            List<object> items = AsArgumentList(raw);
            if (items == null)
            {
                argumentIssues.Add(TopologyToolArguments.Issue("Argument '" + name + "' must be an array of objects.", name));
                return entries;
            }

            if (items.Count == 0)
            {
                argumentIssues.Add(TopologyToolArguments.Issue("Argument '" + name + "' must not be empty.", name));
                return entries;
            }

            for (int i = 0; i < items.Count; i++)
            {
                Dictionary<string, object> entry = TopologyToolArguments.AsDictionary(items[i]);
                if (entry == null)
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument '" + name + "[" + i + "]' must be an object.", name));
                }
                else
                {
                    entries.Add(entry);
                }
            }

            return entries;
        }

        private static List<RedundantClusterSpec> ParseRedundantClusters(
            IReadOnlyDictionary<string, object> arguments, List<object> argumentIssues)
        {
            List<RedundantClusterSpec> specs = new List<RedundantClusterSpec>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, object> entry in RequiredEntryArray(arguments, "clusters", argumentIssues))
            {
                string name = EntryRequiredString(entry, "name", argumentIssues, "clusters[].name");
                string comment = EntryOptionalString(entry, "comment", argumentIssues, "clusters[].comment");
                if (name == null)
                {
                    continue;
                }

                if (!seen.Add(name))
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'clusters[]' contains duplicate Cluster name '" + name + "'.", "clusters"));
                    continue;
                }

                specs.Add(new RedundantClusterSpec { Name = name, Comment = comment });
            }

            return specs;
        }

        private static List<RedundantComputerSpec> ParseRedundantComputers(
            IReadOnlyDictionary<string, object> arguments, List<object> argumentIssues)
        {
            List<RedundantComputerSpec> specs = new List<RedundantComputerSpec>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, object> entry in RequiredEntryArray(arguments, "computers", argumentIssues))
            {
                string name = EntryRequiredString(entry, "name", argumentIssues, "computers[].name");
                string dnsName = EntryRequiredString(entry, "dns_name", argumentIssues, "computers[].dns_name");
                string comment = EntryOptionalString(entry, "comment", argumentIssues, "computers[].comment");
                if (name == null)
                {
                    continue;
                }

                if (!seen.Add(name))
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'computers[]' contains duplicate Computer name '" + name + "'.", "computers"));
                    continue;
                }

                specs.Add(new RedundantComputerSpec { Name = name, DnsName = dnsName, Comment = comment });
            }

            return specs;
        }

        private static List<RedundantServerSpec> ParseRedundantServers(
            IReadOnlyDictionary<string, object> arguments, List<object> argumentIssues)
        {
            List<RedundantServerSpec> specs = new List<RedundantServerSpec>();
            foreach (Dictionary<string, object> entry in RequiredEntryArray(arguments, "servers", argumentIssues))
            {
                string roleRaw = EntryRequiredString(entry, "role", argumentIssues, "servers[].role");
                string role = null;
                if (roleRaw != null)
                {
                    string lowered = roleRaw.ToLowerInvariant();
                    if (lowered == "io" || lowered == "alarm" || lowered == "trend" || lowered == "report")
                    {
                        role = lowered;
                    }
                    else
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue(
                            "Argument 'servers[].role' must be one of \"io\", \"alarm\", \"trend\", \"report\"; got '" + roleRaw + "'.", "role"));
                    }
                }

                string cluster = EntryRequiredString(entry, "cluster", argumentIssues, "servers[].cluster");
                string name = EntryRequiredString(entry, "name", argumentIssues, "servers[].name");
                string computerName = EntryRequiredString(entry, "computer_name", argumentIssues, "servers[].computer_name");
                string comment = EntryOptionalString(entry, "comment", argumentIssues, "servers[].comment");

                string mode = "Primary";
                string modeRaw = EntryOptionalString(entry, "mode", argumentIssues, "servers[].mode");
                if (modeRaw != null)
                {
                    if (string.Equals(modeRaw, "Primary", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = "Primary";
                    }
                    else if (string.Equals(modeRaw, "Standby", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = "Standby";
                    }
                    else
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue(
                            "Argument 'servers[].mode' must be \"Primary\" or \"Standby\"; got '" + modeRaw + "'.", "mode"));
                    }
                }

                int? port = null;
                object portRaw;
                if (entry.TryGetValue("port", out portRaw) && portRaw != null)
                {
                    int parsedPort;
                    if (!TopologyToolArguments.TryToInt(portRaw, out parsedPort))
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue("Argument 'servers[].port' must be an integer.", "port"));
                    }
                    else if (parsedPort < 1 || parsedPort > 65535)
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue("Argument 'servers[].port' must be between 1 and 65535.", "port"));
                    }
                    else
                    {
                        port = parsedPort;
                    }
                }

                bool? allowRpc = null;
                object allowRaw;
                if (entry.TryGetValue("allow_rpc", out allowRaw) && allowRaw != null)
                {
                    try
                    {
                        allowRpc = TopologyToolArguments.GetBool(entry, "allow_rpc", false);
                    }
                    catch (ToolException)
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue("Argument 'servers[].allow_rpc' must be a boolean.", "allow_rpc"));
                    }
                }

                if (role == null || cluster == null || name == null || computerName == null)
                {
                    continue;
                }

                specs.Add(new RedundantServerSpec
                {
                    Role = role,
                    Cluster = cluster,
                    Name = name,
                    ComputerName = computerName,
                    Mode = mode,
                    Port = port,
                    AllowRpc = allowRpc,
                    Comment = comment
                });
            }

            return specs;
        }

        private static List<RedundantPairSpec> ParseRedundantPairs(
            IReadOnlyDictionary<string, object> arguments, List<object> argumentIssues)
        {
            List<RedundantPairSpec> specs = new List<RedundantPairSpec>();
            object raw;
            if (!arguments.TryGetValue("io_device_pairs", out raw) || raw == null)
            {
                return specs;
            }

            List<object> items = AsArgumentList(raw);
            if (items == null)
            {
                argumentIssues.Add(TopologyToolArguments.Issue("Argument 'io_device_pairs' must be an array of objects.", "io_device_pairs"));
                return specs;
            }

            HashSet<string> seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < items.Count; i++)
            {
                Dictionary<string, object> entry = TopologyToolArguments.AsDictionary(items[i]);
                if (entry == null)
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'io_device_pairs[" + i + "]' must be an object.", "io_device_pairs"));
                    continue;
                }

                string name = EntryRequiredString(entry, "name", argumentIssues, "io_device_pairs[].name");
                string presetName = EntryOptionalString(entry, "preset", argumentIssues, "io_device_pairs[].preset");
                if (presetName != null && presetName.Length == 0)
                {
                    presetName = null;
                }

                if (presetName != null)
                {
                    IoDevicePresetDefinition ignored;
                    if (!IoDevicePresetCatalog.TryGet(presetName, out ignored))
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue(
                            "Unknown preset '" + presetName + "' for io_device_pairs[]; available presets are: "
                            + string.Join(", ", IoDevicePresetCatalog.Names)
                            + ". Omit 'preset' to use raw mode for third-party or add-on drivers such as IEC61850, which is not installed in this Citect SCADA PROTDIR.DBF.", "preset"));
                        presetName = null;
                    }
                }

                string primaryComputer = EntryRequiredString(entry, "primary_computer", argumentIssues, "io_device_pairs[].primary_computer");
                string primaryBoard = OptionalTrimmedEntryName(entry, "primary_board", argumentIssues, "io_device_pairs[].primary_board");
                string primaryPort = OptionalTrimmedEntryName(entry, "primary_port", argumentIssues, "io_device_pairs[].primary_port");
                string standbyComputer = OptionalTrimmedEntryName(entry, "standby_computer", argumentIssues, "io_device_pairs[].standby_computer");
                string standbyBoard = OptionalTrimmedEntryName(entry, "standby_board", argumentIssues, "io_device_pairs[].standby_board");
                string standbyPort = OptionalTrimmedEntryName(entry, "standby_port", argumentIssues, "io_device_pairs[].standby_port");

                int? number = null;
                object numberRaw;
                if (entry.TryGetValue("number", out numberRaw) && numberRaw != null)
                {
                    int parsedNumber;
                    if (!TopologyToolArguments.TryToInt(numberRaw, out parsedNumber))
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue("Argument 'io_device_pairs[].number' must be an integer.", "number"));
                    }
                    else if (parsedNumber < 1)
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue("Argument 'io_device_pairs[].number' must be at least 1.", "number"));
                    }
                    else
                    {
                        number = parsedNumber;
                    }
                }

                if (name != null && !seenNames.Add(name))
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'io_device_pairs[]' contains duplicate IO Device pair name '" + name + "'.", "io_device_pairs"));
                }

                specs.Add(new RedundantPairSpec
                {
                    Name = name,
                    PresetName = presetName,
                    PrimaryComputer = primaryComputer,
                    PrimaryBoard = primaryBoard,
                    PrimaryPort = primaryPort,
                    StandbyComputer = standbyComputer,
                    StandbyBoard = standbyBoard,
                    StandbyPort = standbyPort,
                    Number = number,
                    PrimaryUnitOverrides = EntryOptionalDictionary(entry, "primary_unit_overrides", argumentIssues, "io_device_pairs[].primary_unit_overrides"),
                    StandbyUnitOverrides = EntryOptionalDictionary(entry, "standby_unit_overrides", argumentIssues, "io_device_pairs[].standby_unit_overrides"),
                    PrimaryBoardOverrides = EntryOptionalDictionary(entry, "primary_board_overrides", argumentIssues, "io_device_pairs[].primary_board_overrides"),
                    StandbyBoardOverrides = EntryOptionalDictionary(entry, "standby_board_overrides", argumentIssues, "io_device_pairs[].standby_board_overrides"),
                    PrimaryPortOverrides = EntryOptionalDictionary(entry, "primary_port_overrides", argumentIssues, "io_device_pairs[].primary_port_overrides"),
                    StandbyPortOverrides = EntryOptionalDictionary(entry, "standby_port_overrides", argumentIssues, "io_device_pairs[].standby_port_overrides")
                });
            }

            return specs;
        }

        private static string OptionalTrimmedEntryName(
            Dictionary<string, object> entry, string key, List<object> issues, string label)
        {
            string value = EntryOptionalString(entry, key, issues, label);
            return string.IsNullOrEmpty(value) ? null : value;
        }

        private static StandaloneRecordPlan RoleServerPlan(
            DomainTableDefinition definition,
            LoadedTable loaded,
            string serverName,
            string clusterName,
            string dnsName,
            string comment)
        {
            return MakePlan(
                definition, loaded,
                new Dictionary<string, object>
                {
                    { "NAME", serverName },
                    { "MODE", "Primary" },
                    { "CLUSTER", clusterName },
                    { "NETADDR", dnsName },
                    { "COMMENT", comment },
                    { "ALLOW_RPC", "TRUE" }
                },
                new Dictionary<string, object>
                {
                    { "NAME", serverName },
                    { "MODE", "Primary" },
                    { "NETADDR", dnsName }
                },
                isRoleServer: true);
        }

        private static StandaloneRecordPlan ScannerPlan(
            LoadedTable loaded,
            string serverName,
            string clusterName,
            string dnsName)
        {
            // IO Server (SCANNER) row named after the Computer: every
            // UNITS.SERVER value provision_io_device writes is the
            // computer_name, and the compiler requires that name in the
            // IO servers table (SCANNER) — live Phase P W1037/E2100.
            // SCANNER has no MODE field, so the ensured set is
            // NAME+NETADDR; CLUSTER rides the role-server classification
            // (creation assigns it, blank existing reuses, a different
            // non-blank Cluster conflicts). PORT is creation-only and
            // chosen distinct per NETADDR (see ChooseScannerPort):
            // blank (compiler default 2082) unless that address+port is
            // already taken, e.g. by a starter project's IOServer1 row —
            // live Phase P E2092 "A server with this network address and
            // port already exists {localhost:2082}". PEERPORT stays blank.
            return MakePlan(
                DomainTableCatalog.Get(DomainTable.Scanner), loaded,
                new Dictionary<string, object>
                {
                    { "NAME", serverName },
                    { "CLUSTER", clusterName },
                    { "NETADDR", dnsName },
                    { "PORT", ChooseScannerPort(loaded, dnsName) },
                    { "COMMENT", "Primary IO Server" },
                    { "ALLOW_RPC", "TRUE" }
                },
                new Dictionary<string, object>
                {
                    { "NAME", serverName },
                    { "NETADDR", dnsName }
                },
                isRoleServer: true);
        }

        // Creation-only PORT for a new SCANNER row on dnsName. A blank
        // PORT compiles to the default 2082 (live Phase P E2092 context
        // "localhost:2082" for a blank-port row), so blank is chosen only
        // when (dnsName, 2082) is unused — the starter precedent
        // (IOServer1 blank). Otherwise the Example project's IO Server
        // port 2279, then the next free port from 2083 upward. Existing
        // rows are never patched (creation-only, like ALLOW_RPC).
        private static string ChooseScannerPort(LoadedTable loaded, string dnsName)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string port = FieldString(record.Values, "PORT");
                used.Add(FieldString(record.Values, "NETADDR") + "" + (port.Length == 0 ? "2082" : port));
            }

            Func<string, bool> isFree = candidate =>
                !used.Contains(dnsName + "" + (candidate.Length == 0 ? "2082" : candidate));
            if (isFree(string.Empty))
            {
                return string.Empty;
            }

            if (isFree("2279"))
            {
                return "2279";
            }

            for (int portNumber = 2083; portNumber < 10000; portNumber++)
            {
                string candidate = portNumber.ToString(CultureInfo.InvariantCulture);
                if (isFree(candidate))
                {
                    return candidate;
                }
            }

            return "2279";
        }

        private static StandaloneRecordPlan MakePlan(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> target,
            Dictionary<string, object> ensured,
            bool isRoleServer)
        {
            Dictionary<string, object> creationRow = loaded.Table.DecodeRecord(loaded.Table.CreateBlankRecordBytes());
            foreach (KeyValuePair<string, object> entry in target)
            {
                DbfFieldDefinition field = loaded.Table.FindField(entry.Key);
                creationRow[field != null ? field.Name : entry.Key] = entry.Value;
            }

            return new StandaloneRecordPlan
            {
                Definition = definition,
                Loaded = loaded,
                Target = target,
                Ensured = ensured,
                CreationRow = creationRow,
                Existing = null,
                IsRoleServer = isRoleServer
            };
        }

        private static string OptionalNameWithDefault(IReadOnlyDictionary<string, object> arguments, string name, string defaultValue)
        {
            string value = TopologyToolArguments.OptionalString(arguments, name);
            if (value == null)
            {
                return defaultValue;
            }

            if (value.Length == 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must not be empty when supplied.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' must not be empty when supplied.", name)) }
                    }));
            }

            return value;
        }

        private void CollectEncodeIssues(StandaloneRecordPlan plan, List<object> overflowIssues, List<object> validationIssues)
        {
            CollectEncodeIssues(plan.Definition, plan.Loaded, plan.CreationRow, overflowIssues, validationIssues);
        }

        private static void CollectEncodeIssues(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> creationRow,
            List<object> overflowIssues,
            List<object> validationIssues)
        {
            foreach (DbfFieldDefinition field in loaded.Table.Fields)
            {
                object value;
                creationRow.TryGetValue(field.Name, out value);
                try
                {
                    loaded.Table.EncodeField(field, value);
                }
                catch (DbfFieldEncodeException ex)
                {
                    Dictionary<string, object> issue = new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", loaded.ActualFileName },
                        { "key", KeyDictionary(definition, creationRow) },
                        { "field", ex.FieldName },
                        { "width", ex.Width },
                        {
                            "kind", ex.Kind == DbfFieldEncodeErrorKind.Overflow
                                ? "field_overflow"
                                : ex.Kind == DbfFieldEncodeErrorKind.UnmappableCharacter ? "unmappable_character" : "type_mismatch"
                        },
                        { "message", ex.Message }
                    };
                    if (ex.ByteLength >= 0)
                    {
                        issue["byte_length"] = ex.ByteLength;
                    }

                    if (ex.Value is string)
                    {
                        issue["value"] = ex.Value;
                    }

                    if (ex.Kind == DbfFieldEncodeErrorKind.Overflow)
                    {
                        overflowIssues.Add(issue);
                    }
                    else
                    {
                        validationIssues.Add(issue);
                    }
                }
            }
        }

        private List<object> ValidateStandaloneClusterReferences(List<StandaloneRecordPlan> plans)
        {
            List<object> issues = new List<object>();
            StandaloneRecordPlan clusterPlan = plans[0];
            DomainTableDefinition clusterDefinition = DomainTableCatalog.Get(DomainTable.Cluster);

            // Current live Cluster keys PLUS the planned Cluster row: the
            // batch always plans that row, so role CLUSTER references are
            // validated against the post-batch state.
            HashSet<string> clusterTuples = new HashSet<string>(StringComparer.Ordinal);
            foreach (DbfRecord record in clusterPlan.Loaded.Table.Records)
            {
                if (!record.IsDeleted)
                {
                    clusterTuples.Add(KeyTupleFromValues(clusterDefinition, record.Values));
                }
            }

            clusterTuples.Add(KeyTupleFromValues(clusterDefinition, clusterPlan.Target));

            foreach (StandaloneRecordPlan plan in plans)
            {
                if (!plan.IsRoleServer)
                {
                    continue;
                }

                string clusterValue = FieldString(plan.Target, "CLUSTER");
                string tuple = KeyTupleFromValues(clusterDefinition, new Dictionary<string, object> { { "NAME", clusterValue } });
                if (!clusterTuples.Contains(tuple))
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "table", plan.Definition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", KeyDictionary(plan.Definition, plan.Target) },
                        { "field", "CLUSTER" },
                        { "referenced_table", clusterDefinition.WireName },
                        { "referenced_key", new Dictionary<string, object> { { "NAME", clusterValue } } },
                        { "message", "Field 'CLUSTER' references a 'cluster' record that exists neither in the Project nor in the planned batch." }
                    });
                }
            }

            return issues;
        }

        private void ClassifyStandalonePlan(
            StandaloneRecordPlan plan,
            string clusterName,
            List<object> conflicts,
            List<object> conflictIssues)
        {
            string targetTuple = KeyTupleFromValues(plan.Definition, plan.Target);
            List<DbfRecord> matches = plan.Loaded.Table.Records
                .Where(r => !r.IsDeleted && KeyTupleFromValues(plan.Definition, r.Values) == targetTuple)
                .ToList();

            if (matches.Count > 1)
            {
                Dictionary<string, object> duplicateEntry = new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", KeyDictionary(plan.Definition, plan.Target) },
                    { "fields", new List<object>() },
                    { "duplicate_count", matches.Count },
                    { "record_indexes", matches.Select(r => (object)r.Index).ToList() },
                    { "message", "Table '" + plan.Definition.WireName + "' already contains duplicate live records for this identity key; provisioning is ambiguous and was refused." }
                };
                conflicts.Add(duplicateEntry);
                conflictIssues.Add(new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", duplicateEntry["key"] },
                    { "field", plan.Definition.IdentityKeyFields[0] },
                    { "message", (string)duplicateEntry["message"] }
                });
                plan.Existing = matches[0];
                return;
            }

            plan.Existing = matches.Count == 1 ? matches[0] : null;
            if (plan.Existing == null)
            {
                return;
            }

            List<object> fieldConflicts = new List<object>();
            foreach (KeyValuePair<string, object> ensured in plan.Ensured)
            {
                string actual = FieldString(plan.Existing.Values, ensured.Key);
                string expected = TopologyToolArguments.Stringify(ensured.Value).Trim();
                if (!ValuesEqual(actual, expected))
                {
                    fieldConflicts.Add(FieldConflict(plan, ensured.Key, expected, actual));
                }
            }

            if (plan.IsRoleServer)
            {
                // Creation assigns CLUSTER=cluster_name. An existing blank
                // CLUSTER (Example fixture) carries no contrary assignment
                // and reuses unchanged; a non-blank CLUSTER naming another
                // Cluster conflicts with the provisioned Cluster.
                string actualCluster = FieldString(plan.Existing.Values, "CLUSTER");
                if (actualCluster.Length > 0 && !ValuesEqual(actualCluster, clusterName))
                {
                    fieldConflicts.Add(FieldConflict(plan, "CLUSTER", clusterName, actualCluster));
                }
            }

            if (fieldConflicts.Count > 0)
            {
                Dictionary<string, object> key = KeyDictionary(plan.Definition, plan.Existing.Values);
                conflicts.Add(new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", key },
                    { "fields", fieldConflicts },
                    { "message", "Existing '" + plan.Definition.WireName + "' record differs from the standalone Topology provisioning values; the whole batch was refused." }
                });
                foreach (Dictionary<string, object> fieldConflict in fieldConflicts.Cast<Dictionary<string, object>>())
                {
                    conflictIssues.Add(new Dictionary<string, object>
                    {
                        { "table", plan.Definition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", key },
                        { "field", fieldConflict["field"] },
                        { "message", (string)fieldConflict["message"] }
                    });
                }
            }
        }

        private Dictionary<string, object> FieldConflict(StandaloneRecordPlan plan, string fieldName, string expected, string actual)
        {
            return new Dictionary<string, object>
            {
                { "field", fieldName },
                { "expected", expected },
                { "actual", actual },
                { "message", "Field '" + fieldName + "' on '" + plan.Definition.WireName + "' record '" + FieldString(plan.Target, "NAME") + "' is '" + actual + "' but standalone provisioning requires '" + expected + "'." }
            };
        }

        // ------------------------------------------------------------------
        // provision_io_device (tickets #8/#9)
        //
        // Ensure-semantics provisioning of one IO Device under ONE lock
        // acquisition and ONE operation_id, reusing the #7 guarded-batch
        // pattern. The "memory_disk" preset is boardless/portless (see
        // IoDevicePresetCatalog): it ensures the units.DBF row only, never
        // a Board or Port row, and memory behavior is unchanged from #8.
        // The "modbus_tcp" and "opc" presets require board_name/port_name
        // and ensure the full chain Board (SERVER=computer_name) -> Port
        // (SERVER + BOARD=board_name) -> IO Device (SERVER +
        // PORT=port_name); OPC evidence (EXPRWIZ/EXPRBRD BOARDTYPE rows for
        // OPC/OFSOPC) shows a software board driver like any other
        // driver, so OPC is chained, not boardless - the boardless
        // OFSOPC fixture rows are MEMORY=TRUE emulations. Per table,
        // ensured fields are the preset fields overlaid with that
        // table's overrides (board_overrides / port_overrides /
        // unit_overrides; overrides win), plus the identity/link fields
        // and, for the IO Device, NUMBER (explicit, auto-adopted from a
        // reused row, or next unused across the Project's units). A live
        // row with the same identity key (SERVER, NAME) and matching
        // ensured fields (case-insensitive) is reused with no write to
        // its table; a missing row is created; a same-key row differing
        // in an ensured field fails the whole batch before any write,
        // listing conflicts. The whole planned chain (widths, encoding,
        // and references - Board SERVER, Port BOARD, IO Device PORT -
        // against existing rows PLUS planned rows) is validated before
        // any write. SERVER must name an existing Computer; PORT is not
        // required for a MEMORY=TRUE device (ValidateReferences
        // exemption), while a non-blank PORT must still reference an
        // existing (or planned) Port.
        //
        // Raw mode (ticket #9 follow-up): preset absent/null/empty selects
        // preset-less provisioning for an unpreset driver. Raw fields come
        // ONLY from board_overrides/port_overrides/unit_overrides (no
        // preset defaults), plus the computed identity/link fields and
        // NUMBER exactly as in preset mode. Both board_name and port_name
        // supplied selects the raw Board -> Port -> IO Device chain form;
        // both omitted selects the raw unit-only form (PORT then obeys the
        // MEMORY=TRUE exemption and ordinary Port reference validation);
        // exactly one supplied is a validation error listing the missing
        // name. Raw required-ness beyond identity/links/references is
        // enforced on the planned (merged with any reused row) values:
        // a Board needs TYPE and an IO Device needs PROTOCOL.
        // ------------------------------------------------------------------

        private sealed class IoDevicePlan
        {
            public DomainTableDefinition Definition { get; set; }

            public LoadedTable Loaded { get; set; }

            /// <summary>Canonical target fields (preset + overrides + identity + NUMBER).</summary>
            public Dictionary<string, object> Target { get; set; }

            /// <summary>Conflict-checked subset of Target (NUMBER excluded only when auto-derived against a blank existing NUMBER).</summary>
            public Dictionary<string, object> Ensured { get; set; }

            /// <summary>Full blank-decoded row overlaid with Target; validated before any write.</summary>
            public Dictionary<string, object> CreationRow { get; set; }

            public DbfRecord Existing { get; set; }

            /// <summary>Live rows matching the target identity key (0, 1, or an ambiguous duplicate set).</summary>
            public List<DbfRecord> Matches { get; set; }
        }

        public ToolResult ProvisionIoDevice(IReadOnlyDictionary<string, object> arguments)
        {
            List<object> argumentIssues = new List<object>();
            string projectName = ReadRequiredName(arguments, "project_name", argumentIssues);
            string presetName = ReadOptionalPresetName(arguments, argumentIssues);
            string ioDeviceName = ReadRequiredName(arguments, "io_device_name", argumentIssues);
            string computerName = ReadRequiredName(arguments, "computer_name", argumentIssues);

            IoDevicePresetDefinition preset = null;
            if (presetName != null && !IoDevicePresetCatalog.TryGet(presetName, out preset))
            {
                argumentIssues.Add(TopologyToolArguments.Issue(
                    "Unknown preset '" + presetName + "' for provision_io_device; available presets are: "
                    + string.Join(", ", IoDevicePresetCatalog.Names)
                    + ". Omit 'preset' to use raw mode for third-party or add-on drivers such as IEC61850, which is not installed in this Citect SCADA PROTDIR.DBF.", "preset"));
            }

            // Absent/null/empty preset selects raw mode (result preset
            // "raw"); an unknown non-empty preset already failed above.
            bool isRaw = presetName == null;
            string presetLabel = preset != null ? preset.Name : "raw";

            int? explicitNumber = null;
            object rawNumber;
            if (arguments.TryGetValue("number", out rawNumber) && rawNumber != null)
            {
                int parsedNumber;
                if (!TopologyToolArguments.TryToInt(rawNumber, out parsedNumber))
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'number' must be an integer.", "number"));
                }
                else if (parsedNumber < 1)
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'number' must be at least 1.", "number"));
                }
                else
                {
                    explicitNumber = parsedNumber;
                }
            }

            Dictionary<string, object> unitOverridesRaw = TopologyToolArguments.OptionalDictionary(arguments, "unit_overrides");
            Dictionary<string, object> boardOverridesRaw = TopologyToolArguments.OptionalDictionary(arguments, "board_overrides");
            Dictionary<string, object> portOverridesRaw = TopologyToolArguments.OptionalDictionary(arguments, "port_overrides");

            if (preset != null && !preset.RequiresBoardPortChain)
            {
                string boardName = TopologyToolArguments.OptionalString(arguments, "board_name");
                if (!string.IsNullOrEmpty(boardName))
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'board_name' must not be supplied for preset '" + preset.Name
                        + "': a memory/disk IO Device is boardless and ensures no Board row.", "board_name"));
                }

                string portName = TopologyToolArguments.OptionalString(arguments, "port_name");
                if (!string.IsNullOrEmpty(portName))
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'port_name' must not be supplied for preset '" + preset.Name
                        + "': a memory/disk IO Device is portless and ensures no Port row; set PORT through unit_overrides only for a classic disk device (PORT=DISKDRV).", "port_name"));
                }

                if (boardOverridesRaw != null && boardOverridesRaw.Count > 0)
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'board_overrides' must not be supplied for preset '" + preset.Name
                        + "': a memory/disk IO Device is boardless and ensures no Board row.", "board_overrides"));
                }

                if (portOverridesRaw != null && portOverridesRaw.Count > 0)
                {
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument 'port_overrides' must not be supplied for preset '" + preset.Name
                        + "': a memory/disk IO Device is portless and ensures no Port row.", "port_overrides"));
                }
            }

            string chainBoardName = null;
            string chainPortName = null;
            bool rawChain = false;
            if (preset != null && preset.RequiresBoardPortChain)
            {
                chainBoardName = ReadRequiredName(arguments, "board_name", argumentIssues);
                chainPortName = ReadRequiredName(arguments, "port_name", argumentIssues);
            }
            else if (isRaw)
            {
                chainBoardName = OptionalTrimmedName(arguments, "board_name");
                chainPortName = OptionalTrimmedName(arguments, "port_name");
                if ((chainBoardName == null) != (chainPortName == null))
                {
                    string missingName = chainBoardName == null ? "board_name" : "port_name";
                    argumentIssues.Add(TopologyToolArguments.Issue(
                        "Argument '" + missingName + "' is required in raw mode when the other Board/Port name is supplied: "
                        + "raw provisioning is either a Board -> Port -> IO Device chain (board_name + port_name) "
                        + "or a standalone IO Device (neither name).", missingName));
                }

                rawChain = chainBoardName != null && chainPortName != null;
                if (!rawChain)
                {
                    if (boardOverridesRaw != null && boardOverridesRaw.Count > 0)
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue(
                            "Argument 'board_overrides' must not be supplied in raw unit-only mode: supply board_name and "
                            + "port_name to provision a Board row as part of a raw chain.", "board_overrides"));
                    }

                    if (portOverridesRaw != null && portOverridesRaw.Count > 0)
                    {
                        argumentIssues.Add(TopologyToolArguments.Issue(
                            "Argument 'port_overrides' must not be supplied in raw unit-only mode: supply board_name and "
                            + "port_name to provision a Port row as part of a raw chain.", "port_overrides"));
                    }
                }
            }

            bool requiresBoardPortChain = rawChain || (preset != null && preset.RequiresBoardPortChain);

            if (argumentIssues.Count > 0)
            {
                Dictionary<string, object> details = new Dictionary<string, object>
                {
                    { "issues", argumentIssues },
                    { "allowed_presets", IoDevicePresetCatalog.Names.Cast<object>().ToList() }
                };
                if (projectName != null)
                {
                    details["project_name"] = projectName;
                }

                details["preset"] = presetName != null ? presetName : "raw";

                throw TopologyToolArguments.Validation(
                    "provision_io_device requires project_name, io_device_name, and computer_name, plus either a preset "
                    + "(with board_name and port_name for Board/Port-chain presets) or raw mode field overrides "
                    + "(unit_overrides, plus board_name/port_name and board/port_overrides for a raw chain); "
                    + "no values were written.",
                    details);
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string projectDirectory = ResolveProjectDirectory(projectName);
                DomainTableDefinition ioDefinition = DomainTableCatalog.Get(DomainTable.IoDevice);
                LoadedTable ioLoaded = LoadTable(projectDirectory, ioDefinition);
                LoadedTable computerLoaded = LoadTable(projectDirectory, DomainTableCatalog.Get(DomainTable.Computer));
                DomainTableDefinition boardDefinition = DomainTableCatalog.Get(DomainTable.Board);
                DomainTableDefinition portDefinition = DomainTableCatalog.Get(DomainTable.Port);
                LoadedTable boardLoaded = null;
                LoadedTable portLoaded = null;
                if (requiresBoardPortChain)
                {
                    boardLoaded = LoadTable(projectDirectory, boardDefinition);
                    portLoaded = LoadTable(projectDirectory, portDefinition);
                }

                List<object> validationIssues = new List<object>();
                List<object> overflowIssues = new List<object>();

                // Preset and override fields must exist in the live
                // headers; overrides are canonicalized to header casing.
                // Identity/link fields are rejected in overrides: the
                // caller names them through computer_name/board_name/
                // port_name/io_device_name/number instead. For a chain
                // preset the IO Device PORT link is likewise owned by
                // port_name; the boardless memory preset keeps allowing a
                // PORT override (classic disk device, PORT=DISKDRV).
                string[] unitRejectedFields = requiresBoardPortChain
                    ? new[] { "SERVER", "NAME", "NUMBER", "PORT" }
                    : new[] { "SERVER", "NAME", "NUMBER" };
                string unitRejectedHint = requiresBoardPortChain
                    ? "use computer_name, io_device_name, port_name, or number instead"
                    : "use computer_name, io_device_name, or number instead";
                Dictionary<string, object> overrides = CanonicalizeIoOverrides(
                    ioLoaded, ioDefinition, unitOverridesRaw, "unit_overrides",
                    unitRejectedFields, unitRejectedHint, validationIssues);

                IReadOnlyDictionary<string, object> unitPresetFields = isRaw
                    ? new Dictionary<string, object>()
                    : preset.UnitFields;
                Dictionary<string, object> target = BuildIoTarget(
                    ioLoaded, ioDefinition, unitPresetFields, overrides, presetLabel, validationIssues);

                string serverField = CanonicalFieldName(ioLoaded, "SERVER");
                string nameField = CanonicalFieldName(ioLoaded, "NAME");
                string numberField = CanonicalFieldName(ioLoaded, "NUMBER");
                target[serverField] = computerName;
                target[nameField] = ioDeviceName;
                if (requiresBoardPortChain)
                {
                    target[CanonicalFieldName(ioLoaded, "PORT")] = chainPortName;
                }

                string targetTuple = KeyTupleFromValues(ioDefinition, target);
                List<DbfRecord> matches = ioLoaded.Table.Records
                    .Where(r => !r.IsDeleted && KeyTupleFromValues(ioDefinition, r.Values) == targetTuple)
                    .ToList();

                Dictionary<string, object> boardTarget = null;
                Dictionary<string, object> portTarget = null;
                List<DbfRecord> boardMatches = new List<DbfRecord>();
                List<DbfRecord> portMatches = new List<DbfRecord>();
                if (requiresBoardPortChain)
                {
                    Dictionary<string, object> boardOverrides = CanonicalizeIoOverrides(
                        boardLoaded, boardDefinition, boardOverridesRaw, "board_overrides",
                        new[] { "SERVER", "NAME" }, "use computer_name or board_name instead", validationIssues);
                    boardTarget = BuildIoTarget(
                        boardLoaded, boardDefinition,
                        isRaw ? new Dictionary<string, object>() : preset.BoardFields,
                        boardOverrides, presetLabel, validationIssues);
                    boardTarget[CanonicalFieldName(boardLoaded, "SERVER")] = computerName;
                    boardTarget[CanonicalFieldName(boardLoaded, "NAME")] = chainBoardName;
                    boardMatches = FindLiveMatches(boardDefinition, boardLoaded, boardTarget);

                    Dictionary<string, object> portOverrides = CanonicalizeIoOverrides(
                        portLoaded, portDefinition, portOverridesRaw, "port_overrides",
                        new[] { "SERVER", "NAME", "BOARD" }, "use computer_name, port_name, or board_name instead", validationIssues);
                    portTarget = BuildIoTarget(
                        portLoaded, portDefinition,
                        isRaw ? new Dictionary<string, object>() : preset.PortFields,
                        portOverrides, presetLabel, validationIssues);
                    portTarget[CanonicalFieldName(portLoaded, "SERVER")] = computerName;
                    portTarget[CanonicalFieldName(portLoaded, "NAME")] = chainPortName;
                    portTarget[CanonicalFieldName(portLoaded, "BOARD")] = chainBoardName;
                    portMatches = FindLiveMatches(portDefinition, portLoaded, portTarget);
                }

                // NUMBER: explicit wins; an existing row's parseable NUMBER
                // is adopted so an identical recall reuses instead of
                // renumbering; otherwise next unused across the Project's
                // units (max parseable NUMBER + 1, starting at 1).
                string numberText;
                bool numberEnsured;
                if (explicitNumber.HasValue)
                {
                    numberText = explicitNumber.Value.ToString(CultureInfo.InvariantCulture);
                    numberEnsured = true;
                }
                else if (matches.Count == 1)
                {
                    string existingNumber = FieldString(matches[0].Values, "NUMBER");
                    int existingParsed;
                    if (int.TryParse(existingNumber, NumberStyles.Integer, CultureInfo.InvariantCulture, out existingParsed))
                    {
                        numberText = existingNumber;
                        numberEnsured = true;
                    }
                    else
                    {
                        numberText = NextUnitNumber(ioLoaded).ToString(CultureInfo.InvariantCulture);
                        numberEnsured = false;
                    }
                }
                else
                {
                    numberText = NextUnitNumber(ioLoaded).ToString(CultureInfo.InvariantCulture);
                    numberEnsured = true;
                }

                target[numberField] = numberText;

                Dictionary<string, object> ensured = new Dictionary<string, object>();
                foreach (KeyValuePair<string, object> entry in target)
                {
                    if (!numberEnsured && string.Equals(entry.Key, numberField, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    ensured[entry.Key] = entry.Value;
                }

                IoDevicePlan plan = MakeIoDevicePlan(ioDefinition, ioLoaded, target, ensured, matches);

                List<IoDevicePlan> plans = new List<IoDevicePlan>();
                IoDevicePlan boardPlan = null;
                IoDevicePlan portPlan = null;
                if (requiresBoardPortChain)
                {
                    boardPlan = MakeIoDevicePlan(boardDefinition, boardLoaded, boardTarget, boardTarget, boardMatches);
                    portPlan = MakeIoDevicePlan(portDefinition, portLoaded, portTarget, portTarget, portMatches);
                    plans.Add(boardPlan);
                    plans.Add(portPlan);
                }

                plans.Add(plan);

                foreach (IoDevicePlan eachPlan in plans)
                {
                    CollectEncodeIssues(eachPlan.Definition, eachPlan.Loaded, eachPlan.CreationRow, overflowIssues, validationIssues);
                }

                if (isRaw)
                {
                    ValidateRawRequiredFields(plans, validationIssues);
                }

                if (requiresBoardPortChain)
                {
                    validationIssues.AddRange(ValidateIoDeviceChainReferences(boardPlan, portPlan, plan, computerLoaded, explicitNumber));
                }
                else
                {
                    validationIssues.AddRange(ValidateIoDeviceReferences(plan, computerLoaded, projectDirectory, explicitNumber));
                }

                List<object> conflicts = new List<object>();
                List<object> conflictIssues = new List<object>();
                foreach (IoDevicePlan eachPlan in plans)
                {
                    ClassifyIoDevicePlan(eachPlan, eachPlan.Matches, presetLabel, conflicts, conflictIssues);
                }

                if (conflicts.Count > 0 || validationIssues.Count > 0 || conflictIssues.Count > 0)
                {
                    List<object> allIssues = new List<object>();
                    allIssues.AddRange(validationIssues);
                    allIssues.AddRange(conflictIssues);
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "preset", presetLabel },
                        { "issues", allIssues },
                        { "conflicts", conflicts }
                    };
                    if (overflowIssues.Count > 0)
                    {
                        List<object> withOverflow = new List<object>(overflowIssues);
                        withOverflow.AddRange(allIssues);
                        details["issues"] = withOverflow;
                        throw new ToolException(
                            ToolErrorCode.FieldOverflow,
                            "One or more provisioned values exceed their DBF width in system ANSI encoding; no values were written.",
                            details);
                    }

                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "IO Device provisioning failed validation or found conflicting existing records; no values were written.",
                        details);
                }

                if (overflowIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.FieldOverflow,
                        "One or more provisioned values exceed their DBF width in system ANSI encoding; no values were written.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "preset", presetLabel },
                            { "issues", overflowIssues },
                            { "conflicts", conflicts }
                        });
                }

                // One snapshot set with a single shared operation_id for
                // every written table (units only for the boardless
                // preset), then atomic swaps + stale .ndx removal per
                // written table. A reused row touches no table.
                List<IoDevicePlan> toCreate = plans.Where(p => p.Existing == null).ToList();
                string operationId = null;
                List<string> backups = new List<string>();
                if (toCreate.Count > 0)
                {
                    operationId = Guid.NewGuid().ToString("N");
                    string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                    List<LoadedTable> affectedTables = new List<LoadedTable>();
                    foreach (IoDevicePlan eachPlan in toCreate)
                    {
                        if (!affectedTables.Contains(eachPlan.Loaded))
                        {
                            affectedTables.Add(eachPlan.Loaded);
                        }
                    }

                    foreach (LoadedTable affected in affectedTables)
                    {
                        backups.Add(BackupTable(projectName, affected, operationId, operationTimestamp));
                    }

                    foreach (IoDevicePlan eachPlan in toCreate)
                    {
                        byte[] raw = eachPlan.Loaded.Table.CreateBlankRecordBytes();
                        foreach (KeyValuePair<string, object> entry in eachPlan.Target)
                        {
                            DbfFieldDefinition field = eachPlan.Loaded.Table.FindField(entry.Key);
                            eachPlan.Loaded.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        eachPlan.Loaded.Table.Records.Add(new DbfRecord(eachPlan.Loaded.Table.Records.Count, false, raw, eachPlan.CreationRow));
                    }

                    foreach (LoadedTable affected in affectedTables)
                    {
                        WriteTableAtomically(affected, projectDirectory);
                        DeleteStaleIndex(projectDirectory, affected.ActualFileName);
                    }
                }

                List<object> created = new List<object>();
                List<object> reused = new List<object>();
                foreach (IoDevicePlan eachPlan in plans)
                {
                    Dictionary<string, object> identifier = new Dictionary<string, object>
                    {
                        { "table", eachPlan.Definition.WireName },
                        { "dbf_file", eachPlan.Loaded.ActualFileName },
                        { "key", KeyDictionary(eachPlan.Definition, eachPlan.Target) }
                    };
                    if (eachPlan.Existing == null)
                    {
                        created.Add(identifier);
                    }
                    else
                    {
                        reused.Add(identifier);
                    }
                }

                string portValue = FieldString(target, "PORT");
                object portReference = portValue.Length == 0 ? null : (object)portValue;
                object boardReference = requiresBoardPortChain ? (object)chainBoardName : null;
                object portNameReference = requiresBoardPortChain ? (object)chainPortName : null;

                // TCPIP single-board safety (ADR-0025 Probe 1/4): a new
                // TYPE=TCPIP, ADDR=0 board beside a different-named
                // TCPIP/0 board on the same server compiles but modal-fails
                // at runtime ("Address 0 already used"). Non-blocking
                // warning only: reusing the same board_name (boardPlan
                // reused) or a custom board ADDR never warns.
                List<string> ioDeviceWarnings = new List<string>();
                if (boardPlan != null && boardPlan.Existing == null && boardLoaded != null)
                {
                    string tcpIpWarning = TcpIpZeroBoardWarning(
                        boardLoaded, computerName, chainBoardName, boardTarget, null);
                    if (tcpIpWarning != null)
                    {
                        ioDeviceWarnings.Add(tcpIpWarning);
                    }
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "preset", presetLabel },
                    { "io_device_name", ioDeviceName },
                    { "computer_name", computerName },
                    { "server", computerName },
                    { "board", boardReference },
                    { "board_name", boardReference },
                    { "port", portReference },
                    { "port_name", portNameReference },
                    { "number", numberText },
                    {
                        "io_device", new Dictionary<string, object>
                        {
                            { "name", ioDeviceName },
                            { "number", numberText },
                            { "server", computerName },
                            { "computer", computerName },
                            { "port", portReference },
                            { "board", boardReference },
                            { "key", KeyDictionary(ioDefinition, target) }
                        }
                    },
                    { "created", created },
                    { "reused", reused },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() },
                    { "warnings", ioDeviceWarnings.Cast<object>().ToList() }
                };
                return ToolResult.Success(data, ioDeviceWarnings);
            }
        }

        /// <summary>
        /// Builds the non-blocking TCPIP/0 board warning when a planned new
        /// <c>TYPE=TCPIP</c>, <c>ADDR=0</c> board would sit beside a
        /// different-named live (or already batch-planned) TCPIP/0 board on
        /// the same server. Returns null when the board is not TCPIP/0, is
        /// being reused under the same name, or no conflicting board exists.
        /// </summary>
        private static string TcpIpZeroBoardWarning(
            LoadedTable boardLoaded,
            string serverName,
            string boardName,
            Dictionary<string, object> boardTarget,
            List<string> plannedTcpIpBoards)
        {
            if (boardTarget == null || string.IsNullOrEmpty(boardName))
            {
                return null;
            }

            if (!ValuesEqual(FieldString(boardTarget, "TYPE"), "TCPIP")
                || !ValuesEqual(FieldString(boardTarget, "ADDR"), "0"))
            {
                return null;
            }

            string existingName = null;

            if (plannedTcpIpBoards != null)
            {
                foreach (string planned in plannedTcpIpBoards)
                {
                    int separator = planned.IndexOf('|');
                    if (separator <= 0)
                    {
                        continue;
                    }

                    string plannedServer = planned.Substring(0, separator);
                    string plannedName = planned.Substring(separator + 1);
                    if (ValuesEqual(plannedServer, serverName) && !ValuesEqual(plannedName, boardName))
                    {
                        existingName = plannedName;
                        break;
                    }
                }
            }

            if (existingName == null && boardLoaded != null)
            {
                foreach (DbfRecord record in boardLoaded.Table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    if (ValuesEqual(FieldString(record.Values, "SERVER"), serverName)
                        && ValuesEqual(FieldString(record.Values, "TYPE"), "TCPIP")
                        && ValuesEqual(FieldString(record.Values, "ADDR"), "0")
                        && !ValuesEqual(FieldString(record.Values, "NAME"), boardName))
                    {
                        existingName = FieldString(record.Values, "NAME");
                        break;
                    }
                }
            }

            if (existingName == null)
            {
                return null;
            }

            return "tcpip_board_address_conflict: Board '" + boardName
                + "' is a new TYPE=TCPIP ADDR=0 board on server '" + serverName
                + "', which already has TCPIP board '" + existingName
                + "' with ADDR=0. Multiple TCPIP boards with Address 0 on one IO Server compile but fail at runtime ('Address 0 already used'); reuse board '"
                + existingName + "' (the same board_name) on this server, or set a distinct board ADDR through board_overrides.";
        }

        /// <summary>
        /// Redundant-pair form of the TCPIP/0 warning: only a board that is
        /// actually being created (no live same-name row and not already
        /// planned in this batch under the same name) can warn, and every
        /// planned TCPIP/0 board is tracked so later pairs in the same
        /// batch see earlier planned boards as conflicts.
        /// </summary>
        private static void CollectTcpIpBoardWarning(
            DomainTableDefinition boardDefinition,
            LoadedTable boardLoaded,
            string serverName,
            string boardName,
            Dictionary<string, object> boardTarget,
            List<string> plannedTcpIpBoards,
            List<string> warnings)
        {
            if (boardTarget == null || string.IsNullOrEmpty(boardName))
            {
                return;
            }

            if (!ValuesEqual(FieldString(boardTarget, "TYPE"), "TCPIP")
                || !ValuesEqual(FieldString(boardTarget, "ADDR"), "0"))
            {
                return;
            }

            bool alreadyPlannedSame = false;
            foreach (string planned in plannedTcpIpBoards)
            {
                int separator = planned.IndexOf('|');
                if (separator > 0
                    && ValuesEqual(planned.Substring(0, separator), serverName)
                    && ValuesEqual(planned.Substring(separator + 1), boardName))
                {
                    alreadyPlannedSame = true;
                    break;
                }
            }

            bool liveSame = false;
            if (boardLoaded != null)
            {
                Dictionary<string, object> probe = new Dictionary<string, object>
                {
                    { "SERVER", serverName },
                    { "NAME", boardName }
                };
                liveSame = FindLiveMatches(boardDefinition, boardLoaded, probe).Count > 0;
            }

            if (!alreadyPlannedSame && !liveSame)
            {
                string warning = TcpIpZeroBoardWarning(boardLoaded, serverName, boardName, boardTarget, plannedTcpIpBoards);
                if (warning != null && !warnings.Contains(warning))
                {
                    warnings.Add(warning);
                }
            }

            if (!alreadyPlannedSame)
            {
                plannedTcpIpBoards.Add(serverName + "|" + boardName);
            }
        }

        /// <summary>
        /// Reads the optional <c>preset</c> argument: absent, null, or blank
        /// selects raw mode (returns null); a non-string records an issue.
        /// </summary>
        private static string ReadOptionalPresetName(
            IReadOnlyDictionary<string, object> arguments,
            List<object> issues)
        {
            object value;
            if (!arguments.TryGetValue("preset", out value) || value == null)
            {
                return null;
            }

            string text = value as string;
            if (text == null)
            {
                issues.Add(TopologyToolArguments.Issue("Argument 'preset' must be a string when supplied.", "preset"));
                return null;
            }

            text = text.Trim();
            return text.Length == 0 ? null : text;
        }

        /// <summary>Optional name argument: absent/null/blank reads as omitted (null).</summary>
        private static string OptionalTrimmedName(IReadOnlyDictionary<string, object> arguments, string name)
        {
            string value = TopologyToolArguments.OptionalString(arguments, name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static string ReadRequiredName(
            IReadOnlyDictionary<string, object> arguments,
            string name,
            List<object> issues)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                issues.Add(TopologyToolArguments.Issue("Argument '" + name + "' is required.", name));
                return null;
            }

            string text = value as string;
            if (text == null)
            {
                issues.Add(TopologyToolArguments.Issue("Argument '" + name + "' must be a string.", name));
                return null;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                issues.Add(TopologyToolArguments.Issue("Argument '" + name + "' must not be empty.", name));
                return null;
            }

            return text.Trim();
        }

        private static string CanonicalFieldName(LoadedTable loaded, string fieldName)
        {
            DbfFieldDefinition field = loaded.Table.FindField(fieldName);
            return field != null ? field.Name : fieldName;
        }

        private static int NextUnitNumber(LoadedTable loaded)
        {
            int max = 0;
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                int parsed;
                if (int.TryParse(FieldString(record.Values, "NUMBER"), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                    && parsed > max)
                {
                    max = parsed;
                }
            }

            return max + 1;
        }

        private static IoDevicePlan MakeIoDevicePlan(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> target,
            Dictionary<string, object> ensured,
            List<DbfRecord> matches)
        {
            Dictionary<string, object> creationRow = loaded.Table.DecodeRecord(loaded.Table.CreateBlankRecordBytes());
            foreach (KeyValuePair<string, object> entry in target)
            {
                creationRow[entry.Key] = entry.Value;
            }

            return new IoDevicePlan
            {
                Definition = definition,
                Loaded = loaded,
                Target = target,
                Ensured = ensured,
                CreationRow = creationRow,
                Existing = matches != null && matches.Count >= 1 ? matches[0] : null,
                Matches = matches ?? new List<DbfRecord>()
            };
        }

        private static List<DbfRecord> FindLiveMatches(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> target)
        {
            string tuple = KeyTupleFromValues(definition, target);
            return loaded.Table.Records
                .Where(r => !r.IsDeleted && KeyTupleFromValues(definition, r.Values) == tuple)
                .ToList();
        }

        /// <summary>
        /// Canonicalizes one overrides object against a live header: unknown
        /// fields, duplicate (case-insensitive) fields, and identity/link
        /// fields listed in <paramref name="rejectedFields"/> become issues
        /// in the shared shape (table/dbf_file/field/message).
        /// </summary>
        private static Dictionary<string, object> CanonicalizeIoOverrides(
            LoadedTable loaded,
            DomainTableDefinition definition,
            Dictionary<string, object> rawOverrides,
            string argumentName,
            string[] rejectedFields,
            string rejectedHint,
            List<object> validationIssues)
        {
            Dictionary<string, object> overrides = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (rawOverrides == null)
            {
                return overrides;
            }

            foreach (KeyValuePair<string, object> entry in rawOverrides)
            {
                DbfFieldDefinition field = loaded.Table.FindField(entry.Key);
                if (field == null)
                {
                    validationIssues.Add(IoProvisionIssue(loaded, definition, entry.Key,
                        "Unknown " + argumentName + " field '" + entry.Key + "' for table '" + definition.WireName + "'."));
                    continue;
                }

                bool rejected = false;
                foreach (string rejectedField in rejectedFields)
                {
                    if (string.Equals(field.Name, rejectedField, StringComparison.OrdinalIgnoreCase))
                    {
                        rejected = true;
                        break;
                    }
                }

                if (rejected)
                {
                    validationIssues.Add(IoProvisionIssue(loaded, definition, field.Name,
                        argumentName + " field '" + field.Name + "' must not be supplied; " + rejectedHint + "."));
                    continue;
                }

                if (overrides.ContainsKey(field.Name))
                {
                    validationIssues.Add(IoProvisionIssue(loaded, definition, field.Name,
                        argumentName + " field '" + field.Name + "' was supplied more than once (case-insensitively)."));
                    continue;
                }

                overrides[field.Name] = entry.Value;
            }

            return overrides;
        }

        /// <summary>
        /// Builds a target row from preset fields overlaid with canonicalized
        /// overrides (overrides win). Preset fields missing from the live
        /// header become issues.
        /// </summary>
        private static Dictionary<string, object> BuildIoTarget(
            LoadedTable loaded,
            DomainTableDefinition definition,
            IReadOnlyDictionary<string, object> presetFields,
            Dictionary<string, object> overrides,
            string presetName,
            List<object> validationIssues)
        {
            Dictionary<string, object> target = new Dictionary<string, object>();
            foreach (KeyValuePair<string, object> entry in presetFields)
            {
                DbfFieldDefinition field = loaded.Table.FindField(entry.Key);
                if (field == null)
                {
                    validationIssues.Add(IoProvisionIssue(loaded, definition, entry.Key,
                        "Preset '" + presetName + "' field '" + entry.Key + "' does not exist in the live '" + definition.WireName + "' header."));
                    continue;
                }

                target[field.Name] = entry.Value;
            }

            foreach (KeyValuePair<string, object> entry in overrides)
            {
                target[entry.Key] = entry.Value;
            }

            return target;
        }

        private static Dictionary<string, object> IoProvisionIssue(
            LoadedTable loaded,
            DomainTableDefinition definition,
            string fieldName,
            string message)
        {
            return new Dictionary<string, object>
            {
                { "table", definition.WireName },
                { "dbf_file", loaded.ActualFileName },
                { "field", fieldName },
                { "message", message }
            };
        }

        private static Dictionary<string, object> ReferenceIssue(
            IoDevicePlan plan,
            string fieldName,
            DomainTableDefinition referencedDefinition,
            Dictionary<string, object> referencedKey,
            string message)
        {
            return new Dictionary<string, object>
            {
                { "table", plan.Definition.WireName },
                { "dbf_file", plan.Loaded.ActualFileName },
                { "key", KeyDictionary(plan.Definition, plan.Target) },
                { "field", fieldName },
                { "referenced_table", referencedDefinition.WireName },
                { "referenced_key", referencedKey },
                { "message", message }
            };
        }

        private static HashSet<string> LiveAndPlannedTuples(IoDevicePlan plan)
        {
            HashSet<string> tuples = new HashSet<string>(StringComparer.Ordinal);
            foreach (DbfRecord record in plan.Loaded.Table.Records)
            {
                if (!record.IsDeleted)
                {
                    tuples.Add(KeyTupleFromValues(plan.Definition, record.Values));
                }
            }

            tuples.Add(KeyTupleFromValues(plan.Definition, plan.Target));
            return tuples;
        }

        /// <summary>
        /// Chain reference validation against existing rows PLUS the planned
        /// Board/Port rows: Board.SERVER and Port.SERVER and IO Device.SERVER
        /// must name an existing Computer, Port.BOARD must name an existing
        /// or planned Board, and IO Device.PORT must name an existing or
        /// planned Port. The explicit-NUMBER uniqueness rule mirrors the
        /// boardless path.
        /// </summary>
        /// <summary>
        /// Raw-mode required fields beyond identity/link/reference checks,
        /// judged on the merged row (planned target, falling back to a
        /// reused existing row's value): a Board needs TYPE, an IO Device
        /// needs PROTOCOL. Preset modes never reach this - their presets
        /// always supply both fields.
        /// </summary>
        private static void ValidateRawRequiredFields(List<IoDevicePlan> plans, List<object> issues)
        {
            foreach (IoDevicePlan plan in plans)
            {
                string requiredField = null;
                string overridesArgument = null;
                if (plan.Definition.Table == DomainTable.Board)
                {
                    requiredField = "TYPE";
                    overridesArgument = "board_overrides";
                }
                else if (plan.Definition.Table == DomainTable.IoDevice)
                {
                    requiredField = "PROTOCOL";
                    overridesArgument = "unit_overrides";
                }

                if (requiredField == null)
                {
                    continue;
                }

                string value = FieldString(plan.Target, requiredField);
                if (value.Length == 0 && plan.Existing != null)
                {
                    value = FieldString(plan.Existing.Values, requiredField);
                }

                if (value.Length == 0)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "table", plan.Definition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", KeyDictionary(plan.Definition, plan.Target) },
                        { "field", requiredField },
                        { "message", "Field '" + requiredField + "' is required in raw provisioning for '" + plan.Definition.WireName
                            + "' record '" + FieldString(plan.Target, "NAME") + "'; supply it through " + overridesArgument + "." }
                    });
                }
            }
        }

        private List<object> ValidateIoDeviceChainReferences(
            IoDevicePlan boardPlan,
            IoDevicePlan portPlan,
            IoDevicePlan unitPlan,
            LoadedTable computerLoaded,
            int? explicitNumber)
        {
            List<object> issues = new List<object>();
            DomainTableDefinition computerDefinition = DomainTableCatalog.Get(DomainTable.Computer);
            HashSet<string> computerTuples = new HashSet<string>(StringComparer.Ordinal);
            foreach (DbfRecord record in computerLoaded.Table.Records)
            {
                if (!record.IsDeleted)
                {
                    computerTuples.Add(KeyTupleFromValues(computerDefinition, record.Values));
                }
            }

            string computerValue = FieldString(unitPlan.Target, "SERVER");
            string computerTuple = KeyTupleFromValues(computerDefinition, new Dictionary<string, object> { { "NAME", computerValue } });
            foreach (IoDevicePlan plan in new[] { boardPlan, portPlan, unitPlan })
            {
                if (!computerTuples.Contains(computerTuple))
                {
                    issues.Add(ReferenceIssue(plan, "SERVER", computerDefinition,
                        new Dictionary<string, object> { { "NAME", computerValue } },
                        "Field 'SERVER' references a 'computer' record that does not exist in the Project."));
                }
            }

            HashSet<string> boardTuples = LiveAndPlannedTuples(boardPlan);
            string portBoardValue = FieldString(portPlan.Target, "BOARD");
            Dictionary<string, object> boardKey = KeyOf(DomainTable.Board, "SERVER", FieldString(portPlan.Target, "SERVER"), "NAME", portBoardValue);
            if (portBoardValue.Length == 0 || !boardTuples.Contains(KeyTupleFromValues(boardPlan.Definition, boardKey)))
            {
                issues.Add(ReferenceIssue(portPlan, "BOARD", boardPlan.Definition, boardKey,
                    "Field 'BOARD' references a 'board' record that does not exist in the Project or the planned batch."));
            }

            HashSet<string> portTuples = LiveAndPlannedTuples(portPlan);
            string unitPortValue = FieldString(unitPlan.Target, "PORT");
            Dictionary<string, object> portKey = KeyOf(DomainTable.Port, "SERVER", FieldString(unitPlan.Target, "SERVER"), "NAME", unitPortValue);
            if (unitPortValue.Length == 0)
            {
                issues.Add(ReferenceIssue(unitPlan, "PORT", portPlan.Definition, portKey,
                    "Field 'PORT' is required and must reference an existing 'port' record."));
            }
            else if (!portTuples.Contains(KeyTupleFromValues(portPlan.Definition, portKey)))
            {
                issues.Add(ReferenceIssue(unitPlan, "PORT", portPlan.Definition, portKey,
                    "Field 'PORT' references a 'port' record that does not exist in the Project or the planned batch."));
            }

            if (explicitNumber.HasValue)
            {
                string targetTuple = KeyTupleFromValues(unitPlan.Definition, unitPlan.Target);
                foreach (DbfRecord record in unitPlan.Loaded.Table.Records)
                {
                    if (record.IsDeleted || KeyTupleFromValues(unitPlan.Definition, record.Values) == targetTuple)
                    {
                        continue;
                    }

                    int parsed;
                    if (int.TryParse(FieldString(record.Values, "NUMBER"), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                        && parsed == explicitNumber.Value)
                    {
                        issues.Add(new Dictionary<string, object>
                        {
                            { "table", unitPlan.Definition.WireName },
                            { "dbf_file", unitPlan.Loaded.ActualFileName },
                            { "key", KeyDictionary(unitPlan.Definition, unitPlan.Target) },
                            { "field", "NUMBER" },
                            { "message", "Field 'NUMBER' value '" + explicitNumber.Value.ToString(CultureInfo.InvariantCulture)
                                + "' is already used by IO Device '" + FieldString(record.Values, "NAME") + "'." }
                        });
                        break;
                    }
                }
            }

            return issues;
        }

        private List<object> ValidateIoDeviceReferences(
            IoDevicePlan plan,
            LoadedTable computerLoaded,
            string projectDirectory,
            int? explicitNumber)
        {
            List<object> issues = new List<object>();
            DomainTableDefinition ioDefinition = plan.Definition;

            // SERVER (= computer_name) must name an existing Computer. This
            // is checked on the live computer table; the provisioned row
            // itself is the only row this batch adds.
            string computerValue = FieldString(plan.Target, "SERVER");
            DomainTableDefinition computerDefinition = DomainTableCatalog.Get(DomainTable.Computer);
            bool computerExists = computerLoaded.Table.Records.Any(r =>
                !r.IsDeleted && ValuesEqual(FieldString(r.Values, "NAME"), computerValue));
            if (!computerExists)
            {
                issues.Add(new Dictionary<string, object>
                {
                    { "table", ioDefinition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", KeyDictionary(ioDefinition, plan.Target) },
                    { "field", "SERVER" },
                    { "referenced_table", computerDefinition.WireName },
                    { "referenced_key", new Dictionary<string, object> { { "NAME", computerValue } } },
                    { "message", "Field 'SERVER' references a 'computer' record that does not exist in the Project." }
                });
            }

            // PORT: blank is exempt only for a MEMORY=TRUE device (the same
            // rule ValidateReferences applies to generic upserts); a
            // non-blank PORT must reference an existing Port on that server.
            string portValue = FieldString(plan.Target, "PORT");
            bool memoryMode = ValuesEqual(FieldString(plan.Target, "MEMORY"), "TRUE");
            if (portValue.Length == 0)
            {
                if (!memoryMode)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "table", ioDefinition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", KeyDictionary(ioDefinition, plan.Target) },
                        { "field", "PORT" },
                        { "referenced_table", "port" },
                        { "message", "Field 'PORT' is required and must reference an existing 'port' record." }
                    });
                }
            }
            else
            {
                DomainTableDefinition portDefinition = DomainTableCatalog.Get(DomainTable.Port);
                LoadedTable portLoaded;
                Dictionary<string, object> portKey = KeyOf(DomainTable.Port, "SERVER", computerValue, "NAME", portValue);
                if (!TryLoadTable(projectDirectory, portDefinition, out portLoaded))
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "table", ioDefinition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", KeyDictionary(ioDefinition, plan.Target) },
                        { "field", "PORT" },
                        { "referenced_table", portDefinition.WireName },
                        { "referenced_key", portKey },
                        { "message", "Referenced table 'port' file was not found in the Project." }
                    });
                }
                else
                {
                    string tuple = KeyTupleFromValues(portDefinition, portKey);
                    bool portExists = portLoaded.Table.Records.Any(r =>
                        !r.IsDeleted && KeyTupleFromValues(portDefinition, r.Values) == tuple);
                    if (!portExists)
                    {
                        issues.Add(new Dictionary<string, object>
                        {
                            { "table", ioDefinition.WireName },
                            { "dbf_file", plan.Loaded.ActualFileName },
                            { "key", KeyDictionary(ioDefinition, plan.Target) },
                            { "field", "PORT" },
                            { "referenced_table", portDefinition.WireName },
                            { "referenced_key", portKey },
                            { "message", "Field 'PORT' references a 'port' record that does not exist in the Project." }
                        });
                    }
                }
            }

            // An explicitly supplied NUMBER must not already belong to a
            // different IO Device (help: the number is unique system-wide
            // unless the device is a redundant copy of itself).
            if (explicitNumber.HasValue)
            {
                string targetTuple = KeyTupleFromValues(ioDefinition, plan.Target);
                foreach (DbfRecord record in plan.Loaded.Table.Records)
                {
                    if (record.IsDeleted || KeyTupleFromValues(ioDefinition, record.Values) == targetTuple)
                    {
                        continue;
                    }

                    int parsed;
                    if (int.TryParse(FieldString(record.Values, "NUMBER"), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                        && parsed == explicitNumber.Value)
                    {
                        issues.Add(new Dictionary<string, object>
                        {
                            { "table", ioDefinition.WireName },
                            { "dbf_file", plan.Loaded.ActualFileName },
                            { "key", KeyDictionary(ioDefinition, plan.Target) },
                            { "field", "NUMBER" },
                            { "message", "Field 'NUMBER' value '" + explicitNumber.Value.ToString(CultureInfo.InvariantCulture)
                                + "' is already used by IO Device '" + FieldString(record.Values, "NAME") + "'." }
                        });
                        break;
                    }
                }
            }

            return issues;
        }

        private void ClassifyIoDevicePlan(
            IoDevicePlan plan,
            List<DbfRecord> matches,
            string presetName,
            List<object> conflicts,
            List<object> conflictIssues)
        {
            if (matches.Count > 1)
            {
                Dictionary<string, object> duplicateEntry = new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", KeyDictionary(plan.Definition, plan.Target) },
                    { "fields", new List<object>() },
                    { "duplicate_count", matches.Count },
                    { "record_indexes", matches.Select(r => (object)r.Index).ToList() },
                    { "message", "Table '" + plan.Definition.WireName + "' already contains duplicate live records for this identity key; provisioning is ambiguous and was refused." }
                };
                conflicts.Add(duplicateEntry);
                conflictIssues.Add(new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", duplicateEntry["key"] },
                    { "field", plan.Definition.IdentityKeyFields[0] },
                    { "message", (string)duplicateEntry["message"] }
                });
                return;
            }

            plan.Existing = matches.Count == 1 ? matches[0] : null;
            if (plan.Existing == null)
            {
                return;
            }

            List<object> fieldConflicts = new List<object>();
            foreach (KeyValuePair<string, object> ensured in plan.Ensured)
            {
                string actual = FieldString(plan.Existing.Values, ensured.Key);
                string expected = TopologyToolArguments.Stringify(ensured.Value).Trim();
                if (!ValuesEqual(actual, expected))
                {
                    fieldConflicts.Add(new Dictionary<string, object>
                    {
                        { "field", ensured.Key },
                        { "expected", expected },
                        { "actual", actual },
                        { "message", "Field '" + ensured.Key + "' on '" + plan.Definition.WireName + "' record '" + FieldString(plan.Target, "NAME")
                            + "' is '" + actual + "' but " + presetName + " provisioning requires '" + expected + "'." }
                    });
                }
            }

            if (fieldConflicts.Count > 0)
            {
                Dictionary<string, object> key = KeyDictionary(plan.Definition, plan.Existing.Values);
                conflicts.Add(new Dictionary<string, object>
                {
                    { "table", plan.Definition.WireName },
                    { "dbf_file", plan.Loaded.ActualFileName },
                    { "key", key },
                    { "fields", fieldConflicts },
                    { "message", "Existing '" + plan.Definition.WireName + "' record differs from the " + presetName + " provisioning values; the whole batch was refused." }
                });
                foreach (Dictionary<string, object> fieldConflict in fieldConflicts.Cast<Dictionary<string, object>>())
                {
                    conflictIssues.Add(new Dictionary<string, object>
                    {
                        { "table", plan.Definition.WireName },
                        { "dbf_file", plan.Loaded.ActualFileName },
                        { "key", key },
                        { "field", fieldConflict["field"] },
                        { "message", (string)fieldConflict["message"] }
                    });
                }
            }
        }

        // ------------------------------------------------------------------
        // Validation of a merged upsert row
        // ------------------------------------------------------------------

        private void ValidateMergedRow(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> merged,
            string projectDirectory)
        {
            List<object> overflowIssues = new List<object>();
            List<object> validationIssues = new List<object>();

            foreach (DbfFieldDefinition field in loaded.Table.Fields)
            {
                object value;
                merged.TryGetValue(field.Name, out value);
                try
                {
                    loaded.Table.EncodeField(field, value);
                }
                catch (DbfFieldEncodeException ex)
                {
                    Dictionary<string, object> issue = new Dictionary<string, object>
                    {
                        { "field", ex.FieldName },
                        { "width", ex.Width },
                        { "kind", ex.Kind == DbfFieldEncodeErrorKind.Overflow
                            ? "field_overflow"
                            : ex.Kind == DbfFieldEncodeErrorKind.UnmappableCharacter ? "unmappable_character" : "type_mismatch" },
                        { "message", ex.Message }
                    };
                    if (ex.ByteLength >= 0)
                    {
                        issue["byte_length"] = ex.ByteLength;
                    }

                    if (ex.Value is string)
                    {
                        issue["value"] = ex.Value;
                    }

                    if (ex.Kind == DbfFieldEncodeErrorKind.Overflow)
                    {
                        overflowIssues.Add(issue);
                    }
                    else
                    {
                        validationIssues.Add(issue);
                    }
                }
            }

            foreach (string keyField in definition.IdentityKeyFields)
            {
                object value;
                merged.TryGetValue(keyField, out value);
                if (TopologyToolArguments.Stringify(value).Trim().Length == 0)
                {
                    validationIssues.Add(TopologyToolArguments.Issue(
                        "Identity key field '" + keyField + "' must be non-empty.", keyField));
                }
            }

            validationIssues.AddRange(ValidateReferences(definition, merged, projectDirectory));

            if (overflowIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.FieldOverflow,
                    "One or more fields exceed their DBF width in system ANSI encoding; no values were written.",
                    new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", loaded.ActualFileName },
                        { "key", KeyDictionary(definition, merged) },
                        { "issues", overflowIssues }
                    });
            }

            if (validationIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "The merged record failed validation; no values were written.",
                    new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", loaded.ActualFileName },
                        { "key", KeyDictionary(definition, merged) },
                        { "issues", validationIssues }
                    });
            }
        }

        private List<object> ValidateReferences(
            DomainTableDefinition definition,
            Dictionary<string, object> merged,
            string projectDirectory)
        {
            List<object> issues = new List<object>();
            Dictionary<DomainTable, ReferenceScan> scans = new Dictionary<DomainTable, ReferenceScan>();

            Func<DomainTable, ReferenceScan> scan = delegate (DomainTable table)
            {
                ReferenceScan existing;
                if (!scans.TryGetValue(table, out existing))
                {
                    existing = ScanReferenceTable(projectDirectory, DomainTableCatalog.Get(table));
                    scans[table] = existing;
                }

                return existing;
            };

            switch (definition.Table)
            {
                case DomainTable.Board:
                    RequireReference(
                        issues, merged, "SERVER", scan, DomainTable.Computer,
                        KeyOf(DomainTable.Computer, "NAME", FieldString(merged, "SERVER")), required: true);
                    break;
                case DomainTable.Port:
                    RequireReference(
                        issues, merged, "SERVER", scan, DomainTable.Computer,
                        KeyOf(DomainTable.Computer, "NAME", FieldString(merged, "SERVER")), required: true);
                    RequireReference(
                        issues, merged, "BOARD", scan, DomainTable.Board,
                        KeyOf(DomainTable.Board, "SERVER", FieldString(merged, "SERVER"), "NAME", FieldString(merged, "BOARD")), required: true);
                    break;
                case DomainTable.IoDevice:
                    RequireReference(
                        issues, merged, "SERVER", scan, DomainTable.Computer,
                        KeyOf(DomainTable.Computer, "NAME", FieldString(merged, "SERVER")), required: true);
                    // MEMORY-mode exemption (narrowly scoped): a device with
                    // MEMORY=TRUE and a blank PORT is a boardless/portless
                    // memory device and needs no Port reference (installed
                    // help, Add an I/O Device: with Memory=TRUE "the Port
                    // Name and Address fields can be left blank"); a
                    // non-blank PORT is still validated, and SERVER above
                    // is always required, so the grandfathered fixture rows
                    // whose SERVER=IOServer names no Computer still fail.
                    string portValue = FieldString(merged, "PORT");
                    bool memoryMode = ValuesEqual(FieldString(merged, "MEMORY"), "TRUE");
                    if (!(memoryMode && portValue.Length == 0))
                    {
                        RequireReference(
                            issues, merged, "PORT", scan, DomainTable.Port,
                            KeyOf(DomainTable.Port, "SERVER", FieldString(merged, "SERVER"), "NAME", FieldString(merged, "PORT")), required: true);
                    }

                    break;
                case DomainTable.AlarmServer:
                case DomainTable.TrendServer:
                case DomainTable.ReportServer:
                    RequireReference(
                        issues, merged, "CLUSTER", scan, DomainTable.Cluster,
                        KeyOf(DomainTable.Cluster, "NAME", FieldString(merged, "CLUSTER")), required: false);
                    break;
            }

            return issues;
        }

        private static void RequireReference(
            List<object> issues,
            Dictionary<string, object> merged,
            string fieldName,
            Func<DomainTable, ReferenceScan> scan,
            DomainTable referencedTable,
            Dictionary<string, object> referencedKey,
            bool required)
        {
            string value = FieldString(merged, fieldName);
            DomainTableDefinition referencedDefinition = DomainTableCatalog.Get(referencedTable);
            if (value.Length == 0)
            {
                if (required)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "field", fieldName },
                        { "referenced_table", referencedDefinition.WireName },
                        { "message", "Field '" + fieldName + "' is required and must reference an existing '" + referencedDefinition.WireName + "' record." }
                    });
                }

                return;
            }

            ReferenceScan referenceScan = scan(referencedTable);
            string tuple = KeyTupleFromValues(referencedDefinition, referencedKey);
            if (!referenceScan.TableFound)
            {
                issues.Add(new Dictionary<string, object>
                {
                    { "field", fieldName },
                    { "referenced_table", referencedDefinition.WireName },
                    { "referenced_key", referencedKey },
                    { "message", "Referenced table '" + referencedDefinition.WireName + "' file was not found in the Project." }
                });
            }
            else if (!referenceScan.KeyTuples.Contains(tuple))
            {
                issues.Add(new Dictionary<string, object>
                {
                    { "field", fieldName },
                    { "referenced_table", referencedDefinition.WireName },
                    { "referenced_key", referencedKey },
                    { "message", "Field '" + fieldName + "' references a '" + referencedDefinition.WireName + "' record that does not exist in the Project." }
                });
            }
        }

        private static Dictionary<string, object> KeyOf(DomainTable table, params string[] fieldValuePairs)
        {
            Dictionary<string, object> key = new Dictionary<string, object>();
            for (int i = 0; i + 1 < fieldValuePairs.Length; i += 2)
            {
                key[fieldValuePairs[i]] = fieldValuePairs[i + 1];
            }

            return key;
        }

        private sealed class ReferenceScan
        {
            public bool TableFound { get; set; }

            public HashSet<string> KeyTuples { get; } = new HashSet<string>(StringComparer.Ordinal);
        }

        private ReferenceScan ScanReferenceTable(string projectDirectory, DomainTableDefinition definition)
        {
            ReferenceScan scan = new ReferenceScan();
            LoadedTable loaded;
            if (!TryLoadTable(projectDirectory, definition, out loaded))
            {
                return scan;
            }

            scan.TableFound = true;
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (!record.IsDeleted)
                {
                    scan.KeyTuples.Add(KeyTupleFromValues(definition, record.Values));
                }
            }

            return scan;
        }

        // ------------------------------------------------------------------
        // Delete closure / dependents
        // ------------------------------------------------------------------

        private sealed class ManifestEntry
        {
            public DomainTable TableEnum { get; set; }

            public string Table { get; set; }

            public string DbfFile { get; set; }

            public Dictionary<string, object> Key { get; set; }

            public int RecordIndex { get; set; }

            public string SortTuple { get; set; }

            public Dictionary<string, object> ToDictionary()
            {
                return new Dictionary<string, object>
                {
                    { "table", Table },
                    { "dbf_file", DbfFile },
                    { "key", Key },
                    { "record_index", RecordIndex }
                };
            }
        }

        private void CollectDeleteClosure(
            DomainTableDefinition definition,
            DbfRecord record,
            string projectDirectory,
            Dictionary<DomainTable, LoadedTable> loadedByTable,
            Dictionary<DomainTable, Dictionary<int, DbfRecord>> toDelete,
            List<ManifestEntry> directDependents,
            bool isTarget)
        {
            Dictionary<int, DbfRecord> forTable;
            if (!toDelete.TryGetValue(definition.Table, out forTable))
            {
                forTable = new Dictionary<int, DbfRecord>();
                toDelete[definition.Table] = forTable;
            }

            if (forTable.ContainsKey(record.Index))
            {
                return;
            }

            forTable[record.Index] = record;

            foreach (ManifestEntry dependent in DirectDependents(definition, record, projectDirectory, loadedByTable))
            {
                if (isTarget)
                {
                    directDependents.Add(dependent);
                }

                DomainTableDefinition dependentDefinition = DomainTableCatalog.Get(dependent.TableEnum);
                LoadedTable dependentLoaded = loadedByTable[dependent.TableEnum];
                DbfRecord dependentRecord = dependentLoaded.Table.Records[dependent.RecordIndex];
                CollectDeleteClosure(dependentDefinition, dependentRecord, projectDirectory, loadedByTable, toDelete, directDependents, isTarget: false);
            }
        }

        private List<ManifestEntry> DirectDependents(
            DomainTableDefinition definition,
            DbfRecord record,
            string projectDirectory,
            Dictionary<DomainTable, LoadedTable> loadedByTable)
        {
            List<ManifestEntry> result = new List<ManifestEntry>();
            switch (definition.Table)
            {
                case DomainTable.Computer:
                    string computer = FieldString(record.Values, "NAME");
                    AddDependents(result, DomainTable.Board, projectDirectory, loadedByTable,
                        row => ValuesEqual(FieldString(row, "SERVER"), computer));
                    AddDependents(result, DomainTable.Port, projectDirectory, loadedByTable,
                        row => ValuesEqual(FieldString(row, "SERVER"), computer));
                    AddDependents(result, DomainTable.IoDevice, projectDirectory, loadedByTable,
                        row => ValuesEqual(FieldString(row, "SERVER"), computer));
                    break;
                case DomainTable.Board:
                    string boardServer = FieldString(record.Values, "SERVER");
                    string boardName = FieldString(record.Values, "NAME");
                    AddDependents(result, DomainTable.Port, projectDirectory, loadedByTable,
                        row => ValuesEqual(FieldString(row, "SERVER"), boardServer) && ValuesEqual(FieldString(row, "BOARD"), boardName));
                    break;
                case DomainTable.Port:
                    string portServer = FieldString(record.Values, "SERVER");
                    string portName = FieldString(record.Values, "NAME");
                    AddDependents(result, DomainTable.IoDevice, projectDirectory, loadedByTable,
                        row => ValuesEqual(FieldString(row, "SERVER"), portServer) && ValuesEqual(FieldString(row, "PORT"), portName));
                    break;
                case DomainTable.Cluster:
                    string cluster = FieldString(record.Values, "NAME");
                    AddDependents(result, DomainTable.AlarmServer, projectDirectory, loadedByTable,
                        row => !string.IsNullOrWhiteSpace(FieldString(row, "CLUSTER")) && ValuesEqual(FieldString(row, "CLUSTER"), cluster));
                    AddDependents(result, DomainTable.TrendServer, projectDirectory, loadedByTable,
                        row => !string.IsNullOrWhiteSpace(FieldString(row, "CLUSTER")) && ValuesEqual(FieldString(row, "CLUSTER"), cluster));
                    AddDependents(result, DomainTable.ReportServer, projectDirectory, loadedByTable,
                        row => !string.IsNullOrWhiteSpace(FieldString(row, "CLUSTER")) && ValuesEqual(FieldString(row, "CLUSTER"), cluster));
                    break;
            }

            return result;
        }

        private void AddDependents(
            List<ManifestEntry> result,
            DomainTable dependentTable,
            string projectDirectory,
            Dictionary<DomainTable, LoadedTable> loadedByTable,
            Func<Dictionary<string, object>, bool> predicate)
        {
            LoadedTable loaded;
            if (!loadedByTable.TryGetValue(dependentTable, out loaded))
            {
                DomainTableDefinition dependentDefinition = DomainTableCatalog.Get(dependentTable);
                if (!TryLoadTable(projectDirectory, dependentDefinition, out loaded))
                {
                    return;
                }

                loadedByTable[dependentTable] = loaded;
            }

            DomainTableDefinition definition = DomainTableCatalog.Get(dependentTable);
            foreach (DbfRecord row in loaded.Table.Records)
            {
                if (row.IsDeleted || !predicate(row.Values))
                {
                    continue;
                }

                result.Add(new ManifestEntry
                {
                    TableEnum = dependentTable,
                    Table = definition.WireName,
                    DbfFile = loaded.ActualFileName,
                    Key = KeyDictionary(definition, row.Values),
                    RecordIndex = row.Index,
                    SortTuple = KeyTupleFromValues(definition, row.Values)
                });
            }
        }

        private List<ManifestEntry> BuildManifest(
            DomainTableDefinition targetDefinition,
            DbfRecord target,
            Dictionary<DomainTable, Dictionary<int, DbfRecord>> toDelete,
            Dictionary<DomainTable, LoadedTable> loadedByTable)
        {
            List<ManifestEntry> entries = new List<ManifestEntry>();
            foreach (KeyValuePair<DomainTable, Dictionary<int, DbfRecord>> pair in toDelete)
            {
                DomainTableDefinition definition = DomainTableCatalog.Get(pair.Key);
                LoadedTable loaded = loadedByTable[pair.Key];
                foreach (DbfRecord record in pair.Value.Values)
                {
                    entries.Add(new ManifestEntry
                    {
                        TableEnum = pair.Key,
                        Table = definition.WireName,
                        DbfFile = loaded.ActualFileName,
                        Key = KeyDictionary(definition, record.Values),
                        RecordIndex = record.Index,
                        SortTuple = KeyTupleFromValues(definition, record.Values)
                    });
                }
            }

            ManifestEntry targetEntry = entries.First(m => m.TableEnum == targetDefinition.Table && m.RecordIndex == target.Index);
            List<ManifestEntry> rest = entries
                .Where(m => !(m.TableEnum == targetDefinition.Table && m.RecordIndex == target.Index))
                .OrderBy(m => m.Table, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.SortTuple, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.RecordIndex)
                .ToList();
            rest.Insert(0, targetEntry);
            return rest;
        }

        // ------------------------------------------------------------------
        // Guards, project resolution, table loading
        // ------------------------------------------------------------------

        private ProjectWriteLock AcquireWriteLockOrThrow(string projectName)
        {
            // (1) System Project write-block (name-based, before any file access).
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

            // (2) Studio Lockout.
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Topology write tools require a host environment, which is not configured.");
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

            // (2b) Runtime Lockout (ticket #19): guard order is system-block
            // -> studio_lockout -> runtime_lockout -> per-Project write lock
            // -> validation -> backup -> swap -> index rebuild.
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

            // (3) Per-Project write lock, fail-fast when held.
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

        private static void ValidateSingleSegmentProjectName(string projectName)
        {
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'project_name' must be a single Project name without path separators.", "project_name"))
                        }
                    }));
            }
        }

        private string ResolveProjectDirectory(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Topology tools require a host environment, which is not configured.");
            }

            string directory = _context.HostEnvironment.ResolveProjectDirectory(projectName);
            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            {
                return directory;
            }

            string userRoot = null;
            ResolvedPath resolvedUserRoot = _context.HostEnvironment.ResolveUserRootPath();
            if (resolvedUserRoot != null)
            {
                userRoot = resolvedUserRoot.Path;
            }

            if (string.IsNullOrWhiteSpace(userRoot))
            {
                userRoot = _context.HostEnvironment.ResolveUserRoot();
            }

            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, projectName);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            throw new ToolException(
                ToolErrorCode.NotFound,
                "Project '" + projectName + "' was not found.",
                new Dictionary<string, object> { { "project_name", projectName } });
        }

        private sealed class LoadedTable
        {
            public DomainTableDefinition Definition { get; set; }

            public string FilePath { get; set; }

            public string ActualFileName { get; set; }

            public DbfTableFile Table { get; set; }
        }

        private LoadedTable LoadTable(string projectDirectory, DomainTableDefinition definition)
        {
            LoadedTable loaded;
            if (!TryLoadTable(projectDirectory, definition, out loaded))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Table '" + definition.WireName + "' (" + definition.CanonicalDbfFileName + ") was not found in the Project.",
                    new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", definition.CanonicalDbfFileName }
                    });
            }

            return loaded;
        }

        private bool TryLoadTable(string projectDirectory, DomainTableDefinition definition, out LoadedTable loaded)
        {
            loaded = null;
            string filePath = FindDbfFile(projectDirectory, definition);
            if (filePath == null)
            {
                return false;
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                throw TopologyToolArguments.Validation(
                    "Table '" + definition.WireName + "' is not a readable dBASE III file: " + ex.Message,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", Path.GetFileName(filePath) },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message)) }
                    }));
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

        private static string FindDbfFile(string projectDirectory, DomainTableDefinition definition)
        {
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return null;
            }

            string expected = definition.CanonicalDbfFileName;
            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetFileName(file), expected, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        private DomainTableDefinition ParseTable(IReadOnlyDictionary<string, object> arguments, bool topologyOnly)
        {
            string raw = TopologyToolArguments.RequireString(arguments, "table");
            DomainTable table;
            if (!DomainTableCatalog.TryParse(raw, out table))
            {
                throw TopologyToolArguments.Validation(
                    "Unknown table '" + raw + "'.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "table", raw },
                        { "allowed_tables", (topologyOnly ? DomainTableCatalog.TopologyWireNames() : DomainTableCatalog.AllWireNames()).Cast<object>().ToList() },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Unknown table '" + raw + "'.", "table")) }
                    }));
            }

            DomainTableDefinition definition = DomainTableCatalog.Get(table);
            if (topologyOnly && !definition.IsTopology)
            {
                throw TopologyToolArguments.Validation(
                    "Table '" + definition.WireName + "' is not a generic Topology table; use its specialized tools.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "allowed_tables", DomainTableCatalog.TopologyWireNames().Cast<object>().ToList() },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Table '" + definition.WireName + "' is not allow-listed for generic Topology tools.", "table"))
                        }
                    }));
            }

            return definition;
        }

        // ------------------------------------------------------------------
        // Backup, atomic write, index invalidation
        // ------------------------------------------------------------------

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
                    // Best-effort temp cleanup; the swapped target is already durable.
                }
            }
        }

        private void DeleteStaleIndex(string projectDirectory, string actualFileName)
        {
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

        // ------------------------------------------------------------------
        // Key / value helpers
        // ------------------------------------------------------------------

        private static Dictionary<string, object> ReadFilterArgument(IReadOnlyDictionary<string, object> arguments)
        {
            object raw;
            if (!arguments.TryGetValue("filter", out raw) || raw == null)
            {
                return null;
            }

            string text = raw as string;
            if (text == null)
            {
                return TopologyToolArguments.OptionalDictionary(arguments, "filter");
            }

            // Also accept "FIELD=value;FIELD2=value2" string filters.
            Dictionary<string, object> filter = new Dictionary<string, object>();
            foreach (string pair in text.Split(';'))
            {
                string trimmed = pair.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                int equals = trimmed.IndexOf('=');
                if (equals <= 0)
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'filter' must be an object or a 'FIELD=value' string.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Filter segment '" + trimmed + "' is not in FIELD=value form.", "filter"))
                            }
                        }));
                }

                filter[trimmed.Substring(0, equals).Trim()] = trimmed.Substring(equals + 1).Trim();
            }

            return filter;
        }

        private static Dictionary<string, object> ReadKeyArgument(
            IReadOnlyDictionary<string, object> arguments,
            DomainTableDefinition definition)
        {
            object raw;
            if (arguments.TryGetValue("key", out raw))
            {
                string text = raw as string;
                if (text != null)
                {
                    // String shorthand is accepted only for single-field identity keys.
                    if (definition.IdentityKeyFields.Count != 1)
                    {
                        throw TopologyToolArguments.Validation(
                            "Argument 'key' must be an object for table '" + definition.WireName + "' because its identity key is composite.",
                            TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                            {
                                { "table", definition.WireName },
                                {
                                    "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                        "Argument 'key' must be an object with fields " + string.Join(", ", definition.IdentityKeyFields) + ".", "key"))
                                }
                            }));
                    }

                    return new Dictionary<string, object> { { definition.IdentityKeyFields[0], text } };
                }
            }

            return TopologyToolArguments.RequireDictionary(arguments, "key");
        }

        private static ToolException ValidationWithIssues(
            DomainTableDefinition definition,
            LoadedTable loaded,
            string projectName,
            List<object> issues)
        {
            return TopologyToolArguments.Validation(
                "The operation failed validation; no values were written.",
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "table", definition.WireName },
                    { "dbf_file", loaded != null ? loaded.ActualFileName : definition.CanonicalDbfFileName },
                    { "project_name", projectName },
                    { "issues", issues }
                }));
        }

        private static ToolException DuplicateKeyException(
            DomainTableDefinition definition,
            LoadedTable loaded,
            Dictionary<string, object> requestedKey,
            List<DbfRecord> matches)
        {
            List<object> duplicates = new List<object>
            {
                new Dictionary<string, object>
                {
                    { "key", KeyDictionary(definition, requestedKey) },
                    { "count", matches.Count },
                    { "record_indexes", matches.Select(r => (object)r.Index).ToList() }
                }
            };
            return new ToolException(
                ToolErrorCode.Duplicate,
                "Table '" + definition.WireName + "' already contains duplicate live records for this identity key; the write is ambiguous and was refused.",
                new Dictionary<string, object>
                {
                    { "table", definition.WireName },
                    { "dbf_file", loaded.ActualFileName },
                    { "key", KeyDictionary(definition, requestedKey) },
                    { "duplicates", duplicates }
                });
        }

        private static List<object> FindDuplicateKeys(DomainTableDefinition definition, IEnumerable<DbfRecord> records)
        {
            Dictionary<string, List<DbfRecord>> groups = new Dictionary<string, List<DbfRecord>>(StringComparer.Ordinal);
            foreach (DbfRecord record in records)
            {
                string tuple = KeyTupleFromValues(definition, record.Values);
                List<DbfRecord> group;
                if (!groups.TryGetValue(tuple, out group))
                {
                    group = new List<DbfRecord>();
                    groups[tuple] = group;
                }

                group.Add(record);
            }

            List<object> duplicates = new List<object>();
            foreach (KeyValuePair<string, List<DbfRecord>> pair in groups.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (pair.Value.Count < 2)
                {
                    continue;
                }

                duplicates.Add(new Dictionary<string, object>
                {
                    { "key", KeyDictionary(definition, pair.Value[0].Values) },
                    { "count", pair.Value.Count },
                    { "record_indexes", pair.Value.Select(r => (object)r.Index).OrderBy(i => i).ToList() }
                });
            }

            return duplicates;
        }

        private static bool MatchesFilter(DbfRecord record, Dictionary<string, object> canonicalFilter)
        {
            foreach (KeyValuePair<string, object> entry in canonicalFilter)
            {
                object rowValue;
                record.Values.TryGetValue(entry.Key, out rowValue);
                string actual = TopologyToolArguments.Stringify(rowValue).Trim();
                string expected = TopologyToolArguments.Stringify(entry.Value).Trim();
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static int CompareRecordsByKey(DomainTableDefinition definition, DbfRecord left, DbfRecord right)
        {
            foreach (string keyField in definition.IdentityKeyFields)
            {
                string a = FieldString(left.Values, keyField);
                string b = FieldString(right.Values, keyField);
                int compared = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                if (compared != 0)
                {
                    return compared;
                }

                compared = string.Compare(a, b, StringComparison.Ordinal);
                if (compared != 0)
                {
                    return compared;
                }
            }

            return 0;
        }

        public static Dictionary<string, object> KeyDictionary(DomainTableDefinition definition, IReadOnlyDictionary<string, object> values)
        {
            Dictionary<string, object> key = new Dictionary<string, object>();
            foreach (string keyField in definition.IdentityKeyFields)
            {
                object value;
                if (values != null && values.TryGetValue(keyField, out value))
                {
                    key[keyField] = value is string ? ((string)value).Trim() : value;
                }
                else
                {
                    key[keyField] = null;
                }
            }

            return key;
        }

        private static string KeyTupleFromValues(DomainTableDefinition definition, IReadOnlyDictionary<string, object> values)
        {
            List<string> parts = new List<string>();
            foreach (string keyField in definition.IdentityKeyFields)
            {
                object value;
                string text = values != null && values.TryGetValue(keyField, out value)
                    ? TopologyToolArguments.Stringify(value).Trim()
                    : string.Empty;
                parts.Add(text.ToUpperInvariant());
            }

            return string.Join(KeySeparator, parts);
        }

        private static string FieldString(IReadOnlyDictionary<string, object> values, string fieldName)
        {
            object value = null;
            if (values == null || !values.TryGetValue(fieldName, out value))
            {
                // Fall back to a case-insensitive lookup for caller dictionaries.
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

        private static bool ValuesEqual(string left, string right)
        {
            return string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}

