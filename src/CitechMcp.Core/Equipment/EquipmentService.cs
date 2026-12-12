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

namespace CitechMcp.Core.Equipment
{
    /// <summary>
    /// Project Engineering service behind the specialized <b>Equipment</b>
    /// tools (<c>query_equipment</c>, <c>bulk_upsert_equipment</c>,
    /// <c>delete_equipment</c>). Mirrors the Variable Tag service: the
    /// guarded-write pipeline (System Project block, <b>Studio Lockout</b>,
    /// per-Project write lock, full in-memory validation, external
    /// <b>Snapshot Backup</b>, atomic same-directory swap, stale <c>.ndx</c>
    /// removal) and the recursive <b>Include</b> walk (DFS pre-order, visited
    /// set for diamonds, stack for cycle detection) are repeated here,
    /// adapted to resolve directories through the host-environment seam and
    /// the <c>MASTER.DBF</c> registry when present.
    ///
    /// Frozen contracts for this ticket (evidence in
    /// <c>tests\CitechMcp.Tests\Fixtures\minimal-project\MANIFEST.txt</c>,
    /// ticket #11 section; installed Example/ExampleSA projects scanned
    /// read-only on 2026-12-11):
    /// <list type="bullet">
    /// <item><b>Identity:</b> <c>NAME</c> alone, project-wide, matched
    /// case-insensitively (caller casing stored on write). All 182 live
    /// Example and all 93 live ExampleSA NAME values are distinct ignoring
    /// case with no blanks. <c>(CLUSTER, NAME)</c> cannot be the operative
    /// key: CLUSTER is one-valued in each project and the Variable Tag
    /// <c>EQUIP</c> field carries a bare NAME with no cluster qualifier
    /// (blank-cluster tags reference Cluster1 equipment by NAME alone); the
    /// DomainTable catalog likewise froze <c>["NAME"]</c> for Equipment.
    /// Limitation: no scanned project has the same NAME under two clusters,
    /// so that exact case is unobserved in shipped data.</item>
    /// <item><b>Domain mapping:</b> name-&gt;NAME, cluster-&gt;CLUSTER,
    /// type-&gt;TYPE, area-&gt;AREA, location-&gt;LOCATION,
    /// comment-&gt;COMMENT (all character fields in the live header). No
    /// other equip.DBF fields are exposed in V1.</item>
    /// <item><b>Type:</b> free text, never the Variable Tag type enum. A
    /// non-empty merged TYPE must exist as a live <c>eqtype.DBF</c> NAME in
    /// the Project or its Include chain (existence only; Equipment Type XML
    /// stays V2); blank TYPE is allowed and occurs in shipped data.</item>
    /// <item><b>Cluster:</b> a non-empty merged CLUSTER must exist as a live
    /// cluster row across the chain; blank is allowed (2 blank rows in
    /// ExampleSA). Consistent with Variable Tags, an omitted cluster on
    /// create therefore defaults to blank, and an omitted cluster on patch
    /// keeps the existing value.</item>
    /// <item><b>Parents:</b> every proper dotted prefix of a merged NAME
    /// (e.g. <c>Plant</c> and <c>Plant.Area1</c> for
    /// <c>Plant.Area1.Pump01</c>) must exist live in the own Project, in the
    /// same batch (order-independent), or in the Include chain. Shipped
    /// demo rows do not always satisfy this (47 of 182 Example names lack a
    /// same-project parent row); it is enforced on writes regardless.</item>
    /// </list>
    /// </summary>
    public sealed class EquipmentService
    {
        private const int DefaultLimit = 500;
        private const int MaxLimit = 5000;
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string EqTypeDbfFileName = "eqtype.DBF";
        private const string VariableDbfFileName = "variable.DBF";

        private sealed class DomainField
        {
            public string Domain;
            public string Dbf;
        }

