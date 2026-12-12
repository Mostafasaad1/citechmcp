using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.References;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Trends
{
    /// <summary>
    /// Project Engineering service behind the V2 trend tools
    /// (<c>list_trends</c>, <c>bulk_upsert_trends</c>, <c>delete_trends</c>;
    /// ticket #22). Reuses the guarded-write pipeline of the Alarm /
    /// Variable Tag services verbatim (system-block -&gt; <b>Studio
    /// Lockout</b> -&gt; <b>Runtime Lockout</b> -&gt; per-Project write lock
    /// -&gt; full in-memory validation -&gt; external <b>Snapshot Backup</b>
    /// -&gt; atomic same-directory swap -&gt; stale <c>.ndx</c> removal +
    /// vendor index rebuild via <see cref="ProjectIndexHelper"/>) and the
    /// recursive <b>Include</b> walk (DFS pre-order, visited set, cycle
    /// stack), including the per-service duplication of those helpers.
    /// Only <c>trend.dbf</c> is loaded for the write itself; reference
    /// tables (cluster/equip/variable) are read-only validation sources
    /// and no other trend-adjacent table is required or written.
    ///
    /// Frozen contracts for this ticket (evidence scanned read-only from
    /// the installed Example project on 2026-12-12; verbatim capture in
    /// <c>tests\CitechMcp.Tests\Fixtures\minimal-project\MANIFEST.txt</c>):
    /// <list type="bullet">
    /// <item><b>Trend identity:</b> <c>NAME</c> alone, project-wide,
    /// matched case-insensitively (caller casing stored). All 298 live
    /// Example NAMEs are distinct ignoring case.</item>
    /// <item><b>Domain mapping (lean, 17 fields):</b> name-&gt;NAME,
    /// cluster-&gt;CLUSTER, expr-&gt;EXPR, trig-&gt;TRIG,
    /// sample_period-&gt;SAMPLEPER, period-&gt;PERIOD, format-&gt;FORMAT,
    /// eng_units-&gt;ENG_UNITS, filename-&gt;FILENAME, type-&gt;TYPE,
    /// equipment-&gt;EQUIP, item-&gt;ITEM, area-&gt;AREA,
    /// comment-&gt;COMMENT, eng_zero-&gt;ENG_ZERO, eng_full-&gt;ENG_FULL,
    /// deadband-&gt;DEADBAND. Widths always come from the live header at
    /// runtime, never hardcoded. SPC/period internals (SPCFLAG, LSL/USL,
    /// SUBGRPSIZE, XDOUBLEBAR, RANGE, SDEVIATION, STORMETHOD, FILES,
    /// TIME) and generation internals (TAGGENLINK, EDITCODE, LINKED,
    /// HISTORIAN, PRIV) are not exposed, as with Variable Tags/Alarms.
    /// <c>type</c> is stored verbatim (shipped values TRN_PERIODIC /
    /// TRN_EVENT); no enum is enforced.</item>
    /// <item><b>Source references:</b> a non-empty <c>expr</c>/<c>trig</c>
    /// that is a plain token (the unified
    /// <see cref="PlainTokenReference"/> rule shared with alarms: an
    /// optional single leading backslash then dot/backslash-separated
    /// identifier segments) must resolve to a live Variable Tag NAME
    /// across the chain, compared ignoring one optional leading
    /// backslash; anything else is expression-shaped and passes with a
    /// non-blocking <c>unresolved_reference</c> envelope warning in the
    /// same string format alarms use, never a false reject.</item>
    /// <item><b>Numeric/time shapes (from the captured fixture):</b>
    /// SAMPLEPER carries colon-shaped (<c>hh:mm:ss</c>) values on 176
    /// rows (157 with two-digit seconds plus 19 rows with a one-digit
    /// seconds part, e.g. <c>00:00:1</c>),
    /// integers on 120 rows (<c>2</c>/<c>5</c>/<c>15</c>) and decimals on
    /// 2 rows (<c>0.100</c>/<c>0.500</c>), so sample_period accepts an
    /// invariant-culture number OR an hh:mm:ss time value (1-2 digit
    /// parts, minutes/seconds &lt;= 59). PERIOD carries only
    /// <c>24:00:00</c> (296 rows) and <c>01:00:00</c> (2), so period
    /// accepts the same number-or-time shapes. DEADBAND and
    /// ENG_ZERO/ENG_FULL are blank on all 298 captured rows; when
    /// non-empty they must parse as invariant-culture numbers. Garbage
    /// values in any of these fields fail the whole batch.</item>
    /// <item><b>Duplicate scope:</b> batch NAME duplicates
    /// (case-insensitive) fail all; a NAME live only in an Include fails
    /// as a duplicate with source projects; a single own live row is the
    /// patch target; multiple own live rows are ambiguous.</item>
    /// </list>
    /// </summary>
    public sealed class TrendService
    {
        /// <summary>Shipped storage format applied to created trends whose lean shape cannot set STORMETHOD (ticket #32, E2140).</summary>
        private const string DefaultStormMethod = "Floating Point (8-byte samples)";

        private const int DefaultLimit = 500;
        private const int MaxLimit = 5000;
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";

        private sealed class DomainField
        {
            public string Domain;
            public string Dbf;
            public bool Numeric;
            public bool NumericOrTime;
        }

        private static readonly DomainField[] TrendFields =
        {
            new DomainField { Domain = "name", Dbf = "NAME" },
            new DomainField { Domain = "cluster", Dbf = "CLUSTER" },
            new DomainField { Domain = "expr", Dbf = "EXPR" },
            new DomainField { Domain = "trig", Dbf = "TRIG" },
            new DomainField { Domain = "sample_period", Dbf = "SAMPLEPER", NumericOrTime = true },
            new DomainField { Domain = "period", Dbf = "PERIOD", NumericOrTime = true },
            new DomainField { Domain = "format", Dbf = "FORMAT" },
            new DomainField { Domain = "eng_units", Dbf = "ENG_UNITS" },
            new DomainField { Domain = "filename", Dbf = "FILENAME" },
            new DomainField { Domain = "type", Dbf = "TYPE" },
            new DomainField { Domain = "equipment", Dbf = "EQUIP" },
            new DomainField { Domain = "item", Dbf = "ITEM" },
            new DomainField { Domain = "area", Dbf = "AREA" },
            new DomainField { Domain = "comment", Dbf = "COMMENT" },
            new DomainField { Domain = "eng_zero", Dbf = "ENG_ZERO", Numeric = true },
            new DomainField { Domain = "eng_full", Dbf = "ENG_FULL", Numeric = true },
            new DomainField { Domain = "deadband", Dbf = "DEADBAND", Numeric = true }
        };

        private static readonly Dictionary<string, DomainField> TrendByName = BuildDomainByName();

        private static Dictionary<string, DomainField> BuildDomainByName()
        {
            Dictionary<string, DomainField> map = new Dictionary<string, DomainField>(StringComparer.OrdinalIgnoreCase);
            foreach (DomainField field in TrendFields)
            {
                map[field.Domain] = field;
            }

            return map;
        }

        private readonly ToolContext _context;

        public TrendService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // list_trends
        // ------------------------------------------------------------------

        private sealed class TrendCandidate
        {
            public int ProjectOrder;
            public string ProjectDisplay;
            public DbfRecord Record;
            public string Name;
        }

        /// <summary>
        /// Searches the own Project plus its recursive <b>Include</b>
        /// chain (DFS order, own Project first) for Trend Tags,
        /// annotated with <c>source_project</c>. Filters are
        /// case-insensitive; <c>name_pattern</c> follows the
        /// <c>query_variable_tags</c> substring/wildcard rule against
        /// NAME and paging/deterministic ordering follow the same
        /// conventions (limit default 500 clamped to 5000, negatives
        /// rejected, sort by chain order then name then record index).
        /// <c>duplicate_in_chain</c> flags a NAME live more than once
        /// anywhere in the chain (computed over all live rows before
        /// filters, as in <c>list_alarms</c>). Broken/circular links
        /// warn, never fail (own table must exist and be readable).
        /// </summary>
        public ToolResult ListTrends(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string namePattern = OptionalFilter(arguments, "name_pattern");
            string cluster = OptionalFilter(arguments, "cluster");
            string equipment = OptionalFilter(arguments, "equipment");
            bool includeDeleted = TopologyToolArguments.GetBool(arguments, "include_deleted", false);
            int limit = TopologyToolArguments.GetInt(arguments, "limit", DefaultLimit);
            int offset = TopologyToolArguments.GetInt(arguments, "offset", 0);
            ValidatePaging(limit, offset, projectName);
            if (limit > MaxLimit)
            {
                limit = MaxLimit;
            }

            ChainResult chain = BuildChain(projectName);
            LoadOwnTrendTable(chain.Own);
            LoadChainTrendTables(chain);

            Dictionary<string, int> liveCountByName = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.TrendTable == null)
                {
                    continue;
                }

                foreach (DbfRecord record in project.TrendTable.Table.Records)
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
                    int count;
                    liveCountByName.TryGetValue(key, out count);
                    liveCountByName[key] = count + 1;
                }
            }

            List<TrendCandidate> candidates = new List<TrendCandidate>();
            foreach (ChainProject project in chain.Projects)
            {
                if (project.TrendTable == null)
                {
                    continue;
                }

                foreach (DbfRecord record in project.TrendTable.Table.Records)
                {
                    if (record.IsDeleted && !includeDeleted)
                    {
                        continue;
                    }

                    string name = FieldString(record.Values, "NAME");
                    if (!MatchesNamePattern(namePattern, name))
                    {
                        continue;
                    }

                    if (cluster != null && !ValuesEqual(FieldString(record.Values, "CLUSTER"), cluster))
                    {
                        continue;
                    }

                    if (equipment != null && !ValuesEqual(FieldString(record.Values, "EQUIP"), equipment))
                    {
                        continue;
                    }

                    candidates.Add(new TrendCandidate
                    {
                        ProjectOrder = project.SearchOrder,
                        ProjectDisplay = project.Name,
                        Record = record,
                        Name = name
                    });
                }
            }

            candidates.Sort(delegate (TrendCandidate left, TrendCandidate right)
            {
                int byProject = left.ProjectOrder.CompareTo(right.ProjectOrder);
                if (byProject != 0)
                {
                    return byProject;
                }

                int byName = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
                if (byName != 0)
                {
                    return byName;
                }

                byName = string.Compare(left.Name, right.Name, StringComparison.Ordinal);
                if (byName != 0)
                {
                    return byName;
                }

                return left.Record.Index.CompareTo(right.Record.Index);
            });

            int totalCount = candidates.Count;
            List<TrendCandidate> page = candidates.Skip(offset).Take(limit).ToList();

            List<object> trends = new List<object>();
            foreach (TrendCandidate candidate in page)
            {
                int liveCount;
                bool duplicate = candidate.Name.Length > 0
                    && liveCountByName.TryGetValue(candidate.Name.ToUpperInvariant(), out liveCount)
                    && liveCount > 1;
                trends.Add(BuildTrendRow(candidate.Record.Values, candidate.ProjectDisplay,
                    duplicate, includeDeleted, candidate.Record.IsDeleted));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "trends", trends },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "include_deleted", includeDeleted },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, chain.Warnings);
        }

        private static Dictionary<string, object> BuildTrendRow(
            IReadOnlyDictionary<string, object> values,
            string sourceProject,
            bool duplicateInChain,
            bool showDeleted,
            bool isDeleted)
        {
            Dictionary<string, object> row = new Dictionary<string, object>();
            foreach (DomainField field in TrendFields)
            {
                row[field.Domain] = FieldString(values, field.Dbf);
            }

            row["source_project"] = sourceProject;
            row["duplicate_in_chain"] = duplicateInChain;
            if (showDeleted)
            {
                row["deleted"] = isDeleted;
            }

            return row;
        }

        // ------------------------------------------------------------------
        // bulk_upsert_trends
        // ------------------------------------------------------------------

        private sealed class TrendPlan
        {
            public int RowIndex;
            public string Name;
            public string NameKey;
            public Dictionary<string, object> PatchByDomain;
            public Dictionary<string, string> StorageByHeaderField;
            public Dictionary<string, object> Merged;
            public DbfRecord Existing;
        }

        /// <summary>
        /// Atomic fail-all bulk upsert over <c>trend.dbf</c> (identity
        /// <c>NAME</c>, case-insensitive, caller casing stored) with
        /// patch semantics on merged rows. Every merged row is validated
        /// before any write: NAME required and within its live-header
        /// width; cluster/equipment existence across the chain when
        /// non-empty; plain-token <c>expr</c>/<c>trig</c> resolution to
        /// live Variable Tags across the chain (expression-shaped values
        /// collect non-blocking warnings); sample_period/period
        /// number-or-hh:mm:ss shapes; deadband/eng_zero/eng_full numeric
        /// shapes; ANSI byte widths against the live header. Logical
        /// deletes do not match: re-supplying a deleted NAME takes the
        /// create path. Batch duplicates and include-only duplicates
        /// fail the whole batch with no writes.
        /// </summary>
        public ToolResult BulkUpsertTrends(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<object> rawTrends = RequireArray(arguments, "trends");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                LoadedTable own = LoadOwnTrendTable(chain.Own);
                LoadChainTrendTables(chain);
                ReferenceSets references = BuildReferenceSets(chain);
                Dictionary<string, List<string>> includeSourcesByName = BuildTrendIncludeSources(chain);

                List<object> validationIssues = new List<object>();
                List<object> overflowIssues = new List<object>();
                List<object> duplicateIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<string> expressionWarnings = new List<string>();
                List<TrendPlan> plans = new List<TrendPlan>();

                Dictionary<string, List<int>> batchRowsByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> batchDisplayByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int rowIndex = 0; rowIndex < rawTrends.Count; rowIndex++)
                {
                    TrendPlan plan = new TrendPlan
                    {
                        RowIndex = rowIndex,
                        Name = string.Empty,
                        NameKey = string.Empty,
                        PatchByDomain = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                        StorageByHeaderField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Existing = null
                    };
                    plans.Add(plan);

                    Dictionary<string, object> rowObject = TopologyToolArguments.AsDictionary(rawTrends[rowIndex]);
                    if (rowObject == null)
                    {
                        validationIssues.Add(TrendIssue(rowIndex, null, "trends", null,
                            "trends[" + rowIndex + "] must be an object of Trend fields."));
                        continue;
                    }

                    foreach (KeyValuePair<string, object> entry in rowObject)
                    {
                        string suppliedKey = (entry.Key ?? string.Empty).Trim();
                        DomainField domainField;
                        if (!TrendByName.TryGetValue(suppliedKey, out domainField))
                        {
                            string displayForUnknown = plan.Name.Length > 0 ? plan.Name : ExtractName(rowObject);
                            validationIssues.Add(TrendIssue(rowIndex, displayForUnknown, suppliedKey, null,
                                "Unknown Trend field '" + entry.Key + "'; allowed fields are: "
                                + string.Join(", ", TrendFields.Select(f => f.Domain)) + "."));
                            continue;
                        }

                        if (plan.PatchByDomain.ContainsKey(domainField.Domain))
                        {
                            validationIssues.Add(TrendIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                                "Field '" + domainField.Domain + "' was supplied more than once (case-insensitively)."));
                            continue;
                        }

                        plan.PatchByDomain[domainField.Domain] = entry.Value;
                    }

                    foreach (DomainField domainField in TrendFields)
                    {
                        object rawValue;
                        if (!plan.PatchByDomain.TryGetValue(domainField.Domain, out rawValue))
                        {
                            continue;
                        }

                        string storage;
                        if (!TryConvertTrendValue(domainField, rawValue, rowIndex, plan, validationIssues, out storage))
                        {
                            continue;
                        }

                        DbfFieldDefinition headerField = own.Table.FindField(domainField.Dbf);
                        string headerName = headerField != null ? headerField.Name : domainField.Dbf;
                        if (domainField.Domain == "name")
                        {
                            storage = storage.Trim();
                            plan.Name = storage;
                        }

                        plan.StorageByHeaderField[headerName] = storage;
                    }

                    if (!plan.PatchByDomain.ContainsKey("name"))
                    {
                        validationIssues.Add(TrendIssue(rowIndex, null, "name", "NAME",
                            "Trend field 'name' is required for every row."));
                    }
                    else if (plan.Name.Length == 0)
                    {
                        validationIssues.Add(TrendIssue(rowIndex, plan.Name, "name", "NAME",
                            "Trend field 'name' must be non-empty."));
                    }

                    plan.NameKey = plan.Name.ToUpperInvariant();

                    if (plan.Name.Length > 0)
                    {
                        List<int> rowsForName;
                        if (!batchRowsByName.TryGetValue(plan.NameKey, out rowsForName))
                        {
                            rowsForName = new List<int>();
                            batchRowsByName[plan.NameKey] = rowsForName;
                            batchDisplayByName[plan.NameKey] = plan.Name;
                        }

                        rowsForName.Add(rowIndex);
                    }

                    List<DbfRecord> ownMatches = new List<DbfRecord>();
                    if (plan.Name.Length > 0)
                    {
                        foreach (DbfRecord record in own.Table.Records)
                        {
                            if (!record.IsDeleted
                                && string.Equals(FieldString(record.Values, "NAME"), plan.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                ownMatches.Add(record);
                            }
                        }
                    }

                    if (ownMatches.Count > 1)
                    {
                        duplicateEntries.Add(new Dictionary<string, object>
                        {
                            { "kind", "own_duplicate" },
                            { "name", plan.Name },
                            { "row_index", rowIndex },
                            { "count", ownMatches.Count },
                            { "record_indexes", ownMatches.Select(r => (object)r.Index).ToList() }
                        });
                        duplicateIssues.Add(TrendIssue(rowIndex, plan.Name, "name", "NAME",
                            "Trend '" + plan.Name + "' matches " + ownMatches.Count
                            + " live rows in the own Project; the patch target is ambiguous."));
                    }
                    else if (ownMatches.Count == 1)
                    {
                        plan.Existing = ownMatches[0];
                    }
                    else if (plan.Name.Length > 0)
                    {
                        List<string> includeSources;
                        if (includeSourcesByName.TryGetValue(plan.Name, out includeSources) && includeSources.Count > 0)
                        {
                            duplicateEntries.Add(new Dictionary<string, object>
                            {
                                { "kind", "include_duplicate" },
                                { "name", plan.Name },
                                { "row_index", rowIndex },
                                { "source_projects", includeSources.Cast<object>().ToList() }
                            });
                            duplicateIssues.Add(TrendIssue(rowIndex, plan.Name, "name", "NAME",
                                "Trend '" + plan.Name + "' already exists live in Include Project(s) "
                                + string.Join(", ", includeSources) + "; creating it in '" + chain.Own.Name
                                + "' would shadow the Include row."));
                        }
                    }

                    Dictionary<string, object> merged = new Dictionary<string, object>();
                    if (plan.Existing != null)
                    {
                        foreach (DbfFieldDefinition field in own.Table.Fields)
                        {
                            object existingValue;
                            plan.Existing.Values.TryGetValue(field.Name, out existingValue);
                            merged[field.Name] = existingValue;
                        }
                    }
                    else
                    {
                        merged = own.Table.DecodeRecord(own.Table.CreateBlankRecordBytes());

                        // Ticket #32 live evidence: the compiler rejects a
                        // trend record whose STORMETHOD is blank (E2140
                        // "The Storage Method is not defined"), and the
                        // lean domain shape deliberately does not expose
                        // STORMETHOD, so a tool-created trend could never
                        // compile. Default it on CREATE only (patches keep
                        // the existing value) to the majority shipped
                        // storage format from the captured fixture.
                        DbfFieldDefinition stormethodField = own.Table.FindField("STORMETHOD");
                        if (stormethodField != null
                            && Encoding.GetEncoding(1252).GetByteCount(DefaultStormMethod) <= stormethodField.Width)
                        {
                            merged["STORMETHOD"] = DefaultStormMethod;
                        }
                    }

                    foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                    {
                        merged[entry.Key] = entry.Value;
                    }

                    plan.Merged = merged;

                    // --- Semantic validation of the merged row -------------
                    string mergedCluster = FieldString(merged, "CLUSTER");
                    if (mergedCluster.Length > 0 && !references.ClusterNamesUpper.Contains(mergedCluster.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = TrendIssue(rowIndex, plan.Name, "cluster", "CLUSTER",
                            "Field 'cluster' references Cluster '" + mergedCluster + "', which does not exist as a live cluster row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "cluster";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedCluster } };
                        validationIssues.Add(issue);
                    }

                    string mergedEquipment = FieldString(merged, "EQUIP");
                    if (mergedEquipment.Length > 0 && !references.EquipmentNamesUpper.Contains(mergedEquipment.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = TrendIssue(rowIndex, plan.Name, "equipment", "EQUIP",
                            "Field 'equipment' references Equipment '" + mergedEquipment + "', which does not exist as a live equip row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "equipment";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedEquipment } };
                        validationIssues.Add(issue);
                    }

                    ValidateSourceReference(plan, "expr", "EXPR", merged, references, validationIssues, expressionWarnings);
                    ValidateSourceReference(plan, "trig", "TRIG", merged, references, validationIssues, expressionWarnings);
                    ValidateDurationField(plan, "sample_period", "SAMPLEPER", merged, validationIssues);
                    ValidateDurationField(plan, "period", "PERIOD", merged, validationIssues);
                    ValidateNumericTrendField(plan, "deadband", "DEADBAND", merged, validationIssues);
                    ValidateNumericTrendField(plan, "eng_zero", "ENG_ZERO", merged, validationIssues);
                    ValidateNumericTrendField(plan, "eng_full", "ENG_FULL", merged, validationIssues);

                    CollectWidthIssues(own, plan.StorageByHeaderField, rowIndex, plan.Name,
                        "Trend.dbf", overflowIssues, validationIssues);
                }

                foreach (KeyValuePair<string, List<int>> pair in batchRowsByName)
                {
                    if (pair.Value.Count < 2)
                    {
                        continue;
                    }

                    string display = batchDisplayByName[pair.Key];
                    duplicateEntries.Add(new Dictionary<string, object>
                    {
                        { "kind", "batch_duplicate" },
                        { "name", display },
                        { "row_indexes", pair.Value.Cast<object>().ToList() }
                    });
                    foreach (int dupIndex in pair.Value.Skip(1))
                    {
                        duplicateIssues.Add(TrendIssue(dupIndex, display, "name", "NAME",
                            "Trend name '" + display + "' appears more than once in the batch (rows "
                            + string.Join(", ", pair.Value) + ", case-insensitive)."));
                    }
                }

                ThrowBulkErrors(chain.Own.Name, own,
                    DomainTableCatalog.Get(DomainTable.Trend).WireName, "trend.dbf",
                    "Trend", overflowIssues, duplicateIssues, validationIssues, duplicateEntries);

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(chain.Own.Name, own, operationId, operationTimestamp)
                };

                List<object> created = new List<object>();
                List<object> updated = new List<object>();
                foreach (TrendPlan plan in plans)
                {
                    if (plan.Existing != null)
                    {
                        byte[] raw = (byte[])plan.Existing.RawBytes.Clone();
                        foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                        {
                            DbfFieldDefinition field = own.Table.FindField(entry.Key);
                            own.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        plan.Existing.RawBytes = raw;
                        plan.Existing.Values = plan.Merged;
                        updated.Add(plan.Name);
                    }
                    else
                    {
                        byte[] raw = own.Table.CreateBlankRecordBytes();
                        foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                        {
                            DbfFieldDefinition field = own.Table.FindField(entry.Key);
                            own.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        // The create-time STORMETHOD default lives only
                        // in plan.Merged (not in StorageByHeaderField);
                        // write it into the raw record bytes as well.
                        DbfFieldDefinition stormethodField = own.Table.FindField("STORMETHOD");
                        string stormethod = FieldString(plan.Merged, "STORMETHOD");
                        if (stormethodField != null && stormethod.Length > 0)
                        {
                            own.Table.ApplyFieldValue(raw, stormethodField, stormethod);
                        }

                        own.Table.Records.Add(new DbfRecord(own.Table.Records.Count, false, raw, plan.Merged));
                        created.Add(plan.Name);
                    }
                }

                WriteTableAtomically(own, chain.Own.Directory);
                DeleteStaleIndex(chain.Own.Directory, own.ActualFileName);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", chain.Own.Name },
                    { "table", DomainTableCatalog.Get(DomainTable.Trend).WireName },
                    { "dbf_file", own.ActualFileName },
                    { "operation_id", operationId },
                    { "created", created },
                    { "updated", updated },
                    { "created_count", created.Count },
                    { "updated_count", updated.Count },
                    { "backups", backups.Cast<object>().ToList() }
                };
                List<string> warnings = new List<string>(chain.Warnings);
                warnings.AddRange(expressionWarnings);
                return ToolResult.Success(data, warnings);
            }
        }

        private Dictionary<string, List<string>> BuildTrendIncludeSources(ChainResult chain)
        {
            Dictionary<string, List<string>> sources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn || project.TrendTable == null)
                {
                    continue;
                }

                HashSet<string> seenInProject = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DbfRecord record in project.TrendTable.Table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string liveName = FieldString(record.Values, "NAME");
                    if (liveName.Length == 0 || !seenInProject.Add(liveName))
                    {
                        continue;
                    }

                    List<string> list;
                    if (!sources.TryGetValue(liveName, out list))
                    {
                        list = new List<string>();
                        sources[liveName] = list;
                    }

                    list.Add(project.Name);
                }
            }

            return sources;
        }

        private static bool TryConvertTrendValue(
            DomainField domainField,
            object rawValue,
            int rowIndex,
            TrendPlan plan,
            List<object> validationIssues,
            out string storage)
        {
            storage = null;
            if (rawValue == null)
            {
                storage = string.Empty;
                return true;
            }

            string asText = rawValue as string;
            if (asText != null)
            {
                storage = asText;
                return true;
            }

            if ((domainField.Numeric || domainField.NumericOrTime) && IsNumericValue(rawValue))
            {
                storage = TopologyToolArguments.Stringify(rawValue);
                return true;
            }

            validationIssues.Add(TrendIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                "Field '" + domainField.Domain + "' must be " + ((domainField.Numeric || domainField.NumericOrTime)
                    ? "a string, number, or null."
                    : "a string or null.")));
            return false;
        }

        private static void ValidateSourceReference(
            TrendPlan plan,
            string domainField,
            string dbfField,
            Dictionary<string, object> merged,
            ReferenceSets references,
            List<object> validationIssues,
            List<string> expressionWarnings)
        {
            string value = FieldString(merged, dbfField);
            if (value.Length == 0)
            {
                return;
            }

            if (PlainTokenReference.IsPlainToken(value))
            {
                string normalized = PlainTokenReference.StripLeadingBackslash(value);
                if (!references.VariableTagNamesUpper.Contains(normalized.ToUpperInvariant()))
                {
                    Dictionary<string, object> issue = TrendIssue(plan.RowIndex, plan.Name, domainField, dbfField,
                        "Field '" + domainField + "' value '" + value + "' is a plain-token reference that does not resolve"
                        + " to a live Variable Tag NAME in the Project or its Include chain.");
                    issue["referenced_table"] = "variable_tags";
                    issue["referenced_key"] = new Dictionary<string, object> { { "NAME", value } };
                    validationIssues.Add(issue);
                }

                return;
            }

            expressionWarnings.Add(
                "unresolved_reference: trends[" + plan.RowIndex + "] trend '" + plan.Name + "' field '" + domainField
                + "' value '" + value + "' is expression-shaped and was not resolved against live Variable Tags (non-blocking).");
        }

        private static void ValidateDurationField(
            TrendPlan plan,
            string domainField,
            string dbfField,
            Dictionary<string, object> merged,
            List<object> validationIssues)
        {
            string value = FieldString(merged, dbfField);
            if (value.Length == 0)
            {
                return;
            }

            double parsed;
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            {
                return;
            }

            if (IsTrendTimeShape(value))
            {
                return;
            }

            validationIssues.Add(TrendIssue(plan.RowIndex, plan.Name, domainField, dbfField,
                "Field '" + domainField + "' value '" + value + "' must be a number (invariant culture)"
                + " or an hh:mm:ss time value when non-empty."));
        }

        private static void ValidateNumericTrendField(
            TrendPlan plan,
            string domainField,
            string dbfField,
            Dictionary<string, object> merged,
            List<object> validationIssues)
        {
            string value = FieldString(merged, dbfField);
            if (value.Length == 0)
            {
                return;
            }

            double parsed;
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            {
                return;
            }

            validationIssues.Add(TrendIssue(plan.RowIndex, plan.Name, domainField, dbfField,
                "Field '" + domainField + "' value '" + value + "' must be a number (invariant culture) when non-empty."));
        }

        /// <summary>
        /// Shipped hh:mm:ss shape: three colon-separated numeric parts,
        /// each 1-2 digits (captured rows include the one-digit-seconds
        /// <c>00:00:1</c>), with minutes and seconds at most 59. Hours
        /// are unbounded within two digits (captured PERIOD is
        /// <c>24:00:00</c>).
        /// </summary>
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

        // ------------------------------------------------------------------
        // delete_trends
        // ------------------------------------------------------------------

        /// <summary>
        /// Logical deletes of trends in the own Project only,
        /// all-or-nothing, with no <c>force</c> parameter (leaf records:
        /// nothing depends on a trend row in the DBF domain). Every name
        /// must match exactly one live own-Project row; multiple matches
        /// fail as ambiguous and missing names fail (<c>not_found</c>
        /// listing them) before any write. The trend table is backed up
        /// under the single <c>operation_id</c> before any swap or index
        /// rebuild.
        /// </summary>
        public ToolResult DeleteTrends(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<string> names = RequireNamesArray(arguments);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string ownDirectory;
                string ownDisplayName;
                RegistryInfo registry = LoadRegistryOrNull();
                ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);

                LoadedTable own = LoadOwnTrendTable(ownDirectory, ownDisplayName);

                List<string> missing = new List<string>();
                List<object> duplicateIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<DbfRecord> targets = new List<DbfRecord>();
                List<string> deletedNames = new List<string>();

                foreach (string name in names)
                {
                    List<DbfRecord> matches = own.Table.Records
                        .Where(r => !r.IsDeleted
                            && string.Equals(FieldString(r.Values, "NAME"), name, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (matches.Count == 0)
                    {
                        missing.Add(name);
                        continue;
                    }

                    if (matches.Count > 1)
                    {
                        duplicateEntries.Add(new Dictionary<string, object>
                        {
                            { "name", name },
                            { "count", matches.Count },
                            { "record_indexes", matches.Select(r => (object)r.Index).ToList() }
                        });
                        duplicateIssues.Add(TopologyToolArguments.Issue(
                            "Trend '" + name + "' matches " + matches.Count
                            + " live rows in the own Project; deletion is ambiguous.", "names"));
                        continue;
                    }

                    targets.Add(matches[0]);
                    deletedNames.Add(FieldString(matches[0].Values, "NAME"));
                }

                DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Trend);

                if (duplicateIssues.Count > 0)
                {
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", definition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "issues", duplicateIssues },
                        { "duplicates", duplicateEntries }
                    };
                    throw new ToolException(
                        ToolErrorCode.Duplicate,
                        own.ActualFileName + " already contains duplicate live records for one or more requested names; no values were deleted.",
                        details);
                }

                if (missing.Count > 0)
                {
                    List<object> issues = missing.Select(n => (object)TopologyToolArguments.Issue(
                        "Trend '" + n + "' is not a live trend row in Project '" + ownDisplayName + "'.", "names")).ToList();
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", definition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "names", names.Cast<object>().ToList() },
                        { "missing_names", missing.Cast<object>().ToList() },
                        { "issues", issues }
                    };
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "One or more Trend(s) are not live trend rows in the own Project; no values were deleted.",
                        details);
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(ownDisplayName, own, operationId, operationTimestamp)
                };

                foreach (DbfRecord target in targets)
                {
                    byte[] raw = (byte[])target.RawBytes.Clone();
                    DbfTableFile.SetRecordDeleted(raw, true);
                    target.RawBytes = raw;
                    target.IsDeleted = true;
                }

                WriteTableAtomically(own, ownDirectory);
                DeleteStaleIndex(ownDirectory, own.ActualFileName);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", ownDisplayName },
                    { "table", definition.WireName },
                    { "dbf_file", own.ActualFileName },
                    { "operation_id", operationId },
                    { "deleted", deletedNames.Cast<object>().ToList() },
                    { "deleted_count", deletedNames.Count },
                    { "backups", backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // Bulk helpers
        // ------------------------------------------------------------------

        private static void ThrowBulkErrors(
            string projectName,
            LoadedTable own,
            string wireName,
            string fallbackDbfFile,
            string noun,
            List<object> overflowIssues,
            List<object> duplicateIssues,
            List<object> validationIssues,
            List<object> duplicateEntries)
        {
            if (overflowIssues.Count > 0)
            {
                List<object> allIssues = new List<object>(overflowIssues);
                allIssues.AddRange(validationIssues);
                allIssues.AddRange(duplicateIssues);
                throw new ToolException(
                    ToolErrorCode.FieldOverflow,
                    "One or more " + noun + " values exceed their DBF width in system ANSI encoding; no values were written.",
                    BulkDetails(projectName, own, wireName, fallbackDbfFile, allIssues,
                        duplicateEntries.Count > 0 ? duplicateEntries : null));
            }

            if (duplicateIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.Duplicate,
                    "The " + noun + " batch contains duplicate trend name(s); no values were written.",
                    BulkDetails(projectName, own, wireName, fallbackDbfFile, duplicateIssues, duplicateEntries));
            }

            if (validationIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    noun + " batch failed validation; no values were written.",
                    BulkDetails(projectName, own, wireName, fallbackDbfFile, validationIssues, null));
            }
        }

        private static Dictionary<string, object> BulkDetails(
            string projectName,
            LoadedTable own,
            string wireName,
            string fallbackDbfFile,
            List<object> issues,
            List<object> duplicateEntries)
        {
            Dictionary<string, object> details = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "table", wireName },
                { "dbf_file", own != null ? own.ActualFileName : fallbackDbfFile },
                { "issues", issues }
            };
            if (duplicateEntries != null && duplicateEntries.Count > 0)
            {
                details["duplicates"] = duplicateEntries;
            }

            return details;
        }

        private static Dictionary<string, object> TrendIssue(
            int rowIndex,
            string name,
            string domainField,
            string dbfField,
            string message)
        {
            Dictionary<string, object> issue = new Dictionary<string, object>
            {
                { "row_index", rowIndex },
                { "name", name },
                { "message", message }
            };
            if (domainField != null)
            {
                issue["field"] = domainField;
            }

            if (dbfField != null)
            {
                issue["dbf_field"] = dbfField;
            }

            return issue;
        }

        private static void CollectWidthIssues(
            LoadedTable own,
            Dictionary<string, string> storageByHeaderField,
            int rowIndex,
            string planName,
            string dbfDisplayName,
            List<object> overflowIssues,
            List<object> validationIssues)
        {
            foreach (KeyValuePair<string, string> entry in storageByHeaderField)
            {
                DbfFieldDefinition headerField = own.Table.FindField(entry.Key);
                if (headerField == null)
                {
                    DomainField domainField = DomainFieldForDbf(entry.Key);
                    validationIssues.Add(TrendIssue(rowIndex, planName,
                        domainField != null ? domainField.Domain : entry.Key, entry.Key,
                        "DBF field '" + entry.Key + "' does not exist in the live " + dbfDisplayName + " header."));
                    continue;
                }

                try
                {
                    own.Table.EncodeField(headerField, entry.Value);
                }
                catch (DbfFieldEncodeException ex)
                {
                    DomainField domainField = DomainFieldForDbf(headerField.Name);
                    Dictionary<string, object> issue = TrendIssue(rowIndex, planName,
                        domainField != null ? domainField.Domain : headerField.Name, headerField.Name, ex.Message);
                    issue["width"] = ex.Width;
                    issue["kind"] = ex.Kind == DbfFieldEncodeErrorKind.Overflow
                        ? "field_overflow"
                        : ex.Kind == DbfFieldEncodeErrorKind.UnmappableCharacter ? "unmappable_character" : "type_mismatch";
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

        private static DomainField DomainFieldForDbf(string dbfField)
        {
            foreach (DomainField field in TrendFields)
            {
                if (field.Dbf != null && string.Equals(field.Dbf, dbfField, StringComparison.OrdinalIgnoreCase))
                {
                    return field;
                }
            }

            return null;
        }

        private static string ExtractName(Dictionary<string, object> rowObject)
        {
            foreach (KeyValuePair<string, object> entry in rowObject)
            {
                if (string.Equals((entry.Key ?? string.Empty).Trim(), "name", StringComparison.OrdinalIgnoreCase))
                {
                    string text = entry.Value as string;
                    return text != null ? text.Trim() : string.Empty;
                }
            }

            return string.Empty;
        }

        private static bool IsNumericValue(object value)
        {
            return value is sbyte || value is byte || value is short || value is ushort
                || value is int || value is uint || value is long || value is ulong
                || value is float || value is double || value is decimal;
        }

        private static List<object> RequireArray(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' is required and must be an array.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' is required.", name)) }
                    }));
            }

            if (value is string || value is IDictionary)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must be an array.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' must be an array.", name)) }
                    }));
            }

            IEnumerable enumerable = value as IEnumerable;
            if (enumerable == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must be an array.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' must be an array.", name)) }
                    }));
            }

            List<object> items = new List<object>();
            foreach (object item in enumerable)
            {
                items.Add(item);
            }

            if (items.Count == 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must not be empty.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' must not be empty.", name)) }
                    }));
            }

            return items;
        }

        private static List<string> RequireNamesArray(IReadOnlyDictionary<string, object> arguments)
        {
            List<object> raw = RequireArray(arguments, "names");
            List<object> issues = new List<object>();
            List<string> names = new List<string>();
            for (int i = 0; i < raw.Count; i++)
            {
                string text = raw[i] as string;
                if (text == null)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "row_index", i },
                        { "field", "names" },
                        { "message", "names[" + i + "] must be a string Trend name." }
                    });
                    continue;
                }

                string trimmed = text.Trim();
                if (trimmed.Length == 0)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "row_index", i },
                        { "field", "names" },
                        { "message", "names[" + i + "] must not be empty." }
                    });
                    continue;
                }

                names.Add(trimmed);
            }

            if (issues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'names' contains invalid name(s).",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", issues }
                    }));
            }

            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string item in names)
            {
                int count;
                counts.TryGetValue(item, out count);
                counts[item] = count + 1;
                if (!display.ContainsKey(item))
                {
                    display[item] = item;
                }
            }

            List<object> duplicateEntries = new List<object>();
            List<object> dupIssues = new List<object>();
            foreach (KeyValuePair<string, int> pair in counts)
            {
                if (pair.Value < 2)
                {
                    continue;
                }

                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "name", display[pair.Key] },
                    { "count", pair.Value }
                });
                dupIssues.Add(TopologyToolArguments.Issue(
                    "Trend name '" + display[pair.Key] + "' was supplied more than once (case-insensitively).", "names"));
            }

            if (dupIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'names' contains duplicate Trend name(s); no values were deleted.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", dupIssues },
                        { "duplicates", duplicateEntries }
                    }));
            }

            return names;
        }

        private static void ValidatePaging(int limit, int offset, string projectName)
        {
            if (limit < 0 || offset < 0)
            {
                List<object> issues = new List<object>();
                if (limit < 0)
                {
                    issues.Add(TopologyToolArguments.Issue("Argument 'limit' must not be negative.", "limit"));
                }

                if (offset < 0)
                {
                    issues.Add(TopologyToolArguments.Issue("Argument 'offset' must not be negative.", "offset"));
                }

                throw TopologyToolArguments.Validation(
                    "Arguments 'limit' and 'offset' must not be negative.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", issues }
                    }));
            }
        }

        // ------------------------------------------------------------------
        // Query helpers
        // ------------------------------------------------------------------

        private static string OptionalFilter(IReadOnlyDictionary<string, object> arguments, string name)
        {
            string value = TopologyToolArguments.OptionalString(arguments, name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static bool MatchesNamePattern(string pattern, string name)
        {
            if (pattern == null)
            {
                return true;
            }

            if (pattern.IndexOf('*') < 0 && pattern.IndexOf('?') < 0)
            {
                return name.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            return WildcardMatch(pattern, name);
        }

        private static bool WildcardMatch(string pattern, string value)
        {
            int p = 0;
            int v = 0;
            int starIndex = -1;
            int match = 0;
            while (v < value.Length)
            {
                if (p < pattern.Length
                    && (pattern[p] == '?'
                        || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(value[v])))
                {
                    p++;
                    v++;
                }
                else if (p < pattern.Length && pattern[p] == '*')
                {
                    starIndex = p;
                    p++;
                    match = v;
                }
                else if (starIndex >= 0)
                {
                    p = starIndex + 1;
                    match++;
                    v = match;
                }
                else
                {
                    return false;
                }
            }

            while (p < pattern.Length && pattern[p] == '*')
            {
                p++;
            }

            return p == pattern.Length;
        }

        // ------------------------------------------------------------------
        // Reference sets (cluster / equipment / variable tags)
        // ------------------------------------------------------------------

        private sealed class ReferenceSets
        {
            public readonly HashSet<string> ClusterNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> EquipmentNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> VariableTagNamesUpper = new HashSet<string>(StringComparer.Ordinal);
        }

        private ReferenceSets BuildReferenceSets(ChainResult chain)
        {
            ReferenceSets references = new ReferenceSets();
            foreach (ChainProject project in chain.Projects)
            {
                LoadedTable loaded;
                bool found;
                string parseError;
                if (TryLoadTableByFileName(project.Directory, "cluster.DBF", out loaded, out found, out parseError))
                {
                    AddLiveNames(loaded, "NAME", references.ClusterNamesUpper);
                }

                if (TryLoadTableByFileName(project.Directory, "equip.DBF", out loaded, out found, out parseError))
                {
                    AddLiveNames(loaded, "NAME", references.EquipmentNamesUpper);
                }

                if (TryLoadTableByFileName(project.Directory, "variable.DBF", out loaded, out found, out parseError))
                {
                    AddLiveNames(loaded, "NAME", references.VariableTagNamesUpper);
                }
            }

            return references;
        }

        private static void AddLiveNames(LoadedTable loaded, string fieldName, HashSet<string> target)
        {
            if (loaded.Table.FindField(fieldName) == null)
            {
                return;
            }

            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, fieldName);
                if (name.Length > 0)
                {
                    target.Add(name.ToUpperInvariant());
                }
            }
        }

        // ------------------------------------------------------------------
        // Include chain
        // ------------------------------------------------------------------

        private sealed class ChainProject
        {
            public string Name;
            public string Directory;
            public int SearchOrder;
            public bool IsOwn;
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

        private void LoadChainTrendTables(ChainResult chain)
        {
            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Trend);
            HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn || project.TrendTable != null)
                {
                    continue;
                }

                LoadedTable loaded;
                bool found;
                string parseError;
                if (TryLoadTableByFileName(project.Directory, definition.CanonicalDbfFileName, out loaded, out found, out parseError))
                {
                    if (loaded.Table.FindField("NAME") == null)
                    {
                        string invalidWarning = "include_chain_broken: Include Project '" + project.Name + "' " + definition.CanonicalDbfFileName + " has no NAME field; its Trend Tags were skipped.";
                        if (warned.Add(project.Name))
                        {
                            chain.Warnings.Add(invalidWarning);
                        }

                        continue;
                    }

                    loaded.Definition = definition;
                    project.TrendTable = loaded;
                    continue;
                }

                string warning = !found
                    ? "include_chain_broken: Include Project '" + project.Name + "' has no " + definition.CanonicalDbfFileName + "; its Trend Tags were skipped."
                    : "include_chain_broken: Include Project '" + project.Name + "' " + definition.CanonicalDbfFileName + " is not readable (" + parseError + "); its Trend Tags were skipped.";
                if (warned.Add(project.Name))
                {
                    chain.Warnings.Add(warning);
                }
            }
        }

        // ------------------------------------------------------------------
        // Own-project resolution and registry
        // ------------------------------------------------------------------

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

        private LoadedTable LoadOwnTrendTable(ChainProject own)
        {
            LoadedTable loaded = LoadOwnTrendTable(own.Directory, own.Name);
            own.TrendTable = loaded;
            return loaded;
        }

        private LoadedTable LoadOwnTrendTable(string projectDirectory, string projectDisplayName)
        {
            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Trend);
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTableByFileName(projectDirectory, definition.CanonicalDbfFileName, out loaded, out found, out parseError))
            {
                if (loaded.Table.FindField("NAME") == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table '" + definition.WireName + "' is not a readable dBASE III file: "
                        + definition.CanonicalDbfFileName + " has no NAME field.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectDisplayName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                definition.CanonicalDbfFileName + " must contain a NAME field.", "dbf_file")) }
                        }));
                }

                loaded.Definition = definition;
                return loaded;
            }

            if (!found)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Table '" + definition.WireName + "' (" + definition.CanonicalDbfFileName + ") was not found in the Project.",
                    new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", definition.CanonicalDbfFileName },
                        { "project_name", projectDisplayName },
                        { "reason", "trend_table_missing" }
                    });
            }

            throw TopologyToolArguments.Validation(
                "Table '" + definition.WireName + "' is not a readable dBASE III file: " + parseError,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "table", definition.WireName },
                    { "dbf_file", definition.CanonicalDbfFileName },
                    { "project_name", projectDisplayName },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(parseError)) }
                }));
        }

        private static bool TryLoadTableByFileName(
            string projectDirectory,
            string canonicalFileName,
            out LoadedTable loaded,
            out bool fileFound,
            out string parseError)
        {
            loaded = null;
            fileFound = false;
            parseError = null;
            string filePath = FindFileCaseInsensitive(projectDirectory, canonicalFileName);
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
        // (same scheme as AlarmService / VariableTagService)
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
                    "Trend write tools require a host environment, which is not configured.");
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

            // Runtime Lockout (ticket #19): system-block -> studio_lockout ->
            // runtime_lockout -> per-Project write lock -> validation ->
            // backup -> swap -> index rebuild.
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

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------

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

        private static bool ValuesEqual(string left, string right)
        {
            return string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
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
