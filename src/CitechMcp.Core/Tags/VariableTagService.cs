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

namespace CitechMcp.Core.Tags
{
    /// <summary>
    /// Project Engineering service behind the specialized <b>Variable Tag</b>
    /// tools (<c>query_variable_tags</c>, <c>bulk_upsert_variable_tags</c>,
    /// <c>delete_variable_tags</c>). Reuses the guarded-write pipeline of the
    /// Topology service (System Project block, <b>Studio Lockout</b>,
    /// per-Project write lock, full in-memory validation, external
    /// <b>Snapshot Backup</b>, atomic same-directory swap, stale <c>.ndx</c>
    /// removal) and the recursive <b>Include</b> walk semantics of the
    /// Project lifecycle service (DFS pre-order, visited set for diamonds,
    /// stack for cycle detection). The walk is repeated here, adapted to
    /// resolve Project directories through the host-environment seam and the
    /// <c>MASTER.DBF</c> registry when present, mirroring the existing
    /// per-service duplication of the backup/lock helpers.
    ///
    /// Frozen contracts for this ticket (evidence in
    /// <c>tests\CitechMcp.Tests\Fixtures\minimal-project\MANIFEST.txt</c>):
    /// <list type="bullet">
    /// <item><b>Identity:</b> <c>NAME</c> alone, project-wide, matched
    /// case-insensitively (caller casing stored on write). All 1115 live
    /// Example NAME values (and all 2453 ExampleSA values) are distinct
    /// ignoring case, with no blanks, so no UNIT/EQUIP/ITEM qualifier exists.</item>
    /// <item><b>Valid types:</b> exactly the five TYPE values present across
    /// every installed User project scanned for this ticket:
    /// <c>DIGITAL, INT, LONG, REAL, STRING</c>. Blank or any other value on a
    /// merged row fails validation.</item>
    /// <item><b>Domain mapping:</b> name-&gt;NAME, type-&gt;TYPE,
    /// io_device-&gt;UNIT, address-&gt;ADDR, cluster-&gt;CLUSTER,
    /// equipment-&gt;EQUIP, item-&gt;ITEM, comment-&gt;COMMENT,
    /// raw_zero-&gt;RAW_ZERO, raw_full-&gt;RAW_FULL, eng_zero-&gt;ENG_ZERO,
    /// eng_full-&gt;ENG_FULL, eng_units-&gt;ENG_UNITS. All are character fields
    /// in the live header; the four scaling fields are additionally required
    /// to be numeric-parseable when supplied non-empty.</item>
    /// <item><b>Ambiguous IO Devices:</b> a units row identity is
    /// (SERVER, NAME), but a Variable Tag UNIT field carries only the NAME,
    /// with no server qualifier. Duplicate NAMEs on different servers are
    /// therefore accepted as satisfying existence (any live match in the
    /// chain); the schema itself cannot disambiguate them.</item>
    /// </list>
    /// </summary>
    public sealed class VariableTagService
    {
        private const int DefaultLimit = 500;
        private const int MaxLimit = 5000;
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";

        /// <summary>Frozen valid Variable Tag TYPE values (see class remarks).</summary>
        public static readonly IReadOnlyList<string> ValidTypes = new[]
        {
            "DIGITAL", "INT", "LONG", "REAL", "STRING"
        };

        private sealed class DomainField
        {
            public string Domain;
            public string Dbf;
            public bool IsScaling;
        }

        private static readonly DomainField[] DomainFields =
        {
            new DomainField { Domain = "name", Dbf = "NAME" },
            new DomainField { Domain = "type", Dbf = "TYPE" },
            new DomainField { Domain = "io_device", Dbf = "UNIT" },
            new DomainField { Domain = "address", Dbf = "ADDR" },
            new DomainField { Domain = "cluster", Dbf = "CLUSTER" },
            new DomainField { Domain = "equipment", Dbf = "EQUIP" },
            new DomainField { Domain = "item", Dbf = "ITEM" },
            new DomainField { Domain = "comment", Dbf = "COMMENT" },
            new DomainField { Domain = "raw_zero", Dbf = "RAW_ZERO", IsScaling = true },
            new DomainField { Domain = "raw_full", Dbf = "RAW_FULL", IsScaling = true },
            new DomainField { Domain = "eng_zero", Dbf = "ENG_ZERO", IsScaling = true },
            new DomainField { Domain = "eng_full", Dbf = "ENG_FULL", IsScaling = true },
            new DomainField { Domain = "eng_units", Dbf = "ENG_UNITS" }
        };

