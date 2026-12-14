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

namespace CitechMcp.Core.Parameters
{
    /// <summary>
    /// Project Engineering service behind the V3 Project Parameter tools
    /// (<c>list_parameters</c>, <c>bulk_upsert_parameters</c>,
    /// <c>delete_parameters</c>; ticket #36, ADR-0018). Reuses the
    /// guarded-write pipeline of the Trend / Alarm / Variable Tag
    /// services verbatim (system-block -&gt; <b>Studio Lockout</b> -&gt;
    /// <b>Runtime Lockout</b> -&gt; per-Project write lock -&gt; full
    /// in-memory validation -&gt; external <b>Snapshot Backup</b> -&gt;
    /// atomic same-directory swap -&gt; stale <c>.ndx</c> removal) and the
    /// recursive <b>Include</b> walk (DFS pre-order, visited set, cycle
    /// stack), including the per-service duplication of those helpers.
    ///
    /// Frozen contracts for this ticket (evidence scanned read-only from
    /// the installed Example project on 2026-12-12; verbatim capture in
    /// <c>tests\CitechMcp.Tests\Fixtures\minimal-project\MANIFEST.txt</c>):
    /// <list type="bullet">
    /// <item><b>Parameter identity:</b> <c>(SECTION, NAME)</c> together,
    /// project-wide, matched case-insensitively (caller casing stored).
    /// All 68 live Example (SECTION, NAME) pairs are distinct ignoring
    /// case; no live row has a blank SECTION or NAME.</item>
    /// <item><b>Domain mapping (lean, 4 fields):</b> section-&gt;SECTION,
    /// name-&gt;NAME, value-&gt;DATA, comment-&gt;COMMENT. Widths always
    /// come from the live header at runtime, never hardcoded (shipped:
    /// SECTION 48, NAME 64, DATA 254, COMMENT 48). EDITCODE, LINKED and
    /// TAGGENLINK are not exposed, as with Variable Tags/Trends.</item>
    /// <item><b>Upsert duplicates:</b> duplicate (SECTION, NAME) rows in
    /// the batch and multiple live own-Project rows for one key fail
    /// the whole batch as <c>validation_failed</c> with no writes
    /// (ticket #36 contract). A key live only in an <b>Include</b> does
    /// NOT block creating the own-Project row: parameters are layered
    /// overrides, so the own row shadows the inherited one on read
    /// (both rows still list). Logical deletes do not match:
    /// re-supplying a deleted key takes the create path, exactly like
    /// <c>TrendService</c>.</item>
    /// <item><b>[Page]Startup warning:</b> when the merged
    /// <c>(Page, Startup)</c> value (case-insensitive key) is non-empty
    /// and matches no live <c>PAGES.DBF</c> NAME across the own Project
    /// plus its Include chain, the upsert still succeeds and emits a
    /// non-blocking <c>startup_page_not_found</c> warning.</item>
    /// <item><b>Indexing:</b> no installed project ships a
    /// <c>param.NDX</c> (17 projects scanned 2026-12-12): param.dbf is
    /// not vendor-indexed, so <see cref="ProjectIndexHelper"/> carries
    /// no key for it and writes only remove a stale <c>.ndx</c>, never
    /// requesting a vendor rebuild.</item>
    /// </list>
    /// </summary>
    public sealed class ParameterService
    {
        private const int DefaultLimit = 500;
        private const int MaxLimit = 5000;
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string PagesDbfFileName = "pages.DBF";

        private sealed class DomainField
        {
            public string Domain;
            public string Dbf;
        }

        private static readonly DomainField[] ParameterFields =
        {
            new DomainField { Domain = "section", Dbf = "SECTION" },
            new DomainField { Domain = "name", Dbf = "NAME" },
            new DomainField { Domain = "value", Dbf = "DATA" },
            new DomainField { Domain = "comment", Dbf = "COMMENT" }
        };

        private static readonly Dictionary<string, DomainField> ParameterByName = BuildDomainByName();

        private static Dictionary<string, DomainField> BuildDomainByName()
        {
            Dictionary<string, DomainField> map = new Dictionary<string, DomainField>(StringComparer.OrdinalIgnoreCase);
            foreach (DomainField field in ParameterFields)
            {
                map[field.Domain] = field;
            }

            return map;
        }

        private readonly ToolContext _context;

        public ParameterService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // list_parameters
        // ------------------------------------------------------------------

        private sealed class ParameterCandidate
        {
            public int ProjectOrder;
            public string ProjectDisplay;
            public DbfRecord Record;
            public string Section;
            public string Name;
        }