        private static readonly DomainField[] DomainFields =
        {
            new DomainField { Domain = "name", Dbf = "NAME" },
            new DomainField { Domain = "cluster", Dbf = "CLUSTER" },
            new DomainField { Domain = "type", Dbf = "TYPE" },
            new DomainField { Domain = "area", Dbf = "AREA" },
            new DomainField { Domain = "location", Dbf = "LOCATION" },
            new DomainField { Domain = "comment", Dbf = "COMMENT" }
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

        public EquipmentService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // query_equipment
        // ------------------------------------------------------------------

        /// <summary>
        /// Searches the own Project plus its recursive <b>Include</b> chain
        /// (DFS order, own Project first). Broken or circular links never
        /// fail the query: resolvable Projects are searched and chain
        /// problems surface as envelope warnings. <c>cluster</c> and
        /// <c>type</c> are case-insensitive exact matches;
        /// <c>name_pattern</c> without <c>*</c>/<c>?</c> is a substring
        /// match, with wildcards it is an anchored whole-name match
        /// (<c>*</c> = any run, <c>?</c> = one character). Rows sort by
        /// chain order then identity; <c>limit</c> clamps to 5000 (negative
        /// values are rejected, as in <c>query_variable_tags</c>).
        /// </summary>
        public ToolResult QueryEquipment(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string namePattern = OptionalFilter(arguments, "name_pattern");
            string cluster = OptionalFilter(arguments, "cluster");
            string type = OptionalFilter(arguments, "type");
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
            LoadOwnEquipmentTable(chain.Own);
            LoadChainEquipmentTables(chain);

            List<EquipCandidate> candidates = new List<EquipCandidate>();
            foreach (ChainProject project in chain.Projects)
            {
                if (project.EquipmentTable == null)
                {
                    continue;
                }

                foreach (DbfRecord record in project.EquipmentTable.Table.Records)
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

                    if (type != null && !ValuesEqual(FieldString(record.Values, "TYPE"), type))
                    {
                        continue;
                    }

                    candidates.Add(new EquipCandidate
                    {
                        ProjectOrder = project.SearchOrder,
                        ProjectDisplay = project.Name,
                        Record = record,
                        Name = name
                    });
                }
            }

            // duplicate_in_chain: the same live NAME (case-insensitively)
            // in more than one distinct chain Project, computed over the
            // filtered live rows. Deleted rows, when shown, carry the flag
            // of the live set they would belong to.
            Dictionary<string, HashSet<string>> liveProjectsByName = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (EquipCandidate candidate in candidates)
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

            candidates.Sort(delegate (EquipCandidate left, EquipCandidate right)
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
            List<EquipCandidate> page = candidates.Skip(offset).Take(limit).ToList();

            List<object> equipment = new List<object>();
            foreach (EquipCandidate candidate in page)
            {
                HashSet<string> liveProjects;
                bool duplicate = liveProjectsByName.TryGetValue(candidate.Name, out liveProjects)
                    && liveProjects.Count > 1;
                equipment.Add(BuildDomainRow(candidate.Record.Values, candidate.ProjectDisplay, duplicate, includeDeleted, candidate.Record.IsDeleted));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "equipment", equipment },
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
        // bulk_upsert_equipment
        // ------------------------------------------------------------------

        private sealed class EquipPlan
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
        /// NAME non-empty, within width, and free of empty dot-segments;
        /// non-empty CLUSTER live in the chain; non-empty TYPE (free text)
        /// present in EQTYPE across the chain; every proper dotted parent
        /// prefix live in the own Project, the same batch, or the Include
        /// chain; and ANSI byte widths. Logical deletes do not match:
        /// re-supplying a deleted NAME takes the create path and appends a
        /// new live row. Any failure writes nothing (table bytes unchanged).
        /// </summary>
        public ToolResult BulkUpsertEquipment(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<object> rawEquipment = RequireArray(arguments, "equipment");

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                LoadedTable own = LoadOwnEquipmentTable(chain.Own);
                LoadChainEquipmentTables(chain);
                ReferenceSets references = BuildReferenceSets(chain);

                DomainTableDefinition equipmentDefinition = DomainTableCatalog.Get(DomainTable.Equipment);

                // Live-NAME index across the Include chain (for
                // include-only duplicates).
                Dictionary<string, List<string>> includeSourcesByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (ChainProject project in chain.Projects)
                {
                    if (project.IsOwn || project.EquipmentTable == null)
                    {
                        continue;
                    }

                    HashSet<string> seenInProject = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (DbfRecord record in project.EquipmentTable.Table.Records)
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
                List<EquipPlan> plans = new List<EquipPlan>();

                Dictionary<string, List<int>> batchRowsByName = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> batchDisplayByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                for (int rowIndex = 0; rowIndex < rawEquipment.Count; rowIndex++)
                {
                    EquipPlan plan = new EquipPlan
                    {
                        RowIndex = rowIndex,
                        Name = string.Empty,
                        NameKey = string.Empty,
                        PatchByDomain = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                        StorageByHeaderField = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Existing = null
                    };
                    plans.Add(plan);

                    Dictionary<string, object> rowObject = TopologyToolArguments.AsDictionary(rawEquipment[rowIndex]);
                    if (rowObject == null)
                    {
                        validationIssues.Add(EquipIssue(rowIndex, null, "equipment", null,
                            "equipment[" + rowIndex + "] must be an object of Equipment fields."));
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
                            validationIssues.Add(EquipIssue(rowIndex, displayForUnknown, suppliedKey, null,
                                "Unknown Equipment field '" + entry.Key + "'; allowed fields are: "
                                + string.Join(", ", DomainFields.Select(f => f.Domain)) + "."));
                            continue;
                        }

                        if (plan.PatchByDomain.ContainsKey(domainField.Domain))
                        {
                            validationIssues.Add(EquipIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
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
                        validationIssues.Add(EquipIssue(rowIndex, null, "name", "NAME",
                            "Equipment field 'name' is required for every row."));
                    }
                    else if (plan.Name.Length == 0)
                    {
                        validationIssues.Add(EquipIssue(rowIndex, plan.Name, "name", "NAME",
                            "Equipment field 'name' must be non-empty."));
                    }
                    else if (HasEmptyDotSegment(plan.Name))
                    {
                        validationIssues.Add(EquipIssue(rowIndex, plan.Name, "name", "NAME",
                            "Equipment field 'name' value '" + plan.Name + "' contains an empty dot-segment "
                            + "(leading, trailing, or consecutive dots are not allowed)."));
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
                        duplicateIssues.Add(EquipIssue(rowIndex, plan.Name, "name", "NAME",
                            "Equipment '" + plan.Name + "' matches " + ownMatches.Count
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
                            duplicateIssues.Add(EquipIssue(rowIndex, plan.Name, "name", "NAME",
                                "Equipment '" + plan.Name + "' already exists live in Include Project(s) "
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
                    string mergedCluster = FieldString(merged, "CLUSTER");
                    if (mergedCluster.Length > 0 && !references.ClusterNamesUpper.Contains(mergedCluster.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = EquipIssue(rowIndex, plan.Name, "cluster", "CLUSTER",
                            "Field 'cluster' references Cluster '" + mergedCluster + "', which does not exist as a live cluster row NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "cluster";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedCluster } };
                        validationIssues.Add(issue);
                    }

                    // Equipment TYPE is free text (never the Variable Tag
                    // enum): the only check is existence in EQTYPE across
                    // the chain when non-empty.
                    string mergedType = FieldString(merged, "TYPE");
                    if (mergedType.Length > 0 && !references.EqTypeNamesUpper.Contains(mergedType.ToUpperInvariant()))
                    {
                        Dictionary<string, object> issue = EquipIssue(rowIndex, plan.Name, "type", "TYPE",
                            "Field 'type' references Equipment Type '" + mergedType + "', which does not exist as a live eqtype.DBF NAME in the Project or its Include chain.");
                        issue["referenced_table"] = "equipment_type";
                        issue["referenced_dbf_file"] = EqTypeDbfFileName;
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", mergedType } };
                        validationIssues.Add(issue);
                    }

                    // --- Width / ANSI validation of supplied fields --------
                    foreach (KeyValuePair<string, string> entry in plan.StorageByHeaderField)
                    {
                        DbfFieldDefinition headerField = own.Table.FindField(entry.Key);
                        if (headerField == null)
                        {
                            DomainField domainField = DomainFieldForDbf(entry.Key);
                            validationIssues.Add(EquipIssue(rowIndex, plan.Name,
                                domainField != null ? domainField.Domain : entry.Key, entry.Key,
                                "DBF field '" + entry.Key + "' does not exist in the live equip.DBF header."));
                            continue;
                        }

                        try
                        {
                            own.Table.EncodeField(headerField, entry.Value);
                        }
                        catch (DbfFieldEncodeException ex)
                        {
                            DomainField domainField = DomainFieldForDbf(headerField.Name);
                            Dictionary<string, object> issue = EquipIssue(rowIndex, plan.Name,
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
                        duplicateIssues.Add(EquipIssue(dupIndex, display, "name", "NAME",
                            "Equipment name '" + display + "' appears more than once in the batch (rows "
                            + string.Join(", ", pair.Value) + ", case-insensitive)."));
                    }
                }

                // Parent-prefix validation, after the loop so parents may
                // come from the same batch regardless of row order. Allowed
                // sources: live chain equipment (own Project included) and
                // any name supplied in this batch.
                HashSet<string> allowedParentsUpper = new HashSet<string>(references.EquipmentNamesUpper, StringComparer.Ordinal);
                foreach (EquipPlan plan in plans)
                {
                    if (plan.Name.Length > 0)
                    {
                        allowedParentsUpper.Add(plan.NameKey);
                    }
                }

                foreach (EquipPlan plan in plans)
                {
                    if (plan.Name.Length == 0 || HasEmptyDotSegment(plan.Name))
                    {
                        continue;
                    }

                    foreach (string prefix in ProperPrefixes(plan.Name))
                    {
                        if (allowedParentsUpper.Contains(prefix.ToUpperInvariant()))
                        {
                            continue;
                        }

                        Dictionary<string, object> issue = EquipIssue(plan.RowIndex, plan.Name, "name", "NAME",
                            "Field 'name' value '" + plan.Name + "' requires parent Equipment '" + prefix
                            + "', which does not exist live in the own Project, the same batch, or the Include chain.");
                        issue["missing_parent"] = prefix;
                        issue["referenced_table"] = "equipment";
                        issue["referenced_key"] = new Dictionary<string, object> { { "NAME", prefix } };
                        validationIssues.Add(issue);
                    }
                }

                if (overflowIssues.Count > 0)
                {
                    List<object> allIssues = new List<object>(overflowIssues);
                    allIssues.AddRange(validationIssues);
                    allIssues.AddRange(duplicateIssues);
                    throw new ToolException(
                        ToolErrorCode.FieldOverflow,
                        "One or more Equipment values exceed their DBF width in system ANSI encoding; no values were written.",
                        BulkDetails(chain.Own.Name, own, allIssues, duplicateEntries.Count > 0 ? duplicateEntries : null));
                }

                if (duplicateIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.Duplicate,
                        "The Equipment batch contains duplicate equipment name(s); no values were written.",
                        BulkDetails(chain.Own.Name, own, duplicateIssues, duplicateEntries));
                }

                if (validationIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Equipment batch failed validation; no values were written.",
                        BulkDetails(chain.Own.Name, own, validationIssues, null));
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(chain.Own.Name, own, operationId, operationTimestamp)
                };

                List<object> created = new List<object>();
                List<object> updated = new List<object>();
                foreach (EquipPlan plan in plans)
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
                    { "table", equipmentDefinition.WireName },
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

        // ------------------------------------------------------------------
        // delete_equipment
        // ------------------------------------------------------------------

        /// <summary>
        /// Logical deletes in the own Project only, all-or-nothing. Every
        /// requested name must match a live own-Project row; missing names
        /// (including names that exist only in an Include, which is outside
        /// this tool's own-Project scope) fail the batch (<c>not_found</c>
        /// listing them) before any write. Dependents are live child
        /// Equipment (dotted descendants in the own Project) and live
        /// Variable Tags in the own Project whose EQUIP exactly equals any
        /// equipment in the deletion set. Without <c>force</c> any dependent
        /// blocks the delete (<c>dependent_records_exist</c>, listing both
        /// categories). With <c>force=true</c> descendants (deepest first)
        /// and linked tags are logically deleted in one batch sharing a
        /// single operation_id (equip.dbf and, when present, variable.dbf
        /// snapshots/swaps/stale-.ndx removal), returning the full manifest
        /// by category.
        /// </summary>
        public ToolResult DeleteEquipment(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<string> names = RequireNamesArray(arguments, "names");
            bool force = TopologyToolArguments.GetBool(arguments, "force", false);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string ownDirectory;
                string ownDisplayName;
                RegistryInfo registry = LoadRegistryOrNull();
                ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);
                LoadedTable own = LoadOwnEquipmentTable(ownDirectory, ownDisplayName);
                DomainTableDefinition equipmentDefinition = DomainTableCatalog.Get(DomainTable.Equipment);

                // Own-Project Variable Tags are read only to find linked
                // dependents; a missing variable.DBF simply means no tags
                // can depend on this equipment. A present-but-unreadable
                // table refuses the delete rather than guessing.
                LoadedTable ownVariable = null;
                bool variableFound;
                string variableParseError;
                if (TryLoadTableByFileName(ownDirectory, VariableDbfFileName, out ownVariable, out variableFound, out variableParseError))
                {
                    // Loaded.
                }
                else if (variableFound)
                {
                    throw TopologyToolArguments.Validation(
                        "Table 'variable_tags' is not a readable dBASE III file: " + variableParseError,
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", DomainTableCatalog.Get(DomainTable.VariableTags).WireName },
                            { "dbf_file", VariableDbfFileName },
                            { "project_name", ownDisplayName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(variableParseError)) }
                        }));
                }
                else
                {
                    ownVariable = null;
                }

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
                            "Equipment '" + name + "' matches " + matches.Count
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
                        { "table", equipmentDefinition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "issues", duplicateIssues },
                        { "duplicates", duplicateEntries }
                    };
                    throw new ToolException(
                        ToolErrorCode.Duplicate,
                        "equip.DBF already contains duplicate live records for one or more requested names; no values were deleted.",
                        details);
                }

                if (missing.Count > 0)
                {
                    List<object> issues = missing.Select(n => (object)TopologyToolArguments.Issue(
                        "Equipment '" + n + "' is not a live row in Project '" + ownDisplayName + "'.", "names")).ToList();
                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", equipmentDefinition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "names", names.Cast<object>().ToList() },
                        { "missing_names", missing.Cast<object>().ToList() },
                        { "issues", issues }
                    };
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "One or more Equipment item(s) are not live rows in the own Project; no values were deleted.",
                        details);
                }

                // Dependents: dotted descendants in the own Project, plus
                // live own-Project Variable Tags whose EQUIP exactly equals
                // (case-insensitively) any equipment in the deletion set.
                HashSet<DbfRecord> targetSet = new HashSet<DbfRecord>(targets);
                List<string> targetKeysUpper = targets
                    .Select(t => FieldString(t.Values, "NAME").ToUpperInvariant())
                    .ToList();

                List<DbfRecord> descendantRecords = new List<DbfRecord>();
                foreach (DbfRecord record in own.Table.Records)
                {
                    if (record.IsDeleted || targetSet.Contains(record))
                    {
                        continue;
                    }

                    string liveUpper = FieldString(record.Values, "NAME").ToUpperInvariant();
                    foreach (string targetKey in targetKeysUpper)
                    {
                        if (liveUpper.StartsWith(targetKey + ".", StringComparison.Ordinal))
                        {
                            descendantRecords.Add(record);
                            break;
                        }
                    }
                }

                List<DbfRecord> equipmentToDelete = new List<DbfRecord>(targets);
                equipmentToDelete.AddRange(descendantRecords);

                HashSet<string> deletionNamesUpper = new HashSet<string>(
                    equipmentToDelete.Select(r => FieldString(r.Values, "NAME").ToUpperInvariant()),
                    StringComparer.Ordinal);

                List<DbfRecord> tagRecords = new List<DbfRecord>();
                if (ownVariable != null && ownVariable.Table.FindField("EQUIP") != null)
                {
                    foreach (DbfRecord record in ownVariable.Table.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        string equipRef = FieldString(record.Values, "EQUIP");
                        if (equipRef.Length > 0 && deletionNamesUpper.Contains(equipRef.ToUpperInvariant()))
                        {
                            tagRecords.Add(record);
                        }
                    }
                }

                List<string> descendantNames = descendantRecords
                    .Select(r => FieldString(r.Values, "NAME"))
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(n => n, StringComparer.Ordinal)
                    .ToList();
                List<DbfRecord> tagRecordsOrdered = tagRecords
                    .OrderBy(r => FieldString(r.Values, "NAME"), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(r => FieldString(r.Values, "NAME"), StringComparer.Ordinal)
                    .ThenBy(r => r.Index)
                    .ToList();
                List<string> linkedTagNames = tagRecordsOrdered
                    .Select(r => FieldString(r.Values, "NAME"))
                    .ToList();

                if (!force && (descendantRecords.Count > 0 || tagRecords.Count > 0))
                {
                    List<object> issues = new List<object>();
                    if (descendantRecords.Count > 0)
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Equipment dependent child record(s) exist: " + string.Join(", ", descendantNames) + ".", "names"));
                    }

                    if (tagRecords.Count > 0)
                    {
                        issues.Add(TopologyToolArguments.Issue(
                            "Variable Tag dependent record(s) exist: " + string.Join(", ", linkedTagNames) + ".", "names"));
                    }

                    Dictionary<string, object> details = new Dictionary<string, object>
                    {
                        { "project_name", ownDisplayName },
                        { "table", equipmentDefinition.WireName },
                        { "dbf_file", own.ActualFileName },
                        { "names", names.Cast<object>().ToList() },
                        {
                            "dependents", new Dictionary<string, object>
                            {
                                { "equipment", descendantNames.Cast<object>().ToList() },
                                { "variable_tags", linkedTagNames.Cast<object>().ToList() }
                            }
                        },
                        { "child_equipment", descendantNames.Cast<object>().ToList() },
                        { "linked_variable_tags", linkedTagNames.Cast<object>().ToList() },
                        { "issues", issues }
                    };
                    throw new ToolException(
                        ToolErrorCode.DependentRecordsExist,
                        "Equipment delete is blocked by dependent records; resend with force=true to delete the Equipment subtree and linked Variable Tags.",
                        details);
                }

                // Deepest-first equipment order for the cascade manifest.
                List<DbfRecord> equipmentOrdered = equipmentToDelete
                    .OrderByDescending(r => SegmentCount(FieldString(r.Values, "NAME")))
                    .ThenBy(r => FieldString(r.Values, "NAME"), StringComparer.OrdinalIgnoreCase)
                    .ThenBy(r => FieldString(r.Values, "NAME"), StringComparer.Ordinal)
                    .ThenBy(r => r.Index)
                    .ToList();
                List<string> deletedEquipmentNames = equipmentOrdered
                    .Select(r => FieldString(r.Values, "NAME"))
                    .ToList();

                List<DbfRecord> tagsToDelete = force ? tagRecordsOrdered : new List<DbfRecord>();

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupTable(ownDisplayName, own, operationId, operationTimestamp)
                };

                // A forced cascade snapshots and swaps variable.dbf in the
                // same operation when the table is present, even if no tag
                // turns out to be linked.
                bool includeVariable = force && ownVariable != null;
                if (includeVariable)
                {
                    backups.Add(BackupTable(ownDisplayName, ownVariable, operationId, operationTimestamp));
                }

                foreach (DbfRecord target in equipmentToDelete)
                {
                    byte[] raw = (byte[])target.RawBytes.Clone();
                    DbfTableFile.SetRecordDeleted(raw, true);
                    target.RawBytes = raw;
                    target.IsDeleted = true;
                }

                foreach (DbfRecord tag in tagsToDelete)
                {
                    byte[] raw = (byte[])tag.RawBytes.Clone();
                    DbfTableFile.SetRecordDeleted(raw, true);
                    tag.RawBytes = raw;
                    tag.IsDeleted = true;
                }

                WriteTableAtomically(own, ownDirectory);
                DeleteStaleIndex(ownDirectory, own.ActualFileName);
                if (includeVariable)
                {
                    WriteTableAtomically(ownVariable, ownDirectory);
                    DeleteStaleIndex(ownDirectory, ownVariable.ActualFileName);
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", ownDisplayName },
                    { "table", equipmentDefinition.WireName },
                    { "dbf_file", own.ActualFileName },
                    { "operation_id", operationId },
                    { "force", force },
                    { "deleted", deletedNames.Cast<object>().ToList() },
                    { "deleted_count", deletedNames.Count },
                    { "deleted_equipment", deletedEquipmentNames.Cast<object>().ToList() },
                    { "deleted_equipment_count", deletedEquipmentNames.Count },
                    { "deleted_variable_tags", linkedTagNames.Cast<object>().ToList() },
                    { "deleted_variable_tags_count", force ? linkedTagNames.Count : 0 },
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
                { "table", DomainTableCatalog.Get(DomainTable.Equipment).WireName },
                { "dbf_file", own != null ? own.ActualFileName : "equip.dbf" },
                { "issues", issues }
            };
            if (duplicateEntries != null && duplicateEntries.Count > 0)
            {
                details["duplicates"] = duplicateEntries;
            }

            return details;
        }

        private static Dictionary<string, object> EquipIssue(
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
            EquipPlan plan,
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
            if (asText == null)
            {
                validationIssues.Add(EquipIssue(rowIndex, plan.Name, domainField.Domain, domainField.Dbf,
                    "Field '" + domainField.Domain + "' must be a string or null."));
                return false;
            }

            storage = asText;
            return true;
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
                        { "message", "names[" + i + "] must be a string Equipment name." }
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
                    "Equipment name '" + display[pair.Key] + "' was supplied more than once (case-insensitively).", "names"));
            }

            if (dupIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'names' contains duplicate Equipment name(s); no values were deleted.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", dupIssues },
                        { "duplicates", duplicateEntries }
                    }));
            }

            return names;
        }

        private static bool HasEmptyDotSegment(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            foreach (string segment in name.Split('.'))
            {
                if (segment.Trim().Length == 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static IEnumerable<string> ProperPrefixes(string name)
        {
            string[] parts = (name ?? string.Empty).Split('.');
            for (int i = 1; i < parts.Length; i++)
            {
                yield return string.Join(".", parts, 0, i);
            }
        }

        private static int SegmentCount(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return 0;
            }

            return name.Trim().Split('.').Length;
        }

        // ------------------------------------------------------------------
        // Query helpers
        // ------------------------------------------------------------------

        private sealed class EquipCandidate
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
                { "cluster", FieldString(values, "CLUSTER") },
                { "type", FieldString(values, "TYPE") },
                { "area", FieldString(values, "AREA") },
                { "location", FieldString(values, "LOCATION") },
                { "comment", FieldString(values, "COMMENT") },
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
        // Reference sets (cluster / eqtype / equipment across the chain)
        // ------------------------------------------------------------------

        private sealed class ReferenceSets
        {
            public readonly HashSet<string> ClusterNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> EqTypeNamesUpper = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> EquipmentNamesUpper = new HashSet<string>(StringComparer.Ordinal);
        }

        private ReferenceSets BuildReferenceSets(ChainResult chain)
        {
            ReferenceSets references = new ReferenceSets();
            foreach (ChainProject project in chain.Projects)
            {
                LoadedTable clusterTable;
                bool found;
                string parseError;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.Cluster), out clusterTable, out found, out parseError))
                {
                    AddLiveNames(clusterTable, references.ClusterNamesUpper);
                }

                LoadedTable eqTypeTable;
                if (TryLoadTableByFileName(project.Directory, EqTypeDbfFileName, out eqTypeTable, out found, out parseError))
                {
                    AddLiveNames(eqTypeTable, references.EqTypeNamesUpper);
                }

                if (project.EquipmentTable != null)
                {
                    AddLiveNames(project.EquipmentTable, references.EquipmentNamesUpper);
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

        // ------------------------------------------------------------------
        // Include chain
        // ------------------------------------------------------------------

        private sealed class ChainProject
        {
            public string Name;
            public string Directory;
            public int SearchOrder;
            public bool IsOwn;
            public LoadedTable EquipmentTable;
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

        private void LoadChainEquipmentTables(ChainResult chain)
        {
            HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ChainProject project in chain.Projects)
            {
                if (project.IsOwn || project.EquipmentTable != null)
                {
                    continue;
                }

                LoadedTable loaded;
                bool found;
                string parseError;
                if (TryLoadTable(project.Directory, DomainTableCatalog.Get(DomainTable.Equipment), out loaded, out found, out parseError))
                {
                    project.EquipmentTable = loaded;
                    continue;
                }

                string warning = !found
                    ? "include_chain_broken: Include Project '" + project.Name + "' has no equip.DBF; its Equipment were skipped."
                    : "include_chain_broken: Include Project '" + project.Name + "' equip.DBF is not readable (" + parseError + "); its Equipment were skipped.";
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

        private LoadedTable LoadOwnEquipmentTable(ChainProject own)
        {
            LoadedTable loaded = LoadOwnEquipmentTable(own.Directory, own.Name);
            own.EquipmentTable = loaded;
            return loaded;
        }

        private LoadedTable LoadOwnEquipmentTable(string projectDirectory, string projectDisplayName)
        {
            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Equipment);
            LoadedTable loaded;
            bool found;
            string parseError;
            if (TryLoadTable(projectDirectory, definition, out loaded, out found, out parseError))
            {
                if (loaded.Table.FindField("NAME") == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table 'equipment' is not a readable dBASE III file: equip.DBF has no NAME field.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "table", definition.WireName },
                            { "dbf_file", loaded.ActualFileName },
                            { "project_name", projectDisplayName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("equip.DBF must contain a NAME field.", "dbf_file")) }
                        }));
                }

                return loaded;
            }

            if (!found)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Table 'equipment' (equip.dbf) was not found in the Project.",
                    new Dictionary<string, object>
                    {
                        { "table", definition.WireName },
                        { "dbf_file", definition.CanonicalDbfFileName },
                        { "project_name", projectDisplayName },
                        { "reason", "equipment_table_missing" }
                    });
            }

            throw TopologyToolArguments.Validation(
                "Table 'equipment' is not a readable dBASE III file: " + parseError,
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
            bool found;
            bool ok = TryLoadTableByFileName(projectDirectory, definition.CanonicalDbfFileName, out loaded, out found, out parseError);
            fileFound = found;
            if (ok && loaded != null)
            {
                loaded.Definition = definition;
            }

            return ok;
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
                    "Equipment write tools require a host environment, which is not configured.");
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