        private static readonly Dictionary<string, DomainField> DomainByName = BuildDomainByName();

        private static Dictionary<string, DomainField> BuildDomainByName()
        {
            Dictionary<string, DomainField> map = new Dictionary<string, DomainField>(StringComparer.OrdinalIgnoreCase);
            foreach (DomainField field in DomainFields)
            {
                map[field.Domain] = field;
            }

            return map;
        }

        private readonly ToolContext _context;

        public VariableTagService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // query_variable_tags
        // ------------------------------------------------------------------

        /// <summary>
        /// Searches the own Project plus its recursive <b>Include</b> chain
        /// (DFS order, own Project first). Broken or circular links never
        /// fail the query: resolvable Projects are searched and chain
        /// problems surface as envelope warnings. Filters are
        /// case-insensitive exact matches on UNIT/CLUSTER/EQUIP;
        /// <c>name_pattern</c> without <c>*</c>/<c>?</c> is a substring
        /// match, with wildcards it is an anchored whole-name match
        /// (<c>*</c> = any run, <c>?</c> = one character). Rows sort by
        /// chain order then name; <c>limit</c> clamps to 5000 (negative
        /// values are rejected, as in <c>list_records</c>).
        /// </summary>
        public ToolResult QueryVariableTags(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string namePattern = OptionalFilter(arguments, "name_pattern");
            string ioDevice = OptionalFilter(arguments, "io_device");
            string cluster = OptionalFilter(arguments, "cluster");
            string equipment = OptionalFilter(arguments, "equipment");
            bool includeDeleted = TopologyToolArguments.GetBool(arguments, "include_deleted", false);
            int limit = TopologyToolArguments.GetInt(arguments, "limit", DefaultLimit);
            int offset = TopologyToolArguments.GetInt(arguments, "offset", 0);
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

            if (limit > MaxLimit)
            {
                limit = MaxLimit;
            }

            ChainResult chain = BuildChain(projectName);
            LoadOwnVariableTable(chain.Own);
            LoadChainVariableTables(chain);

            List<TagCandidate> candidates = new List<TagCandidate>();
            foreach (ChainProject project in chain.Projects)
            {
                if (project.VariableTable == null)
                {
                    continue;
                }

                foreach (DbfRecord record in project.VariableTable.Table.Records)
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

                    if (ioDevice != null && !ValuesEqual(FieldString(record.Values, "UNIT"), ioDevice))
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

                    candidates.Add(new TagCandidate
                    {
                        ProjectOrder = project.SearchOrder,
                        ProjectDisplay = project.Name,
                        Record = record,
                        Name = name
                    });
                }
            }

            // duplicate_in_chain: the same live NAME (case-insensitively) in
            // more than one distinct chain Project, computed over the
            // filtered live rows. Deleted rows, when shown, carry the flag
            // of the live set they would belong to.
            Dictionary<string, HashSet<string>> liveProjectsByName = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (TagCandidate candidate in candidates)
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