        /// <summary>
        /// Searches the own Project plus (when <c>include_inherited</c>,
        /// default true) its recursive <b>Include</b> chain (DFS order,
        /// own Project first) for live Project Parameters, annotated with
        /// <c>source_project</c>. <c>section</c>/<c>name</c> filters are
        /// case-insensitive exact matches; paging follows the V2
        /// conventions (limit default 500 clamped to 5000, negatives
        /// rejected, sort by chain order then section then name then
        /// record index). Broken/circular links warn, never fail (own
        /// table must exist and be readable).
        /// </summary>
        public ToolResult ListParameters(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string sectionFilter = OptionalFilter(arguments, "section");
            string nameFilter = OptionalFilter(arguments, "name");
            bool includeInherited = TopologyToolArguments.GetBool(arguments, "include_inherited", true);
            int limit = TopologyToolArguments.GetInt(arguments, "limit", DefaultLimit);
            int offset = TopologyToolArguments.GetInt(arguments, "offset", 0);
            ValidatePaging(limit, offset, projectName);
            if (limit > MaxLimit)
            {
                limit = MaxLimit;
            }

            ChainResult chain = BuildChain(projectName);
            LoadOwnParamTable(chain.Own);
            if (includeInherited)
            {
                LoadChainParamTables(chain);
            }

            List<ChainProject> searched = includeInherited
                ? chain.Projects
                : new List<ChainProject> { chain.Own };

            List<ParameterCandidate> candidates = new List<ParameterCandidate>();
            foreach (ChainProject project in searched)
            {
                if (project.ParamTable == null)
                {
                    continue;
                }

                foreach (DbfRecord record in project.ParamTable.Table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string section = FieldString(record.Values, "SECTION");
                    string name = FieldString(record.Values, "NAME");
                    if (sectionFilter != null && !ValuesEqual(section, sectionFilter))
                    {
                        continue;
                    }

                    if (nameFilter != null && !ValuesEqual(name, nameFilter))
                    {
                        continue;
                    }

                    candidates.Add(new ParameterCandidate
                    {
                        ProjectOrder = project.SearchOrder,
                        ProjectDisplay = project.Name,
                        Record = record,
                        Section = section,
                        Name = name
                    });
                }
            }

            candidates.Sort(delegate (ParameterCandidate left, ParameterCandidate right)
            {
                int byProject = left.ProjectOrder.CompareTo(right.ProjectOrder);
                if (byProject != 0)
                {
                    return byProject;
                }

                int bySection = string.Compare(left.Section, right.Section, StringComparison.OrdinalIgnoreCase);
                if (bySection != 0)
                {
                    return bySection;
                }

                bySection = string.Compare(left.Section, right.Section, StringComparison.Ordinal);
                if (bySection != 0)
                {
                    return bySection;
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
            List<ParameterCandidate> page = candidates.Skip(offset).Take(limit).ToList();

            List<object> parameters = new List<object>();
            foreach (ParameterCandidate candidate in page)
            {
                parameters.Add(BuildParameterRow(candidate.Record.Values, candidate.ProjectDisplay));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "parameters", parameters },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "include_inherited", includeInherited },
                { "chain_projects", searched.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, chain.Warnings);
        }

        private static Dictionary<string, object> BuildParameterRow(
            IReadOnlyDictionary<string, object> values,
            string sourceProject)
        {
            Dictionary<string, object> row = new Dictionary<string, object>();
            foreach (DomainField field in ParameterFields)
            {
                row[field.Domain] = FieldString(values, field.Dbf);
            }

            row["source_project"] = sourceProject;
            return row;
        }

        /// <summary>
        /// Resolves one Project Parameter across the own Project then its
        /// recursive Include chain (DFS, own first; the first live
        /// case-insensitive <c>(SECTION, NAME)</c> row wins, blank values
        /// included, and the resolved value is trimmed). Missing or
        /// unreadable param tables — including a missing own table —
        /// resolve to false rather than throwing, so auxiliary derivations
        /// (ticket #40 <c>StartupCode</c> / <c>[Page]Startup</c> precedence)
        /// can never block their caller.
        /// </summary>
        public bool TryResolveParameterValue(string projectName, string section, string name, out string value)
        {
            value = null;
            ChainResult chain = BuildChain(projectName);
            try
            {
                LoadOwnParamTable(chain.Own);
            }
            catch (ToolException)
            {
                // Lenient by contract: a missing/invalid own param table
                // resolves as absent; Include tables still load below.
            }

            LoadChainParamTables(chain);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.ParamTable == null)
                {
                    continue;
                }

                foreach (DbfRecord record in project.ParamTable.Table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    if (ValuesEqual(FieldString(record.Values, "SECTION"), section)
                        && ValuesEqual(FieldString(record.Values, "NAME"), name))
                    {
                        value = FieldString(record.Values, "DATA");
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Startup-page parameter upsert for
        /// <c>create_graphics_page(set_as_startup: true)</c> (ticket #59,
        /// ADR-0022 scoped ADR-0018 amendment). The caller MUST already
        /// hold the per-Project write lock and MUST already have passed
        /// Studio/Runtime Lockout, so this helper deliberately does NOT
        /// re-acquire the lock and does NOT re-check lockout (re-acquiring
        /// the same file lock in-process would deadlock/fail). It reuses
        /// the exact guarded DBF write pipeline of
        /// <see cref="BulkUpsertParameters"/> (live-header widths,
        /// external <b>Snapshot Backup</b> under the caller's
        /// <paramref name="operationId"/>/<paramref name="operationTimestamp"/>,
        /// atomic same-directory swap, stale <c>.ndx</c> removal) for the
        /// two startup keys: always <c>(Page, Startup)</c>, plus
        /// <c>(MultiMonitors, StartupPageScreen1)</c> when
        /// <c>SA_Include</c> is in the <b>Include</b> chain
        /// (case-insensitive) or the own <c>param.dbf</c> already carries
        /// a <c>[MultiMonitors]</c> row. Returns the Snapshot Backup path.
        /// </summary>
        public string UpsertStartupParametersUnderHeldLock(
            string projectName,
            string pageName,
            string operationId,
            string operationTimestamp,
            out List<Dictionary<string, object>> written)
        {
            written = new List<Dictionary<string, object>>();
            ChainResult chain = BuildChain(projectName);
            LoadedTable own = LoadOwnParamTable(chain.Own);

            bool includeMultiMonitors = false;
            foreach (ChainProject project in chain.Projects)
            {
                if (string.Equals(project.Name, "SA_Include", StringComparison.OrdinalIgnoreCase))
                {
                    includeMultiMonitors = true;
                    break;
                }
            }

            if (!includeMultiMonitors)
            {
                foreach (DbfRecord record in own.Table.Records)
                {
                    if (!record.IsDeleted
                        && ValuesEqual(FieldString(record.Values, "SECTION"), "MultiMonitors"))
                    {
                        includeMultiMonitors = true;
                        break;
                    }
                }
            }

            var plans = new List<ParameterKey>
            {
                new ParameterKey { Section = "Page", Name = "Startup" }
            };
            if (includeMultiMonitors)
            {
                plans.Add(new ParameterKey { Section = "MultiMonitors", Name = "StartupPageScreen1" });
            }

            // Validate and apply all in-memory mutations before taking the
            // Snapshot Backup on disk so a validation failure never leaves an
            // orphaned backup behind.
            foreach (ParameterKey plan in plans)
            {
                UpsertStartupKey(own, plan, pageName);
                written.Add(new Dictionary<string, object>
                {
                    { "section", plan.Section },
                    { "name", plan.Name },
                    { "value", pageName }
                });
            }

            string backup = BackupTable(chain.Own.Name, own, operationId, operationTimestamp);
            WriteTableAtomically(own, chain.Own.Directory);
            DeleteStaleIndex(chain.Own.Directory, own.ActualFileName);
            return backup;
        }

        private static void UpsertStartupKey(LoadedTable own, ParameterKey plan, string pageName)
        {
            var matches = new List<DbfRecord>();
            foreach (DbfRecord record in own.Table.Records)
            {
                if (!record.IsDeleted
                    && ValuesEqual(FieldString(record.Values, "SECTION"), plan.Section)
                    && ValuesEqual(FieldString(record.Values, "NAME"), plan.Name))
                {
                    matches.Add(record);
                }
            }

            if (matches.Count > 1)
            {
                throw TopologyToolArguments.Validation(
                    "Parameter ('" + plan.Section + "', '" + plan.Name + "') matches " + matches.Count
                    + " live rows in the own Project; the startup upsert target is ambiguous.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "section", plan.Section },
                        { "name", plan.Name },
                        { "count", matches.Count },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Startup parameter ('" + plan.Section + "', '" + plan.Name
                                + "') matches multiple live rows in the own Project.", "parameters"))
                        }
                    }));
            }

            DbfFieldDefinition sectionField = own.Table.FindField("SECTION");
            DbfFieldDefinition nameField = own.Table.FindField("NAME");
            DbfFieldDefinition dataField = own.Table.FindField("DATA");
            if (sectionField == null || nameField == null || dataField == null)
            {
                throw TopologyToolArguments.Validation(
                    "Table 'parameter' is not a readable dBASE III file: param.dbf has no SECTION, NAME and DATA fields.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                            "param.dbf must contain SECTION, NAME and DATA fields.", "dbf_file")) }
                    }));
            }

