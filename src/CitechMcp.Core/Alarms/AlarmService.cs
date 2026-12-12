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
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Alarms
{
    /// <summary>
    /// Project Engineering service behind the V2 alarm tools
    /// (<c>list_alarm_categories</c>, <c>upsert_alarm_categories</c>,
    /// <c>list_alarms</c>, <c>bulk_upsert_alarms</c>, <c>delete_alarms</c>;
    /// tickets #20/#21). Reuses the guarded-write pipeline of the Variable Tag /
    /// Equipment services verbatim (system-block -&gt; <b>Studio Lockout</b>
    /// -&gt; <b>Runtime Lockout</b> -&gt; per-Project write lock -&gt; full
    /// in-memory validation -&gt; external <b>Snapshot Backup</b> -&gt; atomic
    /// same-directory swap -&gt; stale <c>.ndx</c> removal + vendor index
    /// rebuild via <see cref="ProjectIndexHelper"/>) and the recursive
    /// <b>Include</b> walk (DFS pre-order, visited set, cycle stack),
    /// including the per-service duplication of those helpers.
    ///
    /// Frozen contracts for this ticket (evidence scanned read-only from the
    /// installed Example project on 2026-12-12; verbatim captures in
    /// <c>tests\CitechMcp.Tests\Fixtures\minimal-project\MANIFEST.txt</c>):
    /// <list type="bullet">
    /// <item><b>Alarm identity:</b> <c>TAG</c> alone, project-wide across
    /// subtypes, matched case-insensitively (caller casing stored).
    /// digalm 75/75, anaalm 56/56 and advalm 38/38 live TAGs are distinct
    /// with no cross-table duplicates; digalm NAME is 63/75 distinct, so
    /// <c>display_name</c> duplicates never block a write.</item>
    /// <item><b>Category identity:</b> <c>CATEGORY</c> alone,
    /// case-insensitive; the 6 Example values are 255, 0, 1, 2, 3, 4.</item>
    /// <item><b>Category mapping:</b> name-&gt;CATEGORY, priority-&gt;PRIORITY,
    /// log_device-&gt;LOGDEVICE, display_format-&gt;DSPFMT,
    /// summary_display_format-&gt;SUMDSPFMT, summary_device-&gt;SUMDEVICE,
    /// action-&gt;ACTION, off_action-&gt;OFF_ACTION, ack_action-&gt;ACK_ACTION,
    /// mode-&gt;MODE, comment-&gt;COMMENT, ack_on_color-&gt;ACKON_COL,
    /// ack_off_color-&gt;ACKOFF_COL, unack_on_color-&gt;UNON_COL,
    /// unack_off_color-&gt;UNOFF_COL, disabled_color-&gt;DIS_COL,
    /// log_on-&gt;LOG_ON, log_off-&gt;LOG_OFF, log_ack-&gt;LOG_ACK,
    /// show_alarm-&gt;SHOW_ALM, show_summary-&gt;SHOW_SUM,
    /// soe_display_format-&gt;SOEDSPFMT, soe_font-&gt;SOEFONT. EDITCODE, LINKED
    /// and TAGGENLINK are generation internals and are not exposed, as with
    /// Variable Tags/Equipment.</item>
    /// <item><b>Digital mapping (unchanged from #20):</b> name-&gt;TAG,
    /// display_name-&gt;NAME, description-&gt;DESC, var_a-&gt;VAR_A,
    /// var_b-&gt;VAR_B, category-&gt;CATEGORY, cluster-&gt;CLUSTER,
    /// equipment-&gt;EQUIP, item-&gt;ITEM, area-&gt;AREA, delay-&gt;DELAY,
    /// comment-&gt;COMMENT.</item>
    /// <item><b>Analog mapping (#21, anaalm.DBF header verified from the
    /// captured fixture):</b> name-&gt;TAG, display_name-&gt;NAME,
    /// var-&gt;VAR, setpoint-&gt;SETPOINT, high_high-&gt;HIGHHIGH,
    /// high-&gt;HIGH, low-&gt;LOW, low_low-&gt;LOWLOW,
    /// deviation-&gt;DEVIATION, rate-&gt;RATE, deadband-&gt;DEADBAND,
    /// format-&gt;FORMAT, category-&gt;CATEGORY, area-&gt;AREA,
    /// comment-&gt;COMMENT, sequence-&gt;SEQUENCE, hh_delay-&gt;HHDELAY,
    /// h_delay-&gt;HDELAY, l_delay-&gt;LDELAY, ll_delay-&gt;LLDELAY,
    /// dev_delay-&gt;DEVDELAY, cluster-&gt;CLUSTER, equipment-&gt;EQUIP,
    /// item-&gt;ITEM. Analog thresholds (setpoint/high_high/high/low/
    /// low_low/deviation/rate/deadband) must parse as invariant-culture
    /// numbers when non-empty (ordering NOT enforced); analog delays must
    /// parse as numbers OR carry the shipped <c>hh:mm:ss</c> time shape
    /// (28 captured anaalm rows carry <c>00:00:10</c>), so legacy rows stay
    /// patchable while garbage values still fail the batch.</item>
    /// <item><b>Advanced mapping (#21, advalm.DBF header verified):</b>
    /// name-&gt;TAG, display_name-&gt;NAME, description-&gt;DESC,
    /// expr-&gt;EXPR, category-&gt;CATEGORY, area-&gt;AREA,
    /// comment-&gt;COMMENT, sequence-&gt;SEQUENCE, delay-&gt;DELAY,
    /// cluster-&gt;CLUSTER, equipment-&gt;EQUIP, item-&gt;ITEM.
    /// <c>type</c> is a discriminator with no DBF column; an absent/empty/
    /// null <c>type</c> defaults to digital (the #20 behaviour).</item>
    /// <item><b>Source references:</b> a non-empty source value
    /// (<c>var_a</c>/<c>var_b</c>, analog <c>var</c>, advanced <c>expr</c>)
    /// that is a plain token - an optional single leading backslash then
    /// dot/backslash-separated identifier segments
    /// (<c>[A-Za-z_][A-Za-z0-9_]*</c> each, no spaces/operators/parens) -
    /// must resolve to a live Variable Tag NAME across the chain, compared
    /// ignoring one optional leading backslash; anything else is
    /// expression-shaped and passes with a non-blocking
    /// <c>unresolved_reference</c> envelope warning, never a false reject
    /// (ADR 0004/0013). This REFINES the #20 plain-identifier rule: dotted
    /// or backslash-qualified single-token references (e.g. shipped anaalm
    /// VAR values and the #20 dotted VAR_A shape) are now strictly checked
    /// instead of warning-only; true expressions (spaces, operators,
    /// parens, quotes) stay warning-only.</item>
    /// <item><b>Duplicate scope:</b> batch TAG duplicates (case-insensitive,
    /// any subtype mix) fail all; a TAG live only in an Include (any subtype
    /// table) fails as a duplicate; a TAG live on an own-Project row of a
    /// DIFFERENT subtype than the record's <c>type</c> fails as a
    /// cross-subtype duplicate even when an own row of the record's subtype
    /// also exists; a single own live row OF THE RECORD'S SUBTYPE is the
    /// patch target. The same batch/include rules apply to categories over
    /// CATEGORY.</item>
    /// </list>
    /// </summary>
    public sealed class AlarmService
    {
        private const int DefaultLimit = 500;
        private const int MaxLimit = 5000;
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";

        private sealed class DomainField
        {
            public string Domain;
            public string Dbf;
            public bool Numeric;
        }

        private static readonly DomainField[] CategoryFields =
        {
            new DomainField { Domain = "name", Dbf = "CATEGORY" },
            new DomainField { Domain = "priority", Dbf = "PRIORITY" },
            new DomainField { Domain = "log_device", Dbf = "LOGDEVICE" },
            new DomainField { Domain = "display_format", Dbf = "DSPFMT" },
            new DomainField { Domain = "summary_display_format", Dbf = "SUMDSPFMT" },
            new DomainField { Domain = "summary_device", Dbf = "SUMDEVICE" },
            new DomainField { Domain = "action", Dbf = "ACTION" },
            new DomainField { Domain = "off_action", Dbf = "OFF_ACTION" },
            new DomainField { Domain = "ack_action", Dbf = "ACK_ACTION" },
            new DomainField { Domain = "mode", Dbf = "MODE" },
            new DomainField { Domain = "comment", Dbf = "COMMENT" },
            new DomainField { Domain = "ack_on_color", Dbf = "ACKON_COL" },
            new DomainField { Domain = "ack_off_color", Dbf = "ACKOFF_COL" },
            new DomainField { Domain = "unack_on_color", Dbf = "UNON_COL" },
            new DomainField { Domain = "unack_off_color", Dbf = "UNOFF_COL" },
            new DomainField { Domain = "disabled_color", Dbf = "DIS_COL" },
            new DomainField { Domain = "log_on", Dbf = "LOG_ON" },
            new DomainField { Domain = "log_off", Dbf = "LOG_OFF" },
            new DomainField { Domain = "log_ack", Dbf = "LOG_ACK" },
            new DomainField { Domain = "show_alarm", Dbf = "SHOW_ALM" },
            new DomainField { Domain = "show_summary", Dbf = "SHOW_SUM" },
            new DomainField { Domain = "soe_display_format", Dbf = "SOEDSPFMT" },
            new DomainField { Domain = "soe_font", Dbf = "SOEFONT" }
        };

        private static readonly DomainField[] DigitalFields =
        {
            new DomainField { Domain = "name", Dbf = "TAG" },
            new DomainField { Domain = "type", Dbf = null },
            new DomainField { Domain = "display_name", Dbf = "NAME" },
            new DomainField { Domain = "description", Dbf = "DESC" },
            new DomainField { Domain = "cluster", Dbf = "CLUSTER" },
            new DomainField { Domain = "category", Dbf = "CATEGORY" },
            new DomainField { Domain = "equipment", Dbf = "EQUIP" },
            new DomainField { Domain = "item", Dbf = "ITEM" },
            new DomainField { Domain = "area", Dbf = "AREA" },
            new DomainField { Domain = "var_a", Dbf = "VAR_A" },
            new DomainField { Domain = "var_b", Dbf = "VAR_B" },
            new DomainField { Domain = "delay", Dbf = "DELAY", Numeric = true },
            new DomainField { Domain = "comment", Dbf = "COMMENT" }
        };

        private static readonly DomainField[] AnalogFields =
        {
            new DomainField { Domain = "name", Dbf = "TAG" },
            new DomainField { Domain = "type", Dbf = null },
            new DomainField { Domain = "display_name", Dbf = "NAME" },
            new DomainField { Domain = "cluster", Dbf = "CLUSTER" },
            new DomainField { Domain = "category", Dbf = "CATEGORY" },
            new DomainField { Domain = "equipment", Dbf = "EQUIP" },
            new DomainField { Domain = "item", Dbf = "ITEM" },
            new DomainField { Domain = "area", Dbf = "AREA" },
            new DomainField { Domain = "comment", Dbf = "COMMENT" },
            new DomainField { Domain = "var", Dbf = "VAR" },
            new DomainField { Domain = "setpoint", Dbf = "SETPOINT", Numeric = true },
            new DomainField { Domain = "high_high", Dbf = "HIGHHIGH", Numeric = true },
            new DomainField { Domain = "high", Dbf = "HIGH", Numeric = true },
            new DomainField { Domain = "low", Dbf = "LOW", Numeric = true },
            new DomainField { Domain = "low_low", Dbf = "LOWLOW", Numeric = true },
            new DomainField { Domain = "deviation", Dbf = "DEVIATION", Numeric = true },
            new DomainField { Domain = "rate", Dbf = "RATE", Numeric = true },
            new DomainField { Domain = "deadband", Dbf = "DEADBAND", Numeric = true },
            new DomainField { Domain = "format", Dbf = "FORMAT" },
            new DomainField { Domain = "hh_delay", Dbf = "HHDELAY", Numeric = true },
            new DomainField { Domain = "h_delay", Dbf = "HDELAY", Numeric = true },
            new DomainField { Domain = "l_delay", Dbf = "LDELAY", Numeric = true },
            new DomainField { Domain = "ll_delay", Dbf = "LLDELAY", Numeric = true },
            new DomainField { Domain = "dev_delay", Dbf = "DEVDELAY", Numeric = true },
            new DomainField { Domain = "sequence", Dbf = "SEQUENCE", Numeric = true }
        };

        private static readonly DomainField[] AdvancedFields =
        {
            new DomainField { Domain = "name", Dbf = "TAG" },
            new DomainField { Domain = "type", Dbf = null },
            new DomainField { Domain = "display_name", Dbf = "NAME" },
            new DomainField { Domain = "description", Dbf = "DESC" },
            new DomainField { Domain = "expr", Dbf = "EXPR" },
            new DomainField { Domain = "cluster", Dbf = "CLUSTER" },
            new DomainField { Domain = "category", Dbf = "CATEGORY" },
            new DomainField { Domain = "equipment", Dbf = "EQUIP" },
            new DomainField { Domain = "item", Dbf = "ITEM" },
            new DomainField { Domain = "area", Dbf = "AREA" },
            new DomainField { Domain = "comment", Dbf = "COMMENT" },
            new DomainField { Domain = "sequence", Dbf = "SEQUENCE", Numeric = true },
            new DomainField { Domain = "delay", Dbf = "DELAY", Numeric = true }
        };

        private static readonly Dictionary<string, DomainField> CategoryByName = BuildDomainByName(CategoryFields);
        private static readonly Dictionary<string, DomainField> DigitalByName = BuildDomainByName(DigitalFields);
        private static readonly Dictionary<string, DomainField> AnalogByName = BuildDomainByName(AnalogFields);
        private static readonly Dictionary<string, DomainField> AdvancedByName = BuildDomainByName(AdvancedFields);

        private static DomainField[] FieldsForSubtype(int subtypeOrder)
        {
            switch (subtypeOrder)
            {
                case 1:
                    return AnalogFields;
                case 2:
                    return AdvancedFields;
                default:
                    return DigitalFields;
            }
        }

        private static Dictionary<string, DomainField> ByNameForSubtype(int subtypeOrder)
        {
            switch (subtypeOrder)
            {
                case 1:
                    return AnalogByName;
                case 2:
                    return AdvancedByName;
                default:
                    return DigitalByName;
            }
        }

        private static Dictionary<string, DomainField> BuildDomainByName(DomainField[] fields)
        {
            Dictionary<string, DomainField> map = new Dictionary<string, DomainField>(StringComparer.OrdinalIgnoreCase);
            foreach (DomainField field in fields)
            {
                map[field.Domain] = field;
            }

            return map;
        }

        private sealed class AlarmSubtypeInfo
        {
            public int Order;
            public string Wire;
            public string Label;
            public DomainTableDefinition Definition;
        }

        private static readonly AlarmSubtypeInfo[] Subtypes =
        {
            new AlarmSubtypeInfo { Order = 0, Wire = "digital", Label = "Digital Alarms", Definition = DomainTableCatalog.Get(DomainTable.DigitalAlarm) },
            new AlarmSubtypeInfo { Order = 1, Wire = "analog", Label = "Analog Alarms", Definition = DomainTableCatalog.Get(DomainTable.AnalogAlarm) },
            new AlarmSubtypeInfo { Order = 2, Wire = "advanced", Label = "Advanced Alarms", Definition = DomainTableCatalog.Get(DomainTable.AdvancedAlarm) }
        };

        private static AlarmSubtypeInfo SubtypeByWire(string wire)
        {
            foreach (AlarmSubtypeInfo info in Subtypes)
            {
                if (string.Equals(info.Wire, wire, StringComparison.OrdinalIgnoreCase))
                {
                    return info;
                }
            }

            return null;
        }

        private readonly ToolContext _context;

        public AlarmService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // list_alarm_categories
        // ------------------------------------------------------------------

        private sealed class CategoryCandidate
        {
            public int ProjectOrder;
            public string ProjectDisplay;
            public DbfRecord Record;
            public string Name;
        }

        /// <summary>
        /// Searches the own Project plus its recursive <b>Include</b> chain
        /// (DFS order, own Project first) for Alarm Categories, annotated
        /// with <c>source_project</c>. <c>duplicate_in_chain</c> mirrors the
        /// Variable Tag rule: the same live CATEGORY (case-insensitively) in
        /// more than one distinct chain Project, over the filtered live
        /// rows. Broken/circular links warn, never fail (own table must
        /// exist and be readable, as in <c>query_variable_tags</c>).
        /// </summary>
        public ToolResult ListAlarmCategories(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            bool includeDeleted = TopologyToolArguments.GetBool(arguments, "include_deleted", false);
            int limit = TopologyToolArguments.GetInt(arguments, "limit", DefaultLimit);
            int offset = TopologyToolArguments.GetInt(arguments, "offset", 0);
            ValidatePaging(limit, offset, projectName);
            if (limit > MaxLimit)
            {
                limit = MaxLimit;
            }

            ChainResult chain = BuildChain(projectName);
            LoadOwnCategoryTable(chain.Own);
            LoadChainCategoryTables(chain);

            List<CategoryCandidate> candidates = new List<CategoryCandidate>();
            foreach (ChainProject project in chain.Projects)
            {
                if (project.CategoryTable == null)
                {
                    continue;
                }

                foreach (DbfRecord record in project.CategoryTable.Table.Records)
                {
                    if (record.IsDeleted && !includeDeleted)
                    {
                        continue;
                    }

                    candidates.Add(new CategoryCandidate
                    {
                        ProjectOrder = project.SearchOrder,
                        ProjectDisplay = project.Name,
                        Record = record,
                        Name = FieldString(record.Values, "CATEGORY")
                    });
                }
            }

            Dictionary<string, HashSet<string>> liveProjectsByName = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (CategoryCandidate candidate in candidates)
            {
                if (candidate.Record.IsDeleted)
                {
                    continue;
                }

                HashSet<string> projects;
                if (!liveProjectsByName.TryGetValue(candidate.Name, out projects))
                {
                    projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    liveProjectsByName[candidate.Name] = projects;
                }

                projects.Add(candidate.ProjectDisplay);
            }

            candidates.Sort(delegate (CategoryCandidate left, CategoryCandidate right)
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
            List<CategoryCandidate> page = candidates.Skip(offset).Take(limit).ToList();

            List<object> categories = new List<object>();
            foreach (CategoryCandidate candidate in page)
            {
                HashSet<string> liveProjects;
                bool duplicate = liveProjectsByName.TryGetValue(candidate.Name, out liveProjects)
                    && liveProjects.Count > 1;
                categories.Add(BuildCategoryRow(candidate.Record.Values, candidate.ProjectDisplay, duplicate, includeDeleted, candidate.Record.IsDeleted));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "categories", categories },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "include_deleted", includeDeleted },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, chain.Warnings);
        }

        private static Dictionary<string, object> BuildCategoryRow(
            IReadOnlyDictionary<string, object> values,
            string sourceProject,
            bool duplicateInChain,
            bool showDeleted,
            bool isDeleted)
        {
            Dictionary<string, object> row = new Dictionary<string, object>();
            foreach (DomainField field in CategoryFields)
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
        // upsert_alarm_categories
        // ------------------------------------------------------------------

        private sealed class CategoryPlan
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
        /// Atomic fail-all upsert with patch semantics over
        /// <c>category.DBF</c> (identity <c>CATEGORY</c>, case-insensitive,
        /// caller casing stored). Logical deletes do not match: re-supplying
        /// a deleted CATEGORY takes the create path. There is deliberately
        /// no category delete tool in V2. Widths/ANSI are validated through
        /// the DBF engine with <c>field_overflow</c> precedence, exactly as
        /// in the Variable Tag/Equipment bulk upserts.
        /// </summary>
        public ToolResult UpsertAlarmCategories(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<object> rawCategories = RequireArray(arguments, "categories");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                LoadedTable own = LoadOwnCategoryTable(chain.Own);
                LoadChainCategoryTables(chain);

                Dictionary<string, List<string>> includeSourcesByName = BuildCategoryIncludeSources(chain);

                List<object> validationIssues = new List<object>();
                List<object> overflowIssues = new List<object>();
                List<object> duplicateIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<CategoryPlan> plans = new List<CategoryPlan>();

                Dictionary<string, List<int>> batchRowsByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> batchDisplayByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int rowIndex = 0; rowIndex < rawCategories.Count; rowIndex++)
                {
                    CategoryPlan plan = new CategoryPlan
                    {
                        RowIndex = rowIndex,
                        Name = string.Empty,
                        NameKey = string.Empty,
                        PatchByDomain = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                        StorageByHeaderField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Existing = null
                    };
                    plans.Add(plan);

                    Dictionary<string, object> rowObject = TopologyToolArguments.AsDictionary(rawCategories[rowIndex]);
                    if (rowObject == null)
                    {
                        validationIssues.Add(AlarmIssue(rowIndex, null, "categories", null,
                            "categories[" + rowIndex + "] must be an object of Alarm Category fields."));
                        continue;
                    }

                    foreach (KeyValuePair<string, object> entry in rowObject)
                    {
                        string suppliedKey = (entry.Key ?? string.Empty).Trim();
                        DomainField domainField;
                        if (!CategoryByName.TryGetValue(suppliedKey, out domainField))
                        {
                            string displayForUnknown = plan.Name.Length > 0 ? plan.Name : ExtractName(rowObject);
                            validationIssues.Add(AlarmIssue(rowIndex, displayForUnknown, suppliedKey, null,
                                "Unknown Alarm Category field '" + entry.Key + "'; allowed fields are: "
                                + string.Join(", ", CategoryFields.Select(f => f.Domain)) + "."));
                            continue;
                        }

                        if (plan.PatchByDomain.ContainsKey(domainField.Domain))
                        {
                            validationIssues.Add(AlarmIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                                "Field '" + domainField.Domain + "' was supplied more than once (case-insensitively)."));
                            continue;
                        }

                        plan.PatchByDomain[domainField.Domain] = entry.Value;
                    }

                    foreach (DomainField domainField in CategoryFields)
                    {
                        object rawValue;
                        if (!plan.PatchByDomain.TryGetValue(domainField.Domain, out rawValue))
                        {
                            continue;
                        }

                        string storage;
                        if (!TryConvertCategoryValue(domainField, rawValue, rowIndex, plan, validationIssues, out storage))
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
                        validationIssues.Add(AlarmIssue(rowIndex, null, "name", "CATEGORY",
                            "Alarm Category field 'name' is required for every row."));
                    }
                    else if (plan.Name.Length == 0)
                    {
                        validationIssues.Add(AlarmIssue(rowIndex, plan.Name, "name", "CATEGORY",
                            "Alarm Category field 'name' must be non-empty."));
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
                                && string.Equals(FieldString(record.Values, "CATEGORY"), plan.Name, StringComparison.OrdinalIgnoreCase))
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
                        duplicateIssues.Add(AlarmIssue(rowIndex, plan.Name, "name", "CATEGORY",
                            "Alarm Category '" + plan.Name + "' matches " + ownMatches.Count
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
                            duplicateIssues.Add(AlarmIssue(rowIndex, plan.Name, "name", "CATEGORY",
                                "Alarm Category '" + plan.Name + "' already exists live in Include Project(s) "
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
                    }

                    foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                    {
                        merged[entry.Key] = entry.Value;
                    }

                    plan.Merged = merged;

                    CollectWidthIssues(own, plan.StorageByHeaderField, rowIndex, plan.Name,
                        delegate (string dbfField) { return DomainFieldForDbf(CategoryFields, dbfField); },
                        "category.DBF", overflowIssues, validationIssues);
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
                        duplicateIssues.Add(AlarmIssue(dupIndex, display, "name", "CATEGORY",
                            "Alarm Category name '" + display + "' appears more than once in the batch (rows "
                            + string.Join(", ", pair.Value) + ", case-insensitive)."));
                    }
                }

                ThrowBulkErrors(chain.Own.Name, own,
                    DomainTableCatalog.Get(DomainTable.AlarmCategory).WireName, "category.DBF",
                    "Alarm Category", overflowIssues, duplicateIssues, validationIssues, duplicateEntries);

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(chain.Own.Name, own, operationId, operationTimestamp)
                };

                List<object> created = new List<object>();
                List<object> updated = new List<object>();
                foreach (CategoryPlan plan in plans)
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

                        own.Table.Records.Add(new DbfRecord(own.Table.Records.Count, false, raw, plan.Merged));
                        created.Add(plan.Name);
                    }
                }

                WriteTableAtomically(own, chain.Own.Directory);
                DeleteStaleIndex(chain.Own.Directory, own.ActualFileName);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", chain.Own.Name },
                    { "table", DomainTableCatalog.Get(DomainTable.AlarmCategory).WireName },
                    { "dbf_file", own.ActualFileName },
                    { "operation_id", operationId },
                    { "created", created },
                    { "updated", updated },
                    { "created_count", created.Count },
                    { "updated_count", updated.Count },
                    { "backups", backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data, chain.Warnings);
            }
        }

        private Dictionary<string, List<string>> BuildCategoryIncludeSources(ChainResult chain)
        {
            Dictionary<string, List<string>> sources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn || project.CategoryTable == null)
                {
                    continue;
                }

                HashSet<string> seenInProject = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DbfRecord record in project.CategoryTable.Table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string liveName = FieldString(record.Values, "CATEGORY");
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

        private static bool TryConvertCategoryValue(
            DomainField domainField,
            object rawValue,
            int rowIndex,
            CategoryPlan plan,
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

            bool isFlagField = domainField.Domain == "log_on" || domainField.Domain == "log_off"
                || domainField.Domain == "log_ack" || domainField.Domain == "show_alarm"
                || domainField.Domain == "show_summary";
            if (isFlagField && rawValue is bool)
            {
                storage = TopologyToolArguments.Stringify(rawValue);
                return true;
            }

            if (domainField.Domain == "priority" && IsNumericValue(rawValue))
            {
                storage = TopologyToolArguments.Stringify(rawValue);
                return true;
            }

            string expectation = domainField.Domain == "priority"
                ? "a string, number, or null"
                : isFlagField ? "a string, boolean, or null" : "a string or null";
            validationIssues.Add(AlarmIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                "Field '" + domainField.Domain + "' must be " + expectation + "."));
            return false;
        }

        // ------------------------------------------------------------------
        // list_alarms
        // ------------------------------------------------------------------

        private sealed class AlarmCandidate
        {
            public int ProjectOrder;
            public string ProjectDisplay;
            public AlarmSubtypeInfo Subtype;
            public DbfRecord Record;
            public string Name;
        }

        /// <summary>
        /// Searches the own Project plus its recursive <b>Include</b> chain
        /// across all three subtype tables (digalm/anaalm/advalm), returning
        /// the common domain shape (<c>name</c>=TAG, <c>type</c>,
        /// <c>display_name</c>=NAME, cluster, category, equipment, item,
        /// area, comment, source_project, duplicate_in_chain); digital rows
        /// additionally carry description/var_a/var_b/delay, analog rows
        /// carry var/thresholds/format/delays/sequence, and advanced rows
        /// carry description/expr/sequence/delay. Filters are
        /// case-insensitive; <c>name_pattern</c> follows the
        /// <c>query_variable_tags</c> substring/wildcard rule against TAG.
        /// <c>duplicate_in_chain</c> flags a TAG that is live more than once
        /// anywhere in the chain (any Project, any subtype).
        /// </summary>
        public ToolResult ListAlarms(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string typeFilter = OptionalFilter(arguments, "type");
            AlarmSubtypeInfo typeSubtype = null;
            if (typeFilter != null)
            {
                typeSubtype = SubtypeByWire(typeFilter);
                if (typeSubtype == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'type' value '" + typeFilter + "' is not a valid alarm type; valid types are: digital, analog, advanced.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'type' value '" + typeFilter + "' is not a valid alarm type; valid types are: digital, analog, advanced.", "type")) }
                        }));
                }
            }

            string namePattern = OptionalFilter(arguments, "name_pattern");
            string cluster = OptionalFilter(arguments, "cluster");
            string category = OptionalFilter(arguments, "category");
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
            LoadOwnAlarmTablesForList(chain);
            LoadChainAlarmTables(chain);

            // Project-wide identity: a TAG live more than once anywhere in
            // the chain (any subtype) is a duplicate, computed over all
            // live rows before filters so cross-subtype clashes surface
            // even under a single-subtype filter.
            Dictionary<string, int> liveCountByTag = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (ChainProject project in chain.Projects)
            {
                foreach (AlarmSubtypeInfo subtype in Subtypes)
                {
                    LoadedTable table = GetAlarmTable(project, subtype);
                    if (table == null)
                    {
                        continue;
                    }

                    foreach (DbfRecord record in table.Table.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        string tag = FieldString(record.Values, "TAG");
                        if (tag.Length == 0)
                        {
                            continue;
                        }

                        string key = tag.ToUpperInvariant();
                        int count;
                        liveCountByTag.TryGetValue(key, out count);
                        liveCountByTag[key] = count + 1;
                    }
                }
            }

            List<AlarmCandidate> candidates = new List<AlarmCandidate>();
            foreach (ChainProject project in chain.Projects)
            {
                foreach (AlarmSubtypeInfo subtype in Subtypes)
                {
                    if (typeSubtype != null && subtype.Order != typeSubtype.Order)
                    {
                        continue;
                    }

                    LoadedTable table = GetAlarmTable(project, subtype);
                    if (table == null)
                    {
                        continue;
                    }

                    foreach (DbfRecord record in table.Table.Records)
                    {
                        if (record.IsDeleted && !includeDeleted)
                        {
                            continue;
                        }

                        string name = FieldString(record.Values, "TAG");
                        if (!MatchesNamePattern(namePattern, name))
                        {
                            continue;
                        }

                        if (cluster != null && !ValuesEqual(FieldString(record.Values, "CLUSTER"), cluster))
                        {
                            continue;
                        }

                        if (category != null && !ValuesEqual(FieldString(record.Values, "CATEGORY"), category))
                        {
                            continue;
                        }

                        if (equipment != null && !ValuesEqual(FieldString(record.Values, "EQUIP"), equipment))
                        {
                            continue;
                        }

                        candidates.Add(new AlarmCandidate
                        {
                            ProjectOrder = project.SearchOrder,
                            ProjectDisplay = project.Name,
                            Subtype = subtype,
                            Record = record,
                            Name = name
                        });
                    }
                }
            }

            candidates.Sort(delegate (AlarmCandidate left, AlarmCandidate right)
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

                int bySubtype = left.Subtype.Order.CompareTo(right.Subtype.Order);
                if (bySubtype != 0)
                {
                    return bySubtype;
                }

                return left.Record.Index.CompareTo(right.Record.Index);
            });

            int totalCount = candidates.Count;
            List<AlarmCandidate> page = candidates.Skip(offset).Take(limit).ToList();

            List<object> alarms = new List<object>();
            foreach (AlarmCandidate candidate in page)
            {
                int liveCount;
                bool duplicate = candidate.Name.Length > 0
                    && liveCountByTag.TryGetValue(candidate.Name.ToUpperInvariant(), out liveCount)
                    && liveCount > 1;
                alarms.Add(BuildAlarmRow(candidate.Subtype, candidate.Record.Values, candidate.ProjectDisplay,
                    duplicate, includeDeleted, candidate.Record.IsDeleted));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "alarms", alarms },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "include_deleted", includeDeleted },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, chain.Warnings);
        }

        private static Dictionary<string, object> BuildAlarmRow(
            AlarmSubtypeInfo subtype,
            IReadOnlyDictionary<string, object> values,
            string sourceProject,
            bool duplicateInChain,
            bool showDeleted,
            bool isDeleted)
        {
            Dictionary<string, object> row = new Dictionary<string, object>
            {
                { "name", FieldString(values, "TAG") },
                { "type", subtype.Wire },
                { "display_name", FieldString(values, "NAME") },
                { "cluster", FieldString(values, "CLUSTER") },
                { "category", FieldString(values, "CATEGORY") },
                { "equipment", FieldString(values, "EQUIP") },
                { "item", FieldString(values, "ITEM") },
                { "area", FieldString(values, "AREA") },
                { "comment", FieldString(values, "COMMENT") },
                { "source_project", sourceProject },
                { "duplicate_in_chain", duplicateInChain }
            };
            if (subtype.Order == 0)
            {
                row["description"] = FieldString(values, "DESC");
                row["var_a"] = FieldString(values, "VAR_A");
                row["var_b"] = FieldString(values, "VAR_B");
                row["delay"] = FieldString(values, "DELAY");
            }
            else if (subtype.Order == 1)
            {
                row["var"] = FieldString(values, "VAR");
                row["setpoint"] = FieldString(values, "SETPOINT");
                row["high_high"] = FieldString(values, "HIGHHIGH");
                row["high"] = FieldString(values, "HIGH");
                row["low"] = FieldString(values, "LOW");
                row["low_low"] = FieldString(values, "LOWLOW");
                row["deviation"] = FieldString(values, "DEVIATION");
                row["rate"] = FieldString(values, "RATE");
                row["deadband"] = FieldString(values, "DEADBAND");
                row["format"] = FieldString(values, "FORMAT");
                row["hh_delay"] = FieldString(values, "HHDELAY");
                row["h_delay"] = FieldString(values, "HDELAY");
                row["l_delay"] = FieldString(values, "LDELAY");
                row["ll_delay"] = FieldString(values, "LLDELAY");
                row["dev_delay"] = FieldString(values, "DEVDELAY");
                row["sequence"] = FieldString(values, "SEQUENCE");
            }
            else
            {
                row["description"] = FieldString(values, "DESC");
                row["expr"] = FieldString(values, "EXPR");
                row["sequence"] = FieldString(values, "SEQUENCE");
                row["delay"] = FieldString(values, "DELAY");
            }

            if (showDeleted)
            {
                row["deleted"] = isDeleted;
            }

            return row;
        }

        // ------------------------------------------------------------------
        // bulk_upsert_alarms (digital / analog / advanced)
        // ------------------------------------------------------------------

        private sealed class AlarmPlan
        {
            public int RowIndex;
            public string Name;
            public string NameKey;
            public AlarmSubtypeInfo Subtype;
            public LoadedTable TargetTable;
            public Dictionary<string, object> PatchByDomain;
            public Dictionary<string, string> StorageByHeaderField;
            public Dictionary<string, object> Merged;
            public DbfRecord Existing;
        }

        private sealed class SubtypeMatch
        {
            public AlarmSubtypeInfo Subtype;
            public List<DbfRecord> Records;
        }

        /// <summary>
        /// Atomic fail-all bulk upsert of digital, analog, and advanced
        /// alarms (one batch may mix subtypes; every affected subtype table
        /// gets its own Snapshot Backup under the single <c>operation_id</c>,
        /// atomic swap, stale-.ndx removal, and vendor index rebuild) with
        /// patch semantics on merged rows. Every merged row is validated
        /// before any write: cluster/category/equipment existence across the
        /// chain when non-empty, plain-token source resolution
        /// (<c>var_a</c>/<c>var_b</c>, analog <c>var</c>, advanced
        /// <c>expr</c>) to live Variable Tags across the chain
        /// (expression-shaped values collect non-blocking warnings), analog
        /// threshold/delay numeric validation, and ANSI byte widths against
        /// the record subtype's live header. Identity scope: batch
        /// duplicates fail all; a TAG live only in an Include (any subtype)
        /// or on an own row of a different subtype fails as a duplicate; a
        /// single own live row of the record's subtype is the patch target.
        /// </summary>
        public ToolResult BulkUpsertAlarms(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<object> rawAlarms = RequireArray(arguments, "alarms");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                LoadedTable own = LoadOwnDigitalTable(chain.Own);
                LoadChainAlarmTables(chain);
                ReferenceSets references = BuildReferenceSets(chain);

                Dictionary<string, List<string>> includeSourcesByTag;
                Dictionary<string, HashSet<string>> includeSubtypesByTag;
                BuildIncludeAlarmSources(chain, out includeSourcesByTag, out includeSubtypesByTag);

                // Subtype tables the batch writes to are mandatory (same
                // not_found shape as a missing digalm.DBF); the other own
                // subtype tables load optionally for cross-subtype checks.
                bool needAnalog = false;
                bool needAdvanced = false;
                foreach (object rawRow in rawAlarms)
                {
                    Dictionary<string, object> candidate = TopologyToolArguments.AsDictionary(rawRow);
                    if (candidate == null)
                    {
                        continue;
                    }

                    AlarmSubtypeInfo candidateSubtype = ResolveRowSubtype(candidate);
                    if (candidateSubtype.Order == 1)
                    {
                        needAnalog = true;
                    }
                    else if (candidateSubtype.Order == 2)
                    {
                        needAdvanced = true;
                    }
                }

                if (needAnalog)
                {
                    LoadOwnAlarmTable(chain.Own, SubtypeByWire("analog"));
                }
                else
                {
                    LoadOwnOptionalAlarmSubtype(chain.Own, SubtypeByWire("analog"));
                }

                if (needAdvanced)
                {
                    LoadOwnAlarmTable(chain.Own, SubtypeByWire("advanced"));
                }
                else
                {
                    LoadOwnOptionalAlarmSubtype(chain.Own, SubtypeByWire("advanced"));
                }

                List<object> validationIssues = new List<object>();
                List<object> overflowIssues = new List<object>();
                List<object> duplicateIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<string> expressionWarnings = new List<string>();
                List<AlarmPlan> plans = new List<AlarmPlan>();

                Dictionary<string, List<int>> batchRowsByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> batchDisplayByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int rowIndex = 0; rowIndex < rawAlarms.Count; rowIndex++)
                {
                    AlarmPlan plan = new AlarmPlan
                    {
                        RowIndex = rowIndex,
                        Name = string.Empty,
                        NameKey = string.Empty,
                        Subtype = SubtypeByWire("digital"),
                        TargetTable = own,
                        PatchByDomain = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                        StorageByHeaderField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Existing = null
                    };
                    plans.Add(plan);

                    Dictionary<string, object> rowObject = TopologyToolArguments.AsDictionary(rawAlarms[rowIndex]);
                    if (rowObject == null)
                    {
                        validationIssues.Add(AlarmIssue(rowIndex, null, "alarms", null,
                            "alarms[" + rowIndex + "] must be an object of Alarm fields."));
                        continue;
                    }

                    plan.Subtype = ResolveRowSubtype(rowObject);
                    plan.TargetTable = GetAlarmTable(chain.Own, plan.Subtype);

                    DomainField[] subtypeFields = FieldsForSubtype(plan.Subtype.Order);
                    Dictionary<string, DomainField> subtypeByName = ByNameForSubtype(plan.Subtype.Order);

                    foreach (KeyValuePair<string, object> entry in rowObject)
                    {
                        string suppliedKey = (entry.Key ?? string.Empty).Trim();
                        DomainField domainField;
                        if (!subtypeByName.TryGetValue(suppliedKey, out domainField))
                        {
                            string displayForUnknown = plan.Name.Length > 0 ? plan.Name : ExtractName(rowObject);
                            validationIssues.Add(AlarmIssue(rowIndex, displayForUnknown, suppliedKey, null,
                                "Unknown Alarm field '" + entry.Key + "' for alarm type '" + plan.Subtype.Wire
                                + "'; allowed fields are: "
                                + string.Join(", ", subtypeFields.Select(f => f.Domain)) + "."));
                            continue;
                        }

                        if (plan.PatchByDomain.ContainsKey(domainField.Domain))
                        {
                            validationIssues.Add(AlarmIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                                "Field '" + domainField.Domain + "' was supplied more than once (case-insensitively)."));
                            continue;
                        }

                        plan.PatchByDomain[domainField.Domain] = entry.Value;
                    }

                    foreach (DomainField domainField in subtypeFields)
                    {
                        if (domainField.Dbf == null)
                        {
                            continue; // type discriminator: validated below, never stored
                        }

                        object rawValue;
                        if (!plan.PatchByDomain.TryGetValue(domainField.Domain, out rawValue))
                        {
                            continue;
                        }

                        string storage;
                        if (!TryConvertAlarmValue(domainField, rawValue, rowIndex, plan, validationIssues, out storage))
                        {
                            continue;
                        }

                        DbfFieldDefinition headerField = plan.TargetTable.Table.FindField(domainField.Dbf);
                        string headerName = headerField != null ? headerField.Name : domainField.Dbf;
                        if (domainField.Domain == "name")
                        {
                            storage = storage.Trim();
                            plan.Name = storage;
                        }

                        plan.StorageByHeaderField[headerName] = storage;
                    }

                    ValidateSuppliedAlarmType(plan, validationIssues);

                    if (!plan.PatchByDomain.ContainsKey("name"))
                    {
                        validationIssues.Add(AlarmIssue(rowIndex, null, "name", "TAG",
                            "Alarm field 'name' is required for every row."));
                    }
                    else if (plan.Name.Length == 0)
                    {
                        validationIssues.Add(AlarmIssue(rowIndex, plan.Name, "name", "TAG",
                            "Alarm field 'name' must be non-empty."));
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

                    // Identity resolution scope (project-wide across subtypes):
                    // an own live row of a DIFFERENT subtype fails first, then
                    // the own row(s) of the record's subtype (patch target /
                    // own duplicates), then an Include-only live TAG in any
                    // subtype table.
                    List<SubtypeMatch> ownCrossMatches = new List<SubtypeMatch>();
                    if (plan.Name.Length > 0)
                    {
                        foreach (AlarmSubtypeInfo otherSubtype in Subtypes)
                        {
                            if (otherSubtype.Order == plan.Subtype.Order)
                            {
                                continue;
                            }

                            AddSubtypeMatches(GetAlarmTable(chain.Own, otherSubtype), otherSubtype, plan.Name, ownCrossMatches);
                        }
                    }

                    List<DbfRecord> ownMatches = new List<DbfRecord>();
                    if (plan.Name.Length > 0)
                    {
                        foreach (DbfRecord record in plan.TargetTable.Table.Records)
                        {
                            if (!record.IsDeleted
                                && string.Equals(FieldString(record.Values, "TAG"), plan.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                ownMatches.Add(record);
                            }
                        }
                    }

                    if (ownCrossMatches.Count > 0)
                    {
                        List<object> matchEntries = new List<object>();
                        List<string> subtypeWires = new List<string>();
                        foreach (SubtypeMatch match in ownCrossMatches)
                        {
                            subtypeWires.Add(match.Subtype.Wire);
                            matchEntries.Add(new Dictionary<string, object>
                            {
                                { "subtype", match.Subtype.Wire },
                                { "record_indexes", match.Records.Select(r => (object)r.Index).ToList() }
                            });
                        }

                        duplicateEntries.Add(new Dictionary<string, object>
                        {
                            { "kind", "cross_subtype_duplicate" },
                            { "name", plan.Name },
                            { "row_index", rowIndex },
                            { "source_project", chain.Own.Name },
                            { "subtypes", subtypeWires.Cast<object>().ToList() },
                            { "matches", matchEntries }
                        });
                        duplicateIssues.Add(AlarmIssue(rowIndex, plan.Name, "name", "TAG",
                            "Alarm '" + plan.Name + "' already exists live on an "
                            + string.Join("/", subtypeWires) + " alarm row in the own Project '"
                            + chain.Own.Name + "'; alarm identity (TAG) is project-wide across subtypes,"
                            + " so a " + plan.Subtype.Wire + " write would clash with that row."));
                    }
                    else if (ownMatches.Count > 1)
                    {
                        duplicateEntries.Add(new Dictionary<string, object>
                        {
                            { "kind", "own_duplicate" },
                            { "name", plan.Name },
                            { "row_index", rowIndex },
                            { "count", ownMatches.Count },
                            { "record_indexes", ownMatches.Select(r => (object)r.Index).ToList() }
                        });
                        duplicateIssues.Add(AlarmIssue(rowIndex, plan.Name, "name", "TAG",
                            "Alarm '" + plan.Name + "' matches " + ownMatches.Count
                            + " live " + plan.Subtype.Wire + " rows in the own Project; the patch target is ambiguous."));
                    }
                    else if (ownMatches.Count == 1)
                    {
                        plan.Existing = ownMatches[0];
                    }
                    else if (plan.Name.Length > 0)
                    {
                        List<string> includeSources;
                        if (includeSourcesByTag.TryGetValue(plan.Name, out includeSources) && includeSources.Count > 0)
                        {
                            HashSet<string> includeSubtypes;
                            includeSubtypesByTag.TryGetValue(plan.Name, out includeSubtypes);
                            List<string> subtypeList = includeSubtypes != null
                                ? Subtypes.Where(s => includeSubtypes.Contains(s.Wire)).Select(s => s.Wire).ToList()
                                : new List<string>();
                            duplicateEntries.Add(new Dictionary<string, object>
                            {
                                { "kind", "include_duplicate" },
                                { "name", plan.Name },
                                { "row_index", rowIndex },
                                { "source_projects", includeSources.Cast<object>().ToList() },
                                { "subtypes", subtypeList.Cast<object>().ToList() }
                            });
                            duplicateIssues.Add(AlarmIssue(rowIndex, plan.Name, "name", "TAG",
                                "Alarm '" + plan.Name + "' already exists live in Include Project(s) "
                                + string.Join(", ", includeSources) + " (subtype(s): "
                                + string.Join(", ", subtypeList) + "); creating it in '" + chain.Own.Name
                                + "' would shadow the Include row."));
                        }
                    }

                    Dictionary<string, object> merged = new Dictionary<string, object>();
                    if (plan.Existing != null)
                    {
                        foreach (DbfFieldDefinition field in plan.TargetTable.Table.Fields)
                        {
                            object existingValue;
                            plan.Existing.Values.TryGetValue(field.Name, out existingValue);
                            merged[field.Name] = existingValue;
                        }
                    }
                    else
                    {
                        merged = plan.TargetTable.Table.DecodeRecord(plan.TargetTable.Table.CreateBlankRecordBytes());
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
                        Dictionary<string, object> issue = AlarmIssue(rowIndex, plan.Name, "cluster", "CLUSTER",
                            "Field 'cluster' references Cluster '" + mergedCluster + "', which does not exist as a live cluster row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "cluster";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedCluster } };
                        validationIssues.Add(issue);
                    }

                    string mergedCategory = FieldString(merged, "CATEGORY");
                    if (mergedCategory.Length > 0 && !references.CategoryNamesUpper.Contains(mergedCategory.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = AlarmIssue(rowIndex, plan.Name, "category", "CATEGORY",
                            "Field 'category' references Alarm Category '" + mergedCategory + "', which does not exist as a live category.DBF CATEGORY in the Project or its Include chain.");
                        issue["referenced_table"] = "alarm_category";
                        issue["referenced_dbf_file"] = DomainTableCatalog.Get(DomainTable.AlarmCategory).CanonicalDbfFileName;
                        issue["referenced_key"] = new Dictionary<string, object> { { "CATEGORY", mergedCategory } };
                        validationIssues.Add(issue);
                    }

                    string mergedEquipment = FieldString(merged, "EQUIP");
                    if (mergedEquipment.Length > 0 && !references.EquipmentNamesUpper.Contains(mergedEquipment.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = AlarmIssue(rowIndex, plan.Name, "equipment", "EQUIP",
                            "Field 'equipment' references Equipment '" + mergedEquipment + "', which does not exist as a live equip row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "equipment";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedEquipment } };
                        validationIssues.Add(issue);
                    }

                    if (plan.Subtype.Order == 0)
                    {
                        ValidateSourceReference(plan, "var_a", "VAR_A", merged, references, validationIssues, expressionWarnings);
                        ValidateSourceReference(plan, "var_b", "VAR_B", merged, references, validationIssues, expressionWarnings);
                    }
                    else if (plan.Subtype.Order == 1)
                    {
                        ValidateSourceReference(plan, "var", "VAR", merged, references, validationIssues, expressionWarnings);
                        ValidateNumericAnalogField(plan, "setpoint", "SETPOINT", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "high_high", "HIGHHIGH", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "high", "HIGH", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "low", "LOW", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "low_low", "LOWLOW", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "deviation", "DEVIATION", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "rate", "RATE", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "deadband", "DEADBAND", merged, validationIssues, false);
                        ValidateNumericAnalogField(plan, "hh_delay", "HHDELAY", merged, validationIssues, true);
                        ValidateNumericAnalogField(plan, "h_delay", "HDELAY", merged, validationIssues, true);
                        ValidateNumericAnalogField(plan, "l_delay", "LDELAY", merged, validationIssues, true);
                        ValidateNumericAnalogField(plan, "ll_delay", "LLDELAY", merged, validationIssues, true);
                        ValidateNumericAnalogField(plan, "dev_delay", "DEVDELAY", merged, validationIssues, true);
                    }
                    else
                    {
                        ValidateSourceReference(plan, "expr", "EXPR", merged, references, validationIssues, expressionWarnings);
                    }

                    CollectWidthIssues(plan.TargetTable, plan.StorageByHeaderField, rowIndex, plan.Name,
                        delegate (string dbfField) { return DomainFieldForDbf(FieldsForSubtype(plan.Subtype.Order), dbfField); },
                        plan.TargetTable.ActualFileName, overflowIssues, validationIssues);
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
                        duplicateIssues.Add(AlarmIssue(dupIndex, display, "name", "TAG",
                            "Alarm name '" + display + "' appears more than once in the batch (rows "
                            + string.Join(", ", pair.Value) + ", case-insensitive)."));
                    }
                }

                AlarmPlan primaryPlan = plans[0];
                ThrowBulkErrors(chain.Own.Name, primaryPlan.TargetTable,
                    primaryPlan.Subtype.Definition.WireName, primaryPlan.TargetTable.ActualFileName,
                    "Alarm", overflowIssues, duplicateIssues, validationIssues, duplicateEntries);

                List<LoadedTable> affectedTables = new List<LoadedTable>();
                List<AlarmSubtypeInfo> affectedSubtypes = new List<AlarmSubtypeInfo>();
                foreach (AlarmPlan plan in plans)
                {
                    if (!affectedTables.Contains(plan.TargetTable))
                    {
                        affectedTables.Add(plan.TargetTable);
                        affectedSubtypes.Add(plan.Subtype);
                    }
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>();
                foreach (LoadedTable affected in affectedTables)
                {
                    backups.Add(BackupTable(chain.Own.Name, affected, operationId, operationTimestamp));
                }

                List<object> created = new List<object>();
                List<object> updated = new List<object>();
                foreach (AlarmPlan plan in plans)
                {
                    LoadedTable targetTable = plan.TargetTable;
                    if (plan.Existing != null)
                    {
                        byte[] raw = (byte[])plan.Existing.RawBytes.Clone();
                        foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                        {
                            DbfFieldDefinition field = targetTable.Table.FindField(entry.Key);
                            targetTable.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        plan.Existing.RawBytes = raw;
                        plan.Existing.Values = plan.Merged;
                        updated.Add(plan.Name);
                    }
                    else
                    {
                        byte[] raw = targetTable.Table.CreateBlankRecordBytes();
                        foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                        {
                            DbfFieldDefinition field = targetTable.Table.FindField(entry.Key);
                            targetTable.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        targetTable.Table.Records.Add(new DbfRecord(targetTable.Table.Records.Count, false, raw, plan.Merged));
                        created.Add(plan.Name);
                    }
                }

                foreach (LoadedTable affected in affectedTables)
                {
                    WriteTableAtomically(affected, chain.Own.Directory);
                    DeleteStaleIndex(chain.Own.Directory, affected.ActualFileName);
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", chain.Own.Name },
                    { "table", primaryPlan.Subtype.Definition.WireName },
                    { "dbf_file", primaryPlan.TargetTable.ActualFileName },
                    { "tables", affectedSubtypes.Select(s => (object)s.Definition.WireName).ToList() },
                    { "dbf_files", affectedTables.Select(t => (object)t.ActualFileName).ToList() },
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

        private static AlarmSubtypeInfo ResolveRowSubtype(Dictionary<string, object> rowObject)
        {
            foreach (KeyValuePair<string, object> entry in rowObject)
            {
                if (!string.Equals((entry.Key ?? string.Empty).Trim(), "type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string text = entry.Value as string;
                if (text == null)
                {
                    return SubtypeByWire("digital");
                }

                string trimmed = text.Trim();
                if (trimmed.Length == 0)
                {
                    return SubtypeByWire("digital");
                }

                AlarmSubtypeInfo subtype = SubtypeByWire(trimmed);
                return subtype ?? SubtypeByWire("digital");
            }

            return SubtypeByWire("digital");
        }

        private static void ValidateSuppliedAlarmType(AlarmPlan plan, List<object> validationIssues)
        {
            object rawValue;
            if (!plan.PatchByDomain.TryGetValue("type", out rawValue) || rawValue == null)
            {
                return;
            }

            string text = rawValue as string;
            if (text == null)
            {
                validationIssues.Add(AlarmIssue(plan.RowIndex, plan.Name, "type", null,
                    "Field 'type' must be a string ('digital', 'analog', or 'advanced') or null."));
                return;
            }

            string trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                return;
            }

            if (SubtypeByWire(trimmed) != null)
            {
                return;
            }

            validationIssues.Add(AlarmIssue(plan.RowIndex, plan.Name, "type", null,
                "Field 'type' value '" + trimmed + "' is not a valid alarm type; valid types are: digital, analog, advanced."));
        }

        private static void ValidateNumericAnalogField(
            AlarmPlan plan,
            string domainField,
            string dbfField,
            Dictionary<string, object> merged,
            List<object> validationIssues,
            bool allowTimeShape)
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

            if (allowTimeShape && IsTimeDelayShape(value))
            {
                return;
            }

            validationIssues.Add(AlarmIssue(plan.RowIndex, plan.Name, domainField, dbfField,
                "Field '" + domainField + "' value '" + value + "' must be a number"
                + (allowTimeShape ? " or an hh:mm:ss time value" : "")
                + " (invariant culture) when non-empty."));
        }

        private static bool IsTimeDelayShape(string value)
        {
            string[] parts = value.Split(':');
            if (parts.Length != 3)
            {
                return false;
            }

            if (parts[0].Length < 1 || parts[0].Length > 2 || parts[1].Length != 2 || parts[2].Length != 2)
            {
                return false;
            }

            int hours;
            int minutes;
            int seconds;
            return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
                && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                && minutes <= 59 && seconds <= 59;
        }

        private static void ValidateSourceReference(
            AlarmPlan plan,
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

            if (IsPlainToken(value))
            {
                string normalized = value.StartsWith("\\", StringComparison.Ordinal)
                    ? value.Substring(1)
                    : value;
                if (!references.VariableTagNamesUpper.Contains(normalized.ToUpperInvariant()))
                {
                    Dictionary<string, object> issue = AlarmIssue(plan.RowIndex, plan.Name, domainField, dbfField,
                        "Field '" + domainField + "' value '" + value + "' is a plain-token reference that does not resolve"
                        + " to a live Variable Tag NAME in the Project or its Include chain.");
                    issue["referenced_table"] = "variable_tags";
                    issue["referenced_key"] = new Dictionary<string, object> { { "NAME", value } };
                    validationIssues.Add(issue);
                }

                return;
            }

            expressionWarnings.Add(
                "unresolved_reference: alarms[" + plan.RowIndex + "] alarm '" + plan.Name + "' field '" + domainField
                + "' value '" + value + "' is expression-shaped and was not resolved against live Variable Tags (non-blocking).");
        }

        /// <summary>
        /// Plain-token test shared by every alarm source field: an optional
        /// single leading backslash, then one or more identifier segments
        /// (<c>[A-Za-z_][A-Za-z0-9_]*</c>) separated by '.' or '\'. Anything
        /// with spaces, operators, parens, quotes, empty segments, or a
        /// doubled leading backslash is expression-shaped, not plain.
        /// </summary>
        private static bool IsPlainToken(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            string candidate = value.StartsWith("\\", StringComparison.Ordinal)
                ? value.Substring(1)
                : value;
            if (candidate.Length == 0)
            {
                return false;
            }

            int segmentStart = 0;
            for (int i = 0; i <= candidate.Length; i++)
            {
                if (i != candidate.Length && candidate[i] != '.' && candidate[i] != '\\')
                {
                    continue;
                }

                if (i == segmentStart)
                {
                    return false;
                }

                if (!IsIdentifierStart(candidate[segmentStart]))
                {
                    return false;
                }

                for (int j = segmentStart + 1; j < i; j++)
                {
                    char c = candidate[j];
                    if (!IsIdentifierStart(c) && !(c >= '0' && c <= '9'))
                    {
                        return false;
                    }
                }

                segmentStart = i + 1;
            }

            return true;
        }

        private static bool IsIdentifierStart(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
        }

        private static void AddSubtypeMatches(LoadedTable table, AlarmSubtypeInfo subtype, string name, List<SubtypeMatch> matches)
        {
            if (table == null)
            {
                return;
            }

            List<DbfRecord> found = table.Table.Records
                .Where(r => !r.IsDeleted
                    && string.Equals(FieldString(r.Values, "TAG"), name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (found.Count > 0)
            {
                matches.Add(new SubtypeMatch { Subtype = subtype, Records = found });
            }
        }

        private static void BuildIncludeAlarmSources(
            ChainResult chain,
            out Dictionary<string, List<string>> sourcesByTag,
            out Dictionary<string, HashSet<string>> subtypesByTag)
        {
            sourcesByTag = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            subtypesByTag = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn)
                {
                    continue;
                }

                foreach (AlarmSubtypeInfo subtype in Subtypes)
                {
                    LoadedTable table = GetAlarmTable(project, subtype);
                    if (table == null)
                    {
                        continue;
                    }

                    HashSet<string> seenInProjectSubtype = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (DbfRecord record in table.Table.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        string liveTag = FieldString(record.Values, "TAG");
                        if (liveTag.Length == 0 || !seenInProjectSubtype.Add(liveTag))
                        {
                            continue;
                        }

                        List<string> sources;
                        if (!sourcesByTag.TryGetValue(liveTag, out sources))
                        {
                            sources = new List<string>();
                            sourcesByTag[liveTag] = sources;
                        }

                        if (!sources.Contains(project.Name))
                        {
                            sources.Add(project.Name);
                        }

                        HashSet<string> wires;
                        if (!subtypesByTag.TryGetValue(liveTag, out wires))
                        {
                            wires = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            subtypesByTag[liveTag] = wires;
                        }

                        wires.Add(subtype.Wire);
                    }
                }
            }
        }

        private static bool TryConvertAlarmValue(
            DomainField domainField,
            object rawValue,
            int rowIndex,
            AlarmPlan plan,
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

            if (domainField.Numeric && IsNumericValue(rawValue))
            {
                storage = TopologyToolArguments.Stringify(rawValue);
                return true;
            }

            validationIssues.Add(AlarmIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                "Field '" + domainField.Domain + "' must be " + (domainField.Numeric
                    ? "a string, number, or null."
                    : "a string or null.")));
            return false;
        }

        // ------------------------------------------------------------------
        // delete_alarms (digital / analog / advanced)
        // ------------------------------------------------------------------

        /// <summary>
        /// Logical deletes of alarms in the own Project only (any subtype),
        /// all-or-nothing, with no <c>force</c> parameter (leaf records:
        /// nothing depends on an alarm row in the DBF domain). Every name
        /// must match exactly one live own-Project row in whichever single
        /// subtype table holds it; a name live on more than one own row
        /// (same subtype, or across subtypes) fails as ambiguous and missing
        /// names fail (<c>not_found</c> listing them) before any write. Every
        /// affected subtype table is backed up under the single
        /// <c>operation_id</c> before any swap or index rebuild.
        /// </summary>
        public ToolResult DeleteAlarms(IReadOnlyDictionary<string, object> arguments)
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

                List<LoadedTable> ownTables = Subtypes
                    .Select(s => LoadOwnOptionalAlarmSubtype(ownDirectory, ownDisplayName, s))
                    .ToList();
                int primaryOrder = -1;
                for (int i = 0; i < ownTables.Count; i++)
                {
                    if (ownTables[i] != null)
                    {
                        primaryOrder = i;
                        break;
                    }
                }

                if (primaryOrder < 0)
                {
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "No alarm tables (digalm.dbf/anaalm.dbf/advalm.dbf) were found in Project '" + ownDisplayName + "'.",
                        new Dictionary<string, object>
                        {
                            { "table", DomainTableCatalog.Get(DomainTable.DigitalAlarm).WireName },
                            { "dbf_file", DomainTableCatalog.Get(DomainTable.DigitalAlarm).CanonicalDbfFileName },
                            { "project_name", ownDisplayName },
                            { "reason", "alarm_tables_missing" }
                        });
                }

                AlarmSubtypeInfo primarySubtype = Subtypes[primaryOrder];
                LoadedTable primaryTable = ownTables[primaryOrder];

                List<string> missing = new List<string>();
                List<object> duplicateIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<DbfRecord> targets = new List<DbfRecord>();
                List<LoadedTable> targetTables = new List<LoadedTable>();
                List<AlarmSubtypeInfo> targetSubtypes = new List<AlarmSubtypeInfo>();
                List<string> deletedNames = new List<string>();

                foreach (string name in names)
                {
                    List<SubtypeMatch> matchesBySubtype = new List<SubtypeMatch>();
                    int totalMatches = 0;
                    foreach (AlarmSubtypeInfo subtype in Subtypes)
                    {
                        LoadedTable table = ownTables[subtype.Order];
                        if (table == null)
                        {
                            continue;
                        }

                        List<SubtypeMatch> found = new List<SubtypeMatch>();
                        AddSubtypeMatches(table, subtype, name, found);
                        if (found.Count > 0)
                        {
                            matchesBySubtype.Add(found[0]);
                            totalMatches += found[0].Records.Count;
                        }
                    }

                    if (totalMatches == 0)
                    {
                        missing.Add(name);
                        continue;
                    }

                    if (totalMatches > 1)
                    {
                        if (matchesBySubtype.Count == 1)
                        {
                            SubtypeMatch only = matchesBySubtype[0];
                            duplicateEntries.Add(new Dictionary<string, object>
                            {
                                { "name", name },
                                { "subtype", only.Subtype.Wire },
                                { "count", only.Records.Count },
                                { "record_indexes", only.Records.Select(r => (object)r.Index).ToList() }
                            });
                            duplicateIssues.Add(TopologyToolArguments.Issue(
                                "Alarm '" + name + "' matches " + only.Records.Count
                                + " live " + only.Subtype.Wire + " rows in the own Project; deletion is ambiguous.", "names"));
                        }
                        else
                        {
                            List<object> matchEntries = new List<object>();
                            List<string> subtypeWires = new List<string>();
                            foreach (SubtypeMatch match in matchesBySubtype)
                            {
                                subtypeWires.Add(match.Subtype.Wire);
                                matchEntries.Add(new Dictionary<string, object>
                                {
                                    { "subtype", match.Subtype.Wire },
                                    { "record_indexes", match.Records.Select(r => (object)r.Index).ToList() }
                                });
                            }

                            duplicateEntries.Add(new Dictionary<string, object>
                            {
                                { "kind", "cross_subtype_duplicate" },
                                { "name", name },
                                { "count", totalMatches },
                                { "subtypes", subtypeWires.Cast<object>().ToList() },
                                { "matches", matchEntries }
                            });
                            duplicateIssues.Add(TopologyToolArguments.Issue(
                                "Alarm '" + name + "' is live on multiple alarm subtypes ("
                                + string.Join(", ", subtypeWires)
                                + ") in the own Project; deletion is ambiguous.", "names"));
                        }

                        continue;
                    }

                    SubtypeMatch single = matchesBySubtype[0];
                    targets.Add(single.Records[0]);
                    targetTables.Add(ownTables[single.Subtype.Order]);
                    targetSubtypes.Add(single.Subtype);
                    deletedNames.Add(FieldString(single.Records[0].Values, "TAG"));
                }

                if (duplicateIssues.Count > 0)
                {
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", primarySubtype.Definition.WireName },
                        { "dbf_file", primaryTable.ActualFileName },
                        { "issues", duplicateIssues },
                        { "duplicates", duplicateEntries }
                    };
                    throw new ToolException(
                        ToolErrorCode.Duplicate,
                        primaryTable.ActualFileName + " already contains duplicate live records for one or more requested names; no values were deleted.",
                        details);
                }

                if (missing.Count > 0)
                {
                    List<object> issues = missing.Select(n => (object)TopologyToolArguments.Issue(
                        "Alarm '" + n + "' is not a live alarm row in Project '" + ownDisplayName + "'.", "names")).ToList();
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", primarySubtype.Definition.WireName },
                        { "dbf_file", primaryTable.ActualFileName },
                        { "names", names.Cast<object>().ToList() },
                        { "missing_names", missing.Cast<object>().ToList() },
                        { "issues", issues }
                    };
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "One or more Alarm(s) are not live alarm rows in the own Project; no values were deleted.",
                        details);
                }

                List<LoadedTable> affectedTables = new List<LoadedTable>();
                List<AlarmSubtypeInfo> affectedSubtypes = new List<AlarmSubtypeInfo>();
                for (int i = 0; i < targetTables.Count; i++)
                {
                    if (!affectedTables.Contains(targetTables[i]))
                    {
                        affectedTables.Add(targetTables[i]);
                        affectedSubtypes.Add(targetSubtypes[i]);
                    }
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>();
                foreach (LoadedTable affected in affectedTables)
                {
                    backups.Add(BackupTable(ownDisplayName, affected, operationId, operationTimestamp));
                }

                foreach (DbfRecord target in targets)
                {
                    byte[] raw = (byte[])target.RawBytes.Clone();
                    DbfTableFile.SetRecordDeleted(raw, true);
                    target.RawBytes = raw;
                    target.IsDeleted = true;
                }

                foreach (LoadedTable affected in affectedTables)
                {
                    WriteTableAtomically(affected, ownDirectory);
                    DeleteStaleIndex(ownDirectory, affected.ActualFileName);
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", ownDisplayName },
                    { "table", targetSubtypes[0].Definition.WireName },
                    { "dbf_file", targetTables[0].ActualFileName },
                    { "tables", affectedSubtypes.Select(s => (object)s.Definition.WireName).ToList() },
                    { "dbf_files", affectedTables.Select(t => (object)t.ActualFileName).ToList() },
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
                    "The " + noun + " batch contains duplicate alarm name(s); no values were written.",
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

        private static Dictionary<string, object> AlarmIssue(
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
            Func<string, DomainField> domainFieldForDbf,
            string dbfDisplayName,
            List<object> overflowIssues,
            List<object> validationIssues)
        {
            foreach (KeyValuePair<string, string> entry in storageByHeaderField)
            {
                DbfFieldDefinition headerField = own.Table.FindField(entry.Key);
                if (headerField == null)
                {
                    DomainField domainField = domainFieldForDbf(entry.Key);
                    validationIssues.Add(AlarmIssue(rowIndex, planName,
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
                    DomainField domainField = domainFieldForDbf(headerField.Name);
                    Dictionary<string, object> issue = AlarmIssue(rowIndex, planName,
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

        private static DomainField DomainFieldForDbf(DomainField[] fields, string dbfField)
        {
            foreach (DomainField field in fields)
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
                        { "message", "names[" + i + "] must be a string Alarm name." }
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
                    "Alarm name '" + display[pair.Key] + "' was supplied more than once (case-insensitively).", "names"));
            }

            if (dupIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'names' contains duplicate Alarm name(s); no values were deleted.",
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
        // Reference sets (cluster / category / equipment / variable tags)
        // ------------------------------------------------------------------

        private sealed class ReferenceSets
        {
            public readonly HashSet<string> ClusterNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> CategoryNamesUpper = new HashSet<string>(StringComparer.Ordinal);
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

                if (TryLoadTableByFileName(project.Directory, DomainTableCatalog.Get(DomainTable.AlarmCategory).CanonicalDbfFileName, out loaded, out found, out parseError))
                {
                    AddLiveNames(loaded, "CATEGORY", references.CategoryNamesUpper);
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
            public LoadedTable CategoryTable;
            public LoadedTable DigitalTable;
            public LoadedTable AnalogTable;
            public LoadedTable AdvancedTable;
        }

        private static LoadedTable GetAlarmTable(ChainProject project, AlarmSubtypeInfo subtype)
        {
            switch (subtype.Order)
            {
                case 0:
                    return project.DigitalTable;
                case 1:
                    return project.AnalogTable;
                default:
                    return project.AdvancedTable;
            }
        }

        private static void SetAlarmTable(ChainProject project, AlarmSubtypeInfo subtype, LoadedTable loaded)
        {
            switch (subtype.Order)
            {
                case 0:
                    project.DigitalTable = loaded;
                    break;
                case 1:
                    project.AnalogTable = loaded;
                    break;
                default:
                    project.AdvancedTable = loaded;
                    break;
            }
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

        private void LoadChainCategoryTables(ChainResult chain)
        {
            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.AlarmCategory);
            HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn || project.CategoryTable != null)
                {
                    continue;
                }

                LoadedTable loaded;
                bool found;
                string parseError;
                if (TryLoadTableByFileName(project.Directory, definition.CanonicalDbfFileName, out loaded, out found, out parseError))
                {
                    if (loaded.Table.FindField("CATEGORY") == null)
                    {
                        string invalidWarning = "include_chain_broken: Include Project '" + project.Name + "' category.DBF has no CATEGORY field; its Alarm Categories were skipped.";
                        if (warned.Add(project.Name))
                        {
                            chain.Warnings.Add(invalidWarning);
                        }

                        continue;
                    }

                    loaded.Definition = definition;
                    project.CategoryTable = loaded;
                    continue;
                }

                string warning = !found
                    ? "include_chain_broken: Include Project '" + project.Name + "' has no category.DBF; its Alarm Categories were skipped."
                    : "include_chain_broken: Include Project '" + project.Name + "' category.DBF is not readable (" + parseError + "); its Alarm Categories were skipped.";
                if (warned.Add(project.Name))
                {
                    chain.Warnings.Add(warning);
                }
            }
        }

        private void LoadChainAlarmTables(ChainResult chain)
        {
            HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn)
                {
                    continue;
                }

                foreach (AlarmSubtypeInfo subtype in Subtypes)
                {
                    if (GetAlarmTable(project, subtype) != null)
                    {
                        continue;
                    }

                    LoadedTable loaded;
                    bool found;
                    string parseError;
                    if (TryLoadTableByFileName(project.Directory, subtype.Definition.CanonicalDbfFileName, out loaded, out found, out parseError))
                    {
                        if (loaded.Table.FindField("TAG") == null)
                        {
                            string invalidWarning = "include_chain_broken: Include Project '" + project.Name + "' "
                                + subtype.Definition.CanonicalDbfFileName + " has no TAG field; its " + subtype.Label + " were skipped.";
                            if (warned.Add(project.Name + "|" + subtype.Wire))
                            {
                                chain.Warnings.Add(invalidWarning);
                            }

                            continue;
                        }

                        loaded.Definition = subtype.Definition;
                        SetAlarmTable(project, subtype, loaded);
                        continue;
                    }

                    string warning = !found
                        ? "include_chain_broken: Include Project '" + project.Name + "' has no " + subtype.Definition.CanonicalDbfFileName + "; its " + subtype.Label + " were skipped."
                        : "include_chain_broken: Include Project '" + project.Name + "' " + subtype.Definition.CanonicalDbfFileName + " is not readable (" + parseError + "); its " + subtype.Label + " were skipped.";
                    if (warned.Add(project.Name + "|" + subtype.Wire))
                    {
                        chain.Warnings.Add(warning);
                    }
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

        private LoadedTable LoadOwnCategoryTable(ChainProject own)
        {
            LoadedTable loaded = LoadOwnTable(own.Directory, own.Name,
                DomainTableCatalog.Get(DomainTable.AlarmCategory), "CATEGORY", "alarm_category_table_missing");
            own.CategoryTable = loaded;
            return loaded;
        }

        private LoadedTable LoadOwnDigitalTable(ChainProject own)
        {
            LoadedTable loaded = LoadOwnTable(own.Directory, own.Name,
                DomainTableCatalog.Get(DomainTable.DigitalAlarm), "TAG", "digital_alarm_table_missing");
            own.DigitalTable = loaded;
            return loaded;
        }

        private LoadedTable LoadOwnAlarmTable(ChainProject own, AlarmSubtypeInfo subtype)
        {
            LoadedTable loaded = LoadOwnTable(own.Directory, own.Name,
                subtype.Definition, "TAG", subtype.Wire + "_alarm_table_missing");
            SetAlarmTable(own, subtype, loaded);
            return loaded;
        }

        private LoadedTable LoadOwnTable(
            string projectDirectory,
            string projectDisplayName,
            DomainTableDefinition definition,
            string identityField,
            string missingReason)
        {
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTableByFileName(projectDirectory, definition.CanonicalDbfFileName, out loaded, out found, out parseError))
            {
                if (loaded.Table.FindField(identityField) == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table '" + definition.WireName + "' is not a readable dBASE III file: "
                        + definition.CanonicalDbfFileName + " has no " + identityField + " field.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectDisplayName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                definition.CanonicalDbfFileName + " must contain a " + identityField + " field.", "dbf_file")) }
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
                        { "reason", missingReason }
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

        private LoadedTable LoadOwnOptionalAlarmSubtype(ChainProject own, AlarmSubtypeInfo subtype)
        {
            LoadedTable loaded = LoadOwnOptionalAlarmSubtype(own.Directory, own.Name, subtype);
            SetAlarmTable(own, subtype, loaded);
            return loaded;
        }

        private LoadedTable LoadOwnOptionalAlarmSubtype(string projectDirectory, string projectDisplayName, AlarmSubtypeInfo subtype)
        {
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTableByFileName(projectDirectory, subtype.Definition.CanonicalDbfFileName, out loaded, out found, out parseError))
            {
                if (loaded.Table.FindField("TAG") == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table '" + subtype.Definition.WireName + "' is not a readable dBASE III file: "
                        + subtype.Definition.CanonicalDbfFileName + " has no TAG field.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", subtype.Definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectDisplayName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                subtype.Definition.CanonicalDbfFileName + " must contain a TAG field.", "dbf_file")) }
                        }));
                }

                loaded.Definition = subtype.Definition;
                return loaded;
            }

            if (!found)
            {
                return null;
            }

            throw TopologyToolArguments.Validation(
                "Table '" + subtype.Definition.WireName + "' is not a readable dBASE III file: " + parseError,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "table", subtype.Definition.WireName },
                    { "dbf_file", subtype.Definition.CanonicalDbfFileName },
                    { "project_name", projectDisplayName },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(parseError)) }
                }));
        }

        private void LoadOwnAlarmTablesForList(ChainResult chain)
        {
            bool anyPresent = false;
            foreach (AlarmSubtypeInfo subtype in Subtypes)
            {
                LoadedTable loaded = LoadOwnOptionalAlarmSubtype(chain.Own, subtype);
                if (loaded != null)
                {
                    anyPresent = true;
                }
                else
                {
                    chain.Warnings.Add("alarm_table_missing: Project '" + chain.Own.Name + "' has no "
                        + subtype.Definition.CanonicalDbfFileName + "; its " + subtype.Label + " were skipped.");
                }
            }

            if (!anyPresent)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "No alarm tables (digalm.dbf/anaalm.dbf/advalm.dbf) were found in Project '" + chain.Own.Name + "'.",
                    new Dictionary<string, object>
                    {
                        { "table", DomainTableCatalog.Get(DomainTable.DigitalAlarm).WireName },
                        { "dbf_file", DomainTableCatalog.Get(DomainTable.DigitalAlarm).CanonicalDbfFileName },
                        { "project_name", chain.Own.Name },
                        { "reason", "alarm_tables_missing" }
                    });
            }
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
        // (same scheme as TopologyRecordService / VariableTagService)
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
                    "Alarm write tools require a host environment, which is not configured.");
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