            candidates.Sort(delegate (TagCandidate left, TagCandidate right)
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
            List<TagCandidate> page = candidates.Skip(offset).Take(limit).ToList();

            List<object> tags = new List<object>();
            foreach (TagCandidate candidate in page)
            {
                HashSet<string> liveProjects;
                bool duplicate = liveProjectsByName.TryGetValue(candidate.Name, out liveProjects)
                    && liveProjects.Count > 1;
                tags.Add(BuildDomainRow(candidate.Record.Values, candidate.ProjectDisplay, duplicate, includeDeleted, candidate.Record.IsDeleted));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "tags", tags },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "include_deleted", includeDeleted },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, chain.Warnings);
        }

        // ------------------------------------------------------------------
        // bulk_upsert_variable_tags
        // ------------------------------------------------------------------

        private sealed class TagPlan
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
        /// Atomic fail-all bulk upsert with patch semantics on merged rows
        /// (omitted keeps existing, explicit empty/null clears, missing on
        /// create is blank). Every merged row is validated before any write:
        /// NAME non-empty and within width, TYPE in the frozen enum,
        /// io_device/cluster/equipment existence across the Project +
        /// <b>Include</b> chain, supplied scaling fields numeric-parseable,
        /// and ANSI byte widths. Logical deletes do not match: re-supplying
        /// a deleted NAME takes the create path and appends a new live row.
        /// Any failure writes nothing (table bytes unchanged).
        /// </summary>
        public ToolResult BulkUpsertVariableTags(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<object> rawTags = RequireArray(arguments, "tags");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                LoadedTable own = LoadOwnVariableTable(chain.Own);
                LoadChainVariableTables(chain);
                ReferenceSets references = BuildReferenceSets(chain);

                DomainTableDefinition variableDefinition = DomainTableCatalog.Get(DomainTable.VariableTags);

                // Live-NAME index across the chain (for include-only duplicates).
                Dictionary<string, List<string>> includeSourcesByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (ChainProject project in chain.Projects)
                {
                    if (project.IsOwn || project.VariableTable == null)
                    {
                        continue;
                    }

                    HashSet<string> seenInProject = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (DbfRecord record in project.VariableTable.Table.Records)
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

                        List<string> sources;
                        if (!includeSourcesByName.TryGetValue(liveName, out sources))
                        {
                            sources = new List<string>();
                            includeSourcesByName[liveName] = sources;
                        }

                        sources.Add(project.Name);
                    }
                }

                List<object> validationIssues = new List<object>();
                List<object> overflowIssues = new List<object>();
                List<object> duplicateIssues = new List<object>();
                List<object> duplicateEntries = new List<object>();
                List<TagPlan> plans = new List<TagPlan>();

                Dictionary<string, List<int>> batchRowsByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> batchDisplayByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int rowIndex = 0; rowIndex < rawTags.Count; rowIndex++)
                {
                    TagPlan plan = new TagPlan
                    {
                        RowIndex = rowIndex,
                        Name = string.Empty,
                        NameKey = string.Empty,
                        PatchByDomain = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                        StorageByHeaderField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Existing = null
                    };
                    plans.Add(plan);

                    Dictionary<string, object> rowObject = TopologyToolArguments.AsDictionary(rawTags[rowIndex]);
                    if (rowObject == null)
                    {
                        validationIssues.Add(TagIssue(rowIndex, null, "tags", null,
                            "tags[" + rowIndex + "] must be an object of Variable Tag fields."));
                        continue;
                    }

                    // Canonicalize supplied domain fields (case-insensitive);
                    // anything outside the domain shape is rejected per row.
                    foreach (KeyValuePair<string, object> entry in rowObject)
                    {
                        string suppliedKey = (entry.Key ?? string.Empty).Trim();
                        DomainField domainField;
                        if (!DomainByName.TryGetValue(suppliedKey, out domainField))
                        {
                            string displayForUnknown = plan.Name.Length > 0 ? plan.Name : ExtractName(rowObject);
                            validationIssues.Add(TagIssue(rowIndex, displayForUnknown, suppliedKey, null,
                                "Unknown Variable Tag field '" + entry.Key + "'; allowed fields are: "
                                + string.Join(", ", DomainFields.Select(f => f.Domain)) + "."));
                            continue;
                        }

                        if (plan.PatchByDomain.ContainsKey(domainField.Domain))
                        {
                            validationIssues.Add(TagIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                                "Field '" + domainField.Domain + "' was supplied more than once (case-insensitively)."));
                            continue;
                        }

                        plan.PatchByDomain[domainField.Domain] = entry.Value;
                    }

                    // Convert supplied values to storage strings.
                    foreach (DomainField domainField in DomainFields)
                    {
                        object rawValue;
                        if (!plan.PatchByDomain.TryGetValue(domainField.Domain, out rawValue))
                        {
                            continue;
                        }

                        string storage;
                        if (!TryConvertSuppliedValue(domainField, rawValue, rowIndex, plan, validationIssues, out storage))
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
                        validationIssues.Add(TagIssue(rowIndex, null, "name", "NAME",
                            "Variable Tag field 'name' is required for every row."));
                    }
                    else if (plan.Name.Length == 0)
                    {
                        validationIssues.Add(TagIssue(rowIndex, plan.Name, "name", "NAME",
                            "Variable Tag field 'name' must be non-empty."));
                    }

                    plan.NameKey = plan.Name.ToUpperInvariant();

                    // Batch duplicates (case-insensitive) collected here,
                    // reported after the loop with every row index.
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

                    // Existing live rows in the own Project.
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
                        duplicateIssues.Add(TagIssue(rowIndex, plan.Name, "name", "NAME",
                            "Variable Tag '" + plan.Name + "' matches " + ownMatches.Count
                            + " live rows in the own Project; the patch target is ambiguous."));
                    }
                    else if (ownMatches.Count == 1)
                    {
                        plan.Existing = ownMatches[0];
                    }
                    else if (plan.Name.Length > 0)
                    {
                        // No live own row: a live row in an Include would be
                        // shadowed by a create, so it fails as a duplicate.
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
                            duplicateIssues.Add(TagIssue(rowIndex, plan.Name, "name", "NAME",
                                "Variable Tag '" + plan.Name + "' already exists live in Include Project(s) "
                                + string.Join(", ", includeSources) + "; creating it in '" + chain.Own.Name
                                + "' would shadow the Include row."));
                        }
                    }

                    // Merged row: existing values (or blanks) overlaid with
                    // the supplied patch. Keys are the live header names.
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

                    // --- Semantic validation of the merged row -------------
                    string mergedType = FieldString(merged, "TYPE");
                    if (!IsValidType(mergedType))
                    {
                        validationIssues.Add(TagIssue(rowIndex, plan.Name, "type", "TYPE",
                            "Field 'type' value '" + mergedType + "' is not a valid Variable Tag type; valid types are: "
                            + string.Join(", ", ValidTypes) + "."));
                    }

                    string mergedUnit = FieldString(merged, "UNIT");
                    if (mergedUnit.Length == 0)
                    {
                        validationIssues.Add(TagIssue(rowIndex, plan.Name, "io_device", "UNIT",
                            "Field 'io_device' is required and must reference an existing IO Device (units.NAME) in the Project or its Include chain."));
                    }
                    else if (!references.UnitNamesUpper.Contains(mergedUnit.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = TagIssue(rowIndex, plan.Name, "io_device", "UNIT",
                            "Field 'io_device' references IO Device '" + mergedUnit + "', which does not exist as a live units row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "io_device";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedUnit } };
                        validationIssues.Add(issue);
                    }

                    string mergedCluster = FieldString(merged, "CLUSTER");
                    if (mergedCluster.Length > 0 && !references.ClusterNamesUpper.Contains(mergedCluster.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = TagIssue(rowIndex, plan.Name, "cluster", "CLUSTER",
                            "Field 'cluster' references Cluster '" + mergedCluster + "', which does not exist as a live cluster row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "cluster";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedCluster } };
                        validationIssues.Add(issue);
                    }

                    string mergedEquip = FieldString(merged, "EQUIP");
                    if (mergedEquip.Length > 0 && !references.EquipmentNamesUpper.Contains(mergedEquip.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = TagIssue(rowIndex, plan.Name, "equipment", "EQUIP",
                            "Field 'equipment' references Equipment '" + mergedEquip + "', which does not exist as a live equip row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "equipment";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedEquip } };
                        validationIssues.Add(issue);
                    }

                    // Supplied scaling values must be numeric-parseable.
                    foreach (DomainField domainField in DomainFields)
                    {
                        if (!domainField.IsScaling || !plan.PatchByDomain.ContainsKey(domainField.Domain))
                        {
                            continue;
                        }

                        DbfFieldDefinition headerField = own.Table.FindField(domainField.Dbf);
                        string headerName = headerField != null ? headerField.Name : domainField.Dbf;
                        string storage;
                        if (!plan.StorageByHeaderField.TryGetValue(headerName, out storage))
                        {
                            continue;
                        }

                        string trimmed = storage.Trim();
                        decimal parsed;
                        if (trimmed.Length > 0
                            && !decimal.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                        {
                            validationIssues.Add(TagIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                                "Field '" + domainField.Domain + "' value '" + trimmed + "' is not numeric-parseable."));
                        }
                    }

                    // --- Width / ANSI validation of supplied fields --------
                    foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                    {
                        DbfFieldDefinition headerField = own.Table.FindField(entry.Key);
                        if (headerField == null)
                        {
                            DomainField domainField = DomainFieldForDbf(entry.Key);
                            validationIssues.Add(TagIssue(rowIndex, plan.Name,
                                domainField != null ? domainField.Domain : entry.Key, entry.Key,
                                "DBF field '" + entry.Key + "' does not exist in the live variable.DBF header."));
                            continue;
                        }

                        try
                        {
                            own.Table.EncodeField(headerField, entry.Value);
                        }
                        catch (DbfFieldEncodeException ex)
                        {
                            DomainField domainField = DomainFieldForDbf(headerField.Name);
                            Dictionary<string, object> issue = TagIssue(rowIndex, plan.Name,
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

                // Batch duplicates are reported after the loop so every row
                // index for the name is listed once.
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
                        duplicateIssues.Add(TagIssue(dupIndex, display, "name", "NAME",
                            "Variable Tag name '" + display + "' appears more than once in the batch (rows "
                            + string.Join(", ", pair.Value) + ", case-insensitive)."));
                    }
                }

                if (overflowIssues.Count > 0)
                {
                    List<object> allIssues = new List<object>(overflowIssues);
                    allIssues.AddRange(validationIssues);
                    allIssues.AddRange(duplicateIssues);
                    throw new ToolException(
                        ToolErrorCode.FieldOverflow,
                        "One or more Variable Tag values exceed their DBF width in system ANSI encoding; no values were written.",
                        BulkDetails(chain.Own.Name, own, allIssues, duplicateEntries.Count > 0 ? duplicateEntries : null));
                }

                if (duplicateIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.Duplicate,
                        "The Variable Tag batch contains duplicate tag name(s); no values were written.",
                        BulkDetails(chain.Own.Name, own, duplicateIssues, duplicateEntries));
                }

                if (validationIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Variable Tag batch failed validation; no values were written.",
                        BulkDetails(chain.Own.Name, own, validationIssues, null));
                }

                // Issue #81: non-blocking protocol address warnings. Each
                // merged tag's UNIT resolves to a PROTOCOL across the own
                // Project + Include chain; mismatches warn but never block
                // the write (ADR-0004).
                List<string> protocolWarnings = new List<string>();
                foreach (TagPlan plan in plans)
                {
                    string protocolUnit = FieldString(plan.Merged, "UNIT");
                    string protocol;
                    if (protocolUnit.Length == 0
                        || !references.ProtocolByUnitUpper.TryGetValue(protocolUnit.ToUpperInvariant(), out protocol)
                        || protocol.Length == 0)
                    {
                        continue;
                    }

                    string protocolType = FieldString(plan.Merged, "TYPE");
                    foreach (string warning in ProtocolAddressValidator.Validate(
                        protocol, FieldString(plan.Merged, "ADDR"), protocolType))
                    {
                        protocolWarnings.Add("protocol_address_warning: Variable Tag '" + plan.Name
                            + "' on IO Device '" + protocolUnit + "' (PROTOCOL=" + protocol
                            + ", TYPE=" + protocolType + "): " + warning);
                    }
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(chain.Own.Name, own, operationId, operationTimestamp)
                };

                List<object> created = new List<object>();
                List<object> updated = new List<object>();
                foreach (TagPlan plan in plans)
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
                    { "table", variableDefinition.WireName },
                    { "dbf_file", own.ActualFileName },
                    { "operation_id", operationId },
                    { "created", created },
                    { "updated", updated },
                    { "created_count", created.Count },
                    { "updated_count", updated.Count },
                    { "backups", backups.Cast<object>().ToList() },
                    { "warnings", protocolWarnings.Cast<object>().ToList() }
                };
                List<string> combinedWarnings = new List<string>(chain.Warnings);
                combinedWarnings.AddRange(protocolWarnings);
                return ToolResult.Success(data, combinedWarnings);
            }
        }

        // ------------------------------------------------------------------
        // delete_variable_tags
        // ------------------------------------------------------------------

        /// <summary>
        /// Logical deletes in the own Project only, all-or-nothing. Every
        /// name must match a live own-Project row; missing names fail the
        /// batch (<c>not_found</c> listing them) before any write. Graphics
        /// references never block a delete (ADR 0004: DBF writes are strict,
        /// but tag deletion has no Graphics dependent check in V1).
        /// </summary>
        public ToolResult DeleteVariableTags(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<string> names = RequireNamesArray(arguments, "names");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string ownDirectory;
                string ownDisplayName;
                RegistryInfo registry = LoadRegistryOrNull();
                ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);
                LoadedTable own = LoadOwnVariableTable(ownDirectory, ownDisplayName);
                DomainTableDefinition variableDefinition = DomainTableCatalog.Get(DomainTable.VariableTags);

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
                            "Variable Tag '" + name + "' matches " + matches.Count
                            + " live rows in the own Project; deletion is ambiguous.", "names"));
                        continue;
                    }

                    targets.Add(matches[0]);
                    deletedNames.Add(FieldString(matches[0].Values, "NAME"));
                }

                if (duplicateIssues.Count > 0)
                {
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", variableDefinition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "issues", duplicateIssues },
                        { "duplicates", duplicateEntries }
                    };
                    throw new ToolException(
                        ToolErrorCode.Duplicate,
                        "variable.DBF already contains duplicate live records for one or more requested names; no values were deleted.",
                        details);
                }

                if (missing.Count > 0)
                {
                    List<object> issues = missing.Select(n => (object)TopologyToolArguments.Issue(
                        "Variable Tag '" + n + "' is not a live row in Project '" + ownDisplayName + "'.", "names")).ToList();
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", variableDefinition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "names", names.Cast<object>().ToList() },
                        { "missing_names", missing.Cast<object>().ToList() },
                        { "issues", issues }
                    };
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "One or more Variable Tag(s) are not live rows in the own Project; no values were deleted.",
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
                    { "table", variableDefinition.WireName },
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

        private static Dictionary<string, object> BulkDetails(
            string projectName,
            LoadedTable own,
            List<object> issues,
            List<object> duplicateEntries)
        {
            Dictionary<string, object> details = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "table", DomainTableCatalog.Get(DomainTable.VariableTags).WireName },
                { "dbf_file", own != null ? own.ActualFileName : "variable.dbf" },
                { "valid_types", ValidTypes.Cast<object>().ToList() },
                { "issues", issues }
            };
            if (duplicateEntries != null && duplicateEntries.Count > 0)
            {
                details["duplicates"] = duplicateEntries;
            }

            return details;
        }

        private static Dictionary<string, object> TagIssue(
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

        private static bool TryConvertSuppliedValue(
            DomainField domainField,
            object rawValue,
            int rowIndex,
            TagPlan plan,
            List<object> validationIssues,
            out string storage)
        {
            storage = null;
            if (rawValue == null)
            {
                storage = string.Empty;
                return true;
            }

            if (domainField.IsScaling)
            {
                string text = rawValue as string;
                if (text != null)
                {
                    storage = text;
                    return true;
                }

                if (rawValue is bool)
                {
                    validationIssues.Add(TagIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                        "Field '" + domainField.Domain + "' must be a numeric string or number."));
                    return false;
                }

                if (rawValue is sbyte || rawValue is byte || rawValue is short || rawValue is ushort
                    || rawValue is int || rawValue is uint || rawValue is long || rawValue is ulong
                    || rawValue is float || rawValue is double || rawValue is decimal)
                {
                    storage = TopologyToolArguments.Stringify(rawValue);
                    return true;
                }

                validationIssues.Add(TagIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                    "Field '" + domainField.Domain + "' must be a numeric string or number."));
                return false;
            }

            string asText = rawValue as string;
            if (asText == null)
            {
                validationIssues.Add(TagIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                    "Field '" + domainField.Domain + "' must be a string or null."));
                return false;
            }

            storage = asText;
            return true;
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

        private static DomainField DomainFieldForDbf(string dbfField)
        {
            foreach (DomainField field in DomainFields)
            {
                if (string.Equals(field.Dbf, dbfField, StringComparison.OrdinalIgnoreCase))
                {
                    return field;
                }
            }

            return null;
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

        private static List<string> RequireNamesArray(IReadOnlyDictionary<string, object> arguments, string name)
        {
            List<object> raw = RequireArray(arguments, name);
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
                        { "field", name },
                        { "message", "names[" + i + "] must be a string Variable Tag name." }
                    });
                    continue;
                }

                string trimmed = text.Trim();
                if (trimmed.Length == 0)
                {
                    issues.Add(new Dictionary<string, object>
                    {
                        { "row_index", i },
                        { "field", name },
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

            // Duplicate input names (case-insensitive) fail validation.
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
                    "Variable Tag name '" + display[pair.Key] + "' was supplied more than once (case-insensitively).", "names"));
            }

            if (dupIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'names' contains duplicate Variable Tag name(s); no values were deleted.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", dupIssues },
                        { "duplicates", duplicateEntries }
                    }));
            }

            return names;
        }

        // ------------------------------------------------------------------
        // Query helpers
        // ------------------------------------------------------------------

        private sealed class TagCandidate
        {
            public int ProjectOrder;
            public string ProjectDisplay;
            public DbfRecord Record;
            public string Name;
        }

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

        private static Dictionary<string, object> BuildDomainRow(
            IReadOnlyDictionary<string, object> values,
            string sourceProject,
            bool duplicateInChain,
            bool showDeleted,
            bool isDeleted)
        {
            Dictionary<string, object> row = new Dictionary<string, object>
            {
                { "name", FieldString(values, "NAME") },
                { "type", FieldString(values, "TYPE") },
                { "io_device", FieldString(values, "UNIT") },
                { "address", FieldString(values, "ADDR") },
                { "cluster", FieldString(values, "CLUSTER") },
                { "equipment", FieldString(values, "EQUIP") },
                { "item", FieldString(values, "ITEM") },
                { "comment", FieldString(values, "COMMENT") },
                { "raw_zero", FieldString(values, "RAW_ZERO") },
                { "raw_full", FieldString(values, "RAW_FULL") },
                { "eng_zero", FieldString(values, "ENG_ZERO") },
                { "eng_full", FieldString(values, "ENG_FULL") },
                { "eng_units", FieldString(values, "ENG_UNITS") },
                { "source_project", sourceProject },
                { "duplicate_in_chain", duplicateInChain }
            };
            if (showDeleted)
            {
                row["deleted"] = isDeleted;
            }

            return row;
        }

        // ------------------------------------------------------------------
        // Reference sets (units / cluster / equip across the chain)
        // ------------------------------------------------------------------

        private sealed class ReferenceSets
        {
            public readonly HashSet<string> UnitNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, string> ProtocolByUnitUpper =
                new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly HashSet<string> ClusterNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> EquipmentNamesUpper = new HashSet<string>(StringComparer.Ordinal);
        }

        private ReferenceSets BuildReferenceSets(ChainResult chain)
        {
            ReferenceSets references = new ReferenceSets();
            foreach (ChainProject project in chain.Projects)
            {
                LoadedTable units;
                bool found;
                string parseError;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.IoDevice), out units, out found, out parseError))
                {
                    AddLiveNames(units, references.UnitNamesUpper);
                    AddLiveUnitProtocols(units, references.ProtocolByUnitUpper);
                }

                LoadedTable clusterTable;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.Cluster), out clusterTable, out found, out parseError))
                {
                    AddLiveNames(clusterTable, references.ClusterNamesUpper);
                }

                LoadedTable equipTable;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.Equipment), out equipTable, out found, out parseError))
                {
                    AddLiveNames(equipTable, references.EquipmentNamesUpper);
                }
            }

            return references;
        }

        private static void AddLiveNames(LoadedTable loaded, HashSet<string> target)
        {
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, "NAME");
                if (name.Length > 0)
                {
                    target.Add(name.ToUpperInvariant());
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

        // ------------------------------------------------------------------
        // Include chain
        // ------------------------------------------------------------------

        private sealed class ChainProject
        {
            public string Name;
            public string Directory;
            public int SearchOrder;
            public bool IsOwn;
            public LoadedTable VariableTable;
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
                // Diamond re-visit: already expanded once; never loop.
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

        private void LoadChainVariableTables(ChainResult chain)
        {
            HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn || project.VariableTable != null)
                {
                    continue;
                }

                LoadedTable loaded;
                bool found;
                string parseError;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.VariableTags), out loaded, out found, out parseError))
                {
                    project.VariableTable = loaded;
                    continue;
                }

                string warning = !found
                    ? "include_chain_broken: Include Project '" + project.Name + "' has no variable.DBF; its Variable Tags were skipped."
                    : "include_chain_broken: Include Project '" + project.Name + "' variable.DBF is not readable (" + parseError + "); its Variable Tags were skipped.";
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

            // Host seam first (production: <UserRoot>\<Project>; tests: the
            // fake's registered directories), then the registry PATH, then
            // the plain User-root folder. A directory that does not exist
            // is never selected.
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

        private LoadedTable LoadOwnVariableTable(ChainProject own)
        {
            LoadedTable loaded = LoadOwnVariableTable(own.Directory, own.Name);
            own.VariableTable = loaded;
            return loaded;
        }

        private LoadedTable LoadOwnVariableTable(string projectDirectory, string projectDisplayName)
        {
            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.VariableTags);
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTable(projectDirectory, definition, out loaded, out found, out parseError))
            {
                if (loaded.Table.FindField("NAME") == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table 'variable_tags' is not a readable dBASE III file: variable.DBF has no NAME field.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectDisplayName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("variable.DBF must contain a NAME field.", "dbf_file")) }
                        }));
                }

                return loaded;
            }

            if (!found)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Table 'variable_tags' (variable.dbf) was not found in the Project.",
                    new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", definition.CanonicalDbfFileName },
                        { "project_name", projectDisplayName },
                        { "reason", "variable_table_missing" }
                    });
            }

            throw TopologyToolArguments.Validation(
                "Table 'variable_tags' is not a readable dBASE III file: " + parseError,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "table", definition.WireName },
                    { "dbf_file", definition.CanonicalDbfFileName },
                    { "project_name", projectDisplayName },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(parseError)) }
                }));
        }

        private static bool TryLoadTable(
            string projectDirectory,
            DomainTableDefinition definition,
            out LoadedTable loaded,
            out bool fileFound,
            out string parseError)
        {
            loaded = null;
            fileFound = false;
            parseError = null;
            string filePath = FindDbfFile(projectDirectory, definition);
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
        // (same scheme as TopologyRecordService / ProjectEngineeringService)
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
                    "Variable Tag write tools require a host environment, which is not configured.");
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