            var storage = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (matches.Count == 0)
            {
                storage[sectionField.Name] = plan.Section;
                storage[nameField.Name] = plan.Name;
            }

            storage[dataField.Name] = pageName;

            foreach (KeyValuePair<string, string> entry in storage)
            {
                DbfFieldDefinition field = own.Table.FindField(entry.Key);
                try
                {
                    own.Table.EncodeField(field, entry.Value);
                }
                catch (DbfFieldEncodeException ex)
                {
                    throw TopologyToolArguments.Validation(
                        "Startup parameter ('" + plan.Section + "', '" + plan.Name + "') value does not fit param.dbf: " + ex.Message,
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "section", plan.Section },
                            { "name", plan.Name },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message, "value")) }
                        }));
                }
            }

            if (matches.Count == 1)
            {
                DbfRecord existing = matches[0];
                byte[] raw = (byte[])existing.RawBytes.Clone();
                own.Table.ApplyFieldValue(raw, dataField, pageName);
                var merged = new Dictionary<string, object>(existing.Values, StringComparer.OrdinalIgnoreCase);
                merged[dataField.Name] = pageName;
                existing.RawBytes = raw;
                existing.Values = merged;
            }
            else
            {
                byte[] raw = own.Table.CreateBlankRecordBytes();
                foreach (KeyValuePair<string, string> entry in storage)
                {
                    own.Table.ApplyFieldValue(raw, own.Table.FindField(entry.Key), entry.Value);
                }

                own.Table.Records.Add(new DbfRecord(
                    own.Table.Records.Count, false, raw, own.Table.DecodeRecord(raw)));
            }
        }

        // ------------------------------------------------------------------
        // bulk_upsert_parameters
        // ------------------------------------------------------------------

        private sealed class ParameterPlan
        {
            public int RowIndex;
            public string Section;
            public string Name;
            public Dictionary<string, object> PatchByDomain;
            public Dictionary<string, string> StorageByHeaderField;
            public Dictionary<string, object> Merged;
            public DbfRecord Existing;
        }

        /// <summary>
        /// Atomic fail-all bulk upsert over <c>param.dbf</c> (identity
        /// <c>(SECTION, NAME)</c>, case-insensitive, caller casing
        /// stored) with patch semantics on merged rows. <c>section</c>
        /// and <c>name</c> are required non-empty on every row; omitted
        /// <c>value</c>/<c>comment</c> keep existing values on patch and
        /// explicit empty/null clears. Every supplied value is
        /// width/ANSI validated against the live header before any
        /// write. Batch duplicates and ambiguous own-Project live
        /// duplicates fail the whole batch as <c>validation_failed</c>;
        /// a key live only in an Include creates an own row that
        /// shadows it. A merged non-empty <c>(Page, Startup)</c> value
        /// matching no live <c>PAGES.DBF</c> NAME across the chain adds
        /// a non-blocking warning.
        /// </summary>
        public ToolResult BulkUpsertParameters(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<object> rawParameters = RequireArray(arguments, "parameters");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                LoadedTable own = LoadOwnParamTable(chain.Own);
                HashSet<string> pageNamesUpper = BuildPageNamesUpper(chain);

                List<object> validationIssues = new List<object>();
                List<object> overflowIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<string> startupWarnings = new List<string>();
                List<ParameterPlan> plans = new List<ParameterPlan>();

                Dictionary<string, List<int>> batchRowsByKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                Dictionary<string, Dictionary<string, object>> batchDisplayByKey =
                    new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);

                for (int rowIndex = 0; rowIndex < rawParameters.Count; rowIndex++)
                {
                    ParameterPlan plan = new ParameterPlan
                    {
                        RowIndex = rowIndex,
                        Section = string.Empty,
                        Name = string.Empty,
                        PatchByDomain = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                        StorageByHeaderField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Existing = null
                    };
                    plans.Add(plan);

                    Dictionary<string, object> rowObject = TopologyToolArguments.AsDictionary(rawParameters[rowIndex]);
                    if (rowObject == null)
                    {
                        validationIssues.Add(ParameterIssue(rowIndex, null, null, "parameters", null,
                            "parameters[" + rowIndex + "] must be an object of Parameter fields."));
                        continue;
                    }

                    foreach (KeyValuePair<string, object> entry in rowObject)
                    {
                        string suppliedKey = (entry.Key ?? string.Empty).Trim();
                        DomainField domainField;
                        if (!ParameterByName.TryGetValue(suppliedKey, out domainField))
                        {
                            string displaySection;
                            string displayName;
                            ExtractIdentity(rowObject, out displaySection, out displayName);
                            validationIssues.Add(ParameterIssue(rowIndex,
                                plan.Section.Length > 0 ? plan.Section : displaySection,
                                plan.Name.Length > 0 ? plan.Name : displayName,
                                suppliedKey, null,
                                "Unknown Parameter field '" + entry.Key + "'; allowed fields are: "
                                + string.Join(", ", ParameterFields.Select(f => f.Domain)) + "."));
                            continue;
                        }

                        if (plan.PatchByDomain.ContainsKey(domainField.Domain))
                        {
                            validationIssues.Add(ParameterIssue(rowIndex, plan.Section, plan.Name,
                                domainField.Domain, domainField.Dbf,
                                "Field '" + domainField.Domain + "' was supplied more than once (case-insensitively)."));
                            continue;
                        }

                        plan.PatchByDomain[domainField.Domain] = entry.Value;
                    }

                    foreach (DomainField domainField in ParameterFields)
                    {
                        object rawValue;
                        if (!plan.PatchByDomain.TryGetValue(domainField.Domain, out rawValue))
                        {
                            continue;
                        }

                        string storage;
                        if (!TryConvertParameterValue(domainField, rawValue, rowIndex, plan, validationIssues, out storage))
                        {
                            continue;
                        }

                        DbfFieldDefinition headerField = own.Table.FindField(domainField.Dbf);
                        string headerName = headerField != null ? headerField.Name : domainField.Dbf;
                        if (domainField.Domain == "section")
                        {
                            plan.Section = storage.Trim();
                        }
                        else if (domainField.Domain == "name")
                        {
                            plan.Name = storage.Trim();
                        }

                        plan.StorageByHeaderField[headerName] = storage;
                    }

                    if (!plan.PatchByDomain.ContainsKey("section"))
                    {
                        validationIssues.Add(ParameterIssue(rowIndex, plan.Section, plan.Name, "section", "SECTION",
                            "Parameter field 'section' is required for every row."));
                    }
                    else if (plan.Section.Length == 0)
                    {
                        validationIssues.Add(ParameterIssue(rowIndex, plan.Section, plan.Name, "section", "SECTION",
                            "Parameter field 'section' must be non-empty."));
                    }

                    if (!plan.PatchByDomain.ContainsKey("name"))
                    {
                        validationIssues.Add(ParameterIssue(rowIndex, plan.Section, plan.Name, "name", "NAME",
                            "Parameter field 'name' is required for every row."));
                    }
                    else if (plan.Name.Length == 0)
                    {
                        validationIssues.Add(ParameterIssue(rowIndex, plan.Section, plan.Name, "name", "NAME",
                            "Parameter field 'name' must be non-empty."));
                    }

                    if (plan.Section.Length > 0 && plan.Name.Length > 0)
                    {
                        string batchKey = IdentityKey(plan.Section, plan.Name);
                        List<int> rowsForKey;
                        if (!batchRowsByKey.TryGetValue(batchKey, out rowsForKey))
                        {
                            rowsForKey = new List<int>();
                            batchRowsByKey[batchKey] = rowsForKey;
                            batchDisplayByKey[batchKey] = KeyObject(plan.Section, plan.Name);
                        }

                        rowsForKey.Add(rowIndex);
                    }

                    List<DbfRecord> ownMatches = new List<DbfRecord>();
                    if (plan.Section.Length > 0 && plan.Name.Length > 0)
                    {
                        foreach (DbfRecord record in own.Table.Records)
                        {
                            if (!record.IsDeleted
                                && ValuesEqual(FieldString(record.Values, "SECTION"), plan.Section)
                                && ValuesEqual(FieldString(record.Values, "NAME"), plan.Name))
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
                            { "section", plan.Section },
                            { "name", plan.Name },
                            { "row_index", rowIndex },
                            { "count", ownMatches.Count },
                            { "record_indexes", ownMatches.Select(r => (object)r.Index).ToList() }
                        });
                        validationIssues.Add(ParameterIssue(rowIndex, plan.Section, plan.Name, null, null,
                            "Parameter ('" + plan.Section + "', '" + plan.Name + "') matches " + ownMatches.Count
                            + " live rows in the own Project; the patch target is ambiguous."));
                    }
                    else if (ownMatches.Count == 1)
                    {
                        plan.Existing = ownMatches[0];
                    }

                    // No include-shadow check: a key live only in an
                    // Include creates an own-Project row (parameters are
                    // layered overrides; both rows list, own first).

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

                    CollectWidthIssues(own, plan.StorageByHeaderField, rowIndex, plan.Section, plan.Name,
                        "param.dbf", overflowIssues, validationIssues);

                    // [Page]Startup non-blocking warning (ADR-0018): the
                    // effective merged value must name a live Graphics
                    // Page somewhere in PAGES.DBF across the chain.
                    if (ValuesEqual(plan.Section, "Page") && ValuesEqual(plan.Name, "Startup"))
                    {
                        string mergedValue = FieldString(merged, "DATA").Trim();
                        if (mergedValue.Length > 0
                            && !pageNamesUpper.Contains(mergedValue.ToUpperInvariant()))
                        {
                            startupWarnings.Add(
                                "startup_page_not_found: parameters[" + rowIndex + "] (Page, Startup) value '"
                                + mergedValue + "' does not match any live Graphics Page NAME in PAGES.DBF"
                                + " across the Project or its Include chain (non-blocking).");
                        }
                    }
                }

                foreach (KeyValuePair<string, List<int>> pair in batchRowsByKey)
                {
                    if (pair.Value.Count < 2)
                    {
                        continue;
                    }

                    Dictionary<string, object> display = batchDisplayByKey[pair.Key];
                    string displaySection = Convert.ToString(display["section"]);
                    string displayName = Convert.ToString(display["name"]);
                    duplicateEntries.Add(new Dictionary<string, object>
                    {
                        { "kind", "batch_duplicate" },
                        { "section", displaySection },
                        { "name", displayName },
                        { "row_indexes", pair.Value.Cast<object>().ToList() }
                    });
                    foreach (int dupIndex in pair.Value.Skip(1))
                    {
                        validationIssues.Add(ParameterIssue(dupIndex, displaySection, displayName, "name", "NAME",
                            "Parameter ('" + displaySection + "', '" + displayName
                            + "') appears more than once in the batch (rows "
                            + string.Join(", ", pair.Value) + ", case-insensitive)."));
                    }
                }

                ThrowBulkErrors(chain.Own.Name, own,
                    DomainTableCatalog.Get(DomainTable.Parameter).WireName, "param.dbf",
                    overflowIssues, validationIssues, duplicateEntries);

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(chain.Own.Name, own, operationId, operationTimestamp)
                };

                List<object> created = new List<object>();
                List<object> updated = new List<object>();
                foreach (ParameterPlan plan in plans)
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
                        updated.Add(KeyObject(plan.Section, plan.Name));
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
                        created.Add(KeyObject(plan.Section, plan.Name));
                    }
                }

                WriteTableAtomically(own, chain.Own.Directory);
                DeleteStaleIndex(chain.Own.Directory, own.ActualFileName);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", chain.Own.Name },
                    { "table", DomainTableCatalog.Get(DomainTable.Parameter).WireName },
                    { "dbf_file", own.ActualFileName },
                    { "operation_id", operationId },
                    { "created", created },
                    { "updated", updated },
                    { "created_count", created.Count },
                    { "updated_count", updated.Count },
                    { "backups", backups.Cast<object>().ToList() }
                };
                List<string> warnings = new List<string>(chain.Warnings);
                warnings.AddRange(startupWarnings);
                return ToolResult.Success(data, warnings);
            }
        }

        private HashSet<string> BuildPageNamesUpper(ChainResult chain)
        {
            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            foreach (ChainProject project in chain.Projects)
            {
                LoadedTable loaded;
                bool found;
                string parseError;
                if (!TryLoadTableByFileName(project.Directory, PagesDbfFileName, out loaded, out found, out parseError))
                {
                    continue;
                }

                if (loaded.Table.FindField("NAME") == null)
                {
                    continue;
                }

                foreach (DbfRecord record in loaded.Table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string name = FieldString(record.Values, "NAME");
                    if (name.Length > 0)
                    {
                        names.Add(name.ToUpperInvariant());
                    }
                }
            }

            return names;
        }

        private static bool TryConvertParameterValue(
            DomainField domainField,
            object rawValue,
            int rowIndex,
            ParameterPlan plan,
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

            if (domainField.Domain == "value" && IsNumericValue(rawValue))
            {
                storage = TopologyToolArguments.Stringify(rawValue);
                return true;
            }

            validationIssues.Add(ParameterIssue(rowIndex, plan.Section, plan.Name, domainField.Domain, domainField.Dbf,
                "Field '" + domainField.Domain + "' must be "
                + (domainField.Domain == "value" ? "a string, number, or null." : "a string or null.")));
            return false;
        }

        // ------------------------------------------------------------------
        // delete_parameters
        // ------------------------------------------------------------------

        private sealed class ParameterKey
        {
            public string Section;
            public string Name;
        }

        /// <summary>
        /// Logical deletes of Project Parameters in the own Project
        /// only, all-or-nothing, keyed by <c>(section, name)</c>. Every
        /// key must match exactly one live own-Project row: missing keys
        /// fail as <c>not_found</c> (listing them), duplicate input keys
        /// and ambiguous live duplicates fail as
        /// <c>validation_failed</c> (ticket #36 contract), before any
        /// write. The param table is backed up under the single
        /// <c>operation_id</c> before any swap.
        /// </summary>
        public ToolResult DeleteParameters(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<ParameterKey> keys = RequireKeysArray(arguments);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string ownDirectory;
                string ownDisplayName;
                RegistryInfo registry = LoadRegistryOrNull();
                ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);

                LoadedTable own = LoadOwnParamTable(ownDirectory, ownDisplayName);

                List<ParameterKey> missing = new List<ParameterKey>();
                List<object> ambiguousIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<DbfRecord> targets = new List<DbfRecord>();
                List<object> deletedKeys = new List<object>();

                foreach (ParameterKey key in keys)
                {
                    List<DbfRecord> matches = own.Table.Records
                        .Where(r => !r.IsDeleted
                            && ValuesEqual(FieldString(r.Values, "SECTION"), key.Section)
                            && ValuesEqual(FieldString(r.Values, "NAME"), key.Name))
                        .ToList();

                    if (matches.Count == 0)
                    {
                        missing.Add(key);
                        continue;
                    }

                    if (matches.Count > 1)
                    {
                        duplicateEntries.Add(new Dictionary<string, object>
                        {
                            { "section", key.Section },
                            { "name", key.Name },
                            { "count", matches.Count },
                            { "record_indexes", matches.Select(r => (object)r.Index).ToList() }
                        });
                        ambiguousIssues.Add(TopologyToolArguments.Issue(
                            "Parameter ('" + key.Section + "', '" + key.Name + "') matches " + matches.Count
                            + " live rows in the own Project; deletion is ambiguous.", "parameters"));
                        continue;
                    }

                    targets.Add(matches[0]);
                    deletedKeys.Add(KeyObject(
                        FieldString(matches[0].Values, "SECTION"),
                        FieldString(matches[0].Values, "NAME")));
                }

                DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Parameter);

                if (ambiguousIssues.Count > 0)
                {
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", definition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "issues", ambiguousIssues },
                        { "duplicates", duplicateEntries }
                    };
                    throw TopologyToolArguments.Validation(
                        "Argument 'parameters' keys match duplicate live rows in the own Project; no values were deleted.",
                        details);
                }

                if (missing.Count > 0)
                {
                    List<object> issues = missing.Select(k => (object)TopologyToolArguments.Issue(
                        "Parameter ('" + k.Section + "', '" + k.Name
                        + "') is not a live parameter row in Project '" + ownDisplayName + "'.", "parameters")).ToList();
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", definition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "parameters", keys.Select(k => (object)KeyObject(k.Section, k.Name)).ToList() },
                        { "missing_parameters", missing.Select(k => (object)KeyObject(k.Section, k.Name)).ToList() },
                        { "issues", issues }
                    };
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "One or more Project Parameter(s) are not live parameter rows in the own Project; no values were deleted.",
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
                    { "deleted", deletedKeys },
                    { "deleted_count", deletedKeys.Count },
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
            List<object> overflowIssues,
            List<object> validationIssues,
            List<object> duplicateEntries)
        {
            if (overflowIssues.Count > 0)
            {
                List<object> allIssues = new List<object>(overflowIssues);
                allIssues.AddRange(validationIssues);
                throw new ToolException(
                    ToolErrorCode.FieldOverflow,
                    "One or more Parameter values exceed their DBF width in system ANSI encoding; no values were written.",
                    BulkDetails(projectName, own, wireName, fallbackDbfFile, allIssues,
                        duplicateEntries.Count > 0 ? duplicateEntries : null));
            }

            if (validationIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Parameter batch failed validation; no values were written.",
                    BulkDetails(projectName, own, wireName, fallbackDbfFile, validationIssues,
                        duplicateEntries.Count > 0 ? duplicateEntries : null));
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

        private static Dictionary<string, object> ParameterIssue(
            int rowIndex,
            string section,
            string name,
            string domainField,
            string dbfField,
            string message)
        {
            Dictionary<string, object> issue = new Dictionary<string, object>
            {
                { "row_index", rowIndex },
                { "section", section },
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

        private static Dictionary<string, object> KeyObject(string section, string name)
        {
            return new Dictionary<string, object>
            {
                { "section", section },
                { "name", name }
            };
        }

        private static string IdentityKey(string section, string name)
        {
            return (section ?? string.Empty).ToUpperInvariant() + "\u001f" + (name ?? string.Empty).ToUpperInvariant();
        }

        private static void CollectWidthIssues(
            LoadedTable own,
            Dictionary<string, string> storageByHeaderField,
            int rowIndex,
            string planSection,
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
                    validationIssues.Add(ParameterIssue(rowIndex, planSection, planName,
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
                    Dictionary<string, object> issue = ParameterIssue(rowIndex, planSection, planName,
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
            foreach (DomainField field in ParameterFields)
            {
                if (field.Dbf != null && string.Equals(field.Dbf, dbfField, StringComparison.OrdinalIgnoreCase))
                {
                    return field;
                }
            }

            return null;
        }

        private static void ExtractIdentity(Dictionary<string, object> rowObject, out string section, out string name)
        {
            section = string.Empty;
            name = string.Empty;
            foreach (KeyValuePair<string, object> entry in rowObject)
            {
                string key = (entry.Key ?? string.Empty).Trim();
                string text = entry.Value as string;
                if (text == null)
                {
                    continue;
                }

                if (string.Equals(key, "section", StringComparison.OrdinalIgnoreCase))
                {
                    section = text.Trim();
                }
                else if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
                {
                    name = text.Trim();
                }
            }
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

        private static List<ParameterKey> RequireKeysArray(IReadOnlyDictionary<string, object> arguments)
        {
            List<object> raw = RequireArray(arguments, "parameters");
            List<object> issues = new List<object>();
            List<ParameterKey> keys = new List<ParameterKey>();

            for (int i = 0; i < raw.Count; i++)
            {
                Dictionary<string, object> rowObject = TopologyToolArguments.AsDictionary(raw[i]);
                if (rowObject == null)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "row_index", i },
                        { "field", "parameters" },
                        { "message", "parameters[" + i + "] must be an object with section and name." }
                    });
                    continue;
                }

                string section = null;
                string name = null;
                bool sectionSeen = false;
                bool nameSeen = false;
                foreach (KeyValuePair<string, object> entry in rowObject)
                {
                    string suppliedKey = (entry.Key ?? string.Empty).Trim();
                    if (string.Equals(suppliedKey, "section", StringComparison.OrdinalIgnoreCase))
                    {
                        if (sectionSeen)
                        {
                            issues.Add(new Dictionary<string, object>
                            {
                                { "row_index", i },
                                { "field", "section" },
                                { "message", "parameters[" + i + "] supplies 'section' more than once (case-insensitively)." }
                            });
                            continue;
                        }

                        sectionSeen = true;
                        section = entry.Value as string;
                        if (section == null)
                        {
                            issues.Add(new Dictionary<string, object>
                            {
                                { "row_index", i },
                                { "field", "section" },
                                { "message", "parameters[" + i + "] field 'section' must be a string." }
                            });
                        }
                        else
                        {
                            section = section.Trim();
                            if (section.Length == 0)
                            {
                                issues.Add(new Dictionary<string, object>
                                {
                                    { "row_index", i },
                                    { "field", "section" },
                                    { "message", "parameters[" + i + "] field 'section' must not be empty." }
                                });
                            }
                        }
                    }
                    else if (string.Equals(suppliedKey, "name", StringComparison.OrdinalIgnoreCase))
                    {
                        if (nameSeen)
                        {
                            issues.Add(new Dictionary<string, object>
                            {
                                { "row_index", i },
                                { "field", "name" },
                                { "message", "parameters[" + i + "] supplies 'name' more than once (case-insensitively)." }
                            });
                            continue;
                        }

                        nameSeen = true;
                        name = entry.Value as string;
                        if (name == null)
                        {
                            issues.Add(new Dictionary<string, object>
                            {
                                { "row_index", i },
                                { "field", "name" },
                                { "message", "parameters[" + i + "] field 'name' must be a string." }
                            });
                        }
                        else
                        {
                            name = name.Trim();
                            if (name.Length == 0)
                            {
                                issues.Add(new Dictionary<string, object>
                                {
                                    { "row_index", i },
                                    { "field", "name" },
                                    { "message", "parameters[" + i + "] field 'name' must not be empty." }
                                });
                            }
                        }
                    }
                    else
                    {
                        issues.Add(new Dictionary<string, object>
                        {
                            { "row_index", i },
                            { "field", suppliedKey },
                            { "message", "parameters[" + i + "] has unknown field '" + entry.Key + "'; allowed fields are: section, name." }
                        });
                    }
                }

                if (!sectionSeen)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "row_index", i },
                        { "field", "section" },
                        { "message", "parameters[" + i + "] field 'section' is required." }
                    });
                }

                if (!nameSeen)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "row_index", i },
                        { "field", "name" },
                        { "message", "parameters[" + i + "] field 'name' is required." }
                    });
                }

                if (section != null && section.Length > 0 && name != null && name.Length > 0)
                {
                    keys.Add(new ParameterKey { Section = section, Name = name });
                }
            }

            if (issues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'parameters' contains invalid parameter key(s).",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", issues }
                    }));
            }

            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            Dictionary<string, ParameterKey> display = new Dictionary<string, ParameterKey>(StringComparer.Ordinal);
            foreach (ParameterKey key in keys)
            {
                string identity = IdentityKey(key.Section, key.Name);
                int count;
                counts.TryGetValue(identity, out count);
                counts[identity] = count + 1;
                if (!display.ContainsKey(identity))
                {
                    display[identity] = key;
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

                ParameterKey shown = display[pair.Key];
                duplicateEntries.Add(new Dictionary<string, object>
                {
                    { "section", shown.Section },
                    { "name", shown.Name },
                    { "count", pair.Value }
                });
                dupIssues.Add(TopologyToolArguments.Issue(
                    "Parameter ('" + shown.Section + "', '" + shown.Name
                    + "') was supplied more than once (case-insensitively).", "parameters"));
            }

            if (dupIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'parameters' contains duplicate parameter key(s); no values were deleted.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", dupIssues },
                        { "duplicates", duplicateEntries }
                    }));
            }

            return keys;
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

        /// <summary>Optional exact-match filter: trimmed value, or null when absent/blank.</summary>
        private static string OptionalFilter(IReadOnlyDictionary<string, object> arguments, string name)
        {
            string value = TopologyToolArguments.OptionalString(arguments, name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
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
            public LoadedTable ParamTable;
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

        private void LoadChainParamTables(ChainResult chain)
        {
            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Parameter);
            HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn || project.ParamTable != null)
                {
                    continue;
                }

                LoadedTable loaded;
                bool found;
                string parseError;
                if (TryLoadTableByFileName(project.Directory, definition.CanonicalDbfFileName, out loaded, out found, out parseError))
                {
                    if (loaded.Table.FindField("SECTION") == null || loaded.Table.FindField("NAME") == null)
                    {
                        string invalidWarning = "include_chain_broken: Include Project '" + project.Name + "' " + definition.CanonicalDbfFileName + " has no SECTION/NAME field; its Project Parameters were skipped.";
                        if (warned.Add(project.Name))
                        {
                            chain.Warnings.Add(invalidWarning);
                        }

                        continue;
                    }

                    loaded.Definition = definition;
                    project.ParamTable = loaded;
                    continue;
                }

                string warning = !found
                    ? "include_chain_broken: Include Project '" + project.Name + "' has no " + definition.CanonicalDbfFileName + "; its Project Parameters were skipped."
                    : "include_chain_broken: Include Project '" + project.Name + "' " + definition.CanonicalDbfFileName + " is not readable (" + parseError + "); its Project Parameters were skipped.";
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

        private LoadedTable LoadOwnParamTable(ChainProject own)
        {
            LoadedTable loaded = LoadOwnParamTable(own.Directory, own.Name);
            own.ParamTable = loaded;
            return loaded;
        }

        private LoadedTable LoadOwnParamTable(string projectDirectory, string projectDisplayName)
        {
            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Parameter);
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTableByFileName(projectDirectory, definition.CanonicalDbfFileName, out loaded, out found, out parseError))
            {
                if (loaded.Table.FindField("SECTION") == null
                    || loaded.Table.FindField("NAME") == null
                    || loaded.Table.FindField("DATA") == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table '" + definition.WireName + "' is not a readable dBASE III file: "
                        + definition.CanonicalDbfFileName + " has no SECTION, NAME and DATA fields.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectDisplayName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                definition.CanonicalDbfFileName + " must contain SECTION, NAME and DATA fields.", "dbf_file")) }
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
                        { "reason", "parameter_table_missing" }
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
                    "Project Parameter write tools require a host environment, which is not configured.");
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
