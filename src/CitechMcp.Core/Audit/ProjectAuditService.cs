using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Audit
{
    /// <summary>
    /// Offline <b>Cross-Reference Audit</b> service behind
    /// <c>find_tag_references</c> and <c>audit_project</c> (issue #70,
    /// ADR-0024). Read-only: DBF tables and <c>.ci</c> <b>Cicode Files</b>
    /// are scanned directly on disk, so both tools work while Studio or
    /// <b>Runtime</b> is open (no <b>Studio Lockout</b> / <b>Runtime
    /// Lockout</b>). Optional <c>include_graphics_pages</c> adds read-only
    /// <b>Graphics Page</b> expression scanning through the existing
    /// <see cref="IGraphicsBuilderBridge"/> seam
    /// (<c>EnumeratePageObjects</c>); an unavailable bridge degrades to a
    /// non-blocking envelope warning.
    ///
    /// Tag identity follows the frozen services: a reference resolves to a
    /// live <b>Variable Tag</b> when its normalized text (one optional
    /// leading backslash stripped) equals a live <c>VARIABLE.DBF</c> NAME
    /// case-insensitively, or when its last dot/backslash segment does.
    /// Cicode candidates are conservative: declared functions, parameters
    /// and variables, Cicode keywords/built-ins, call positions and
    /// equipment/item references never count as dangling tag references.
    /// </summary>
    public sealed class ProjectAuditService
    {
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string CicodeExtension = ".ci";

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private static readonly string[] CategoryOrder =
        {
            "variable_tags", "digital_alarms", "analog_alarms", "advanced_alarms",
            "trends", "equipment", "cicode_files", "graphics_pages"
        };

        private static readonly string[] RuleOrder =
        {
            "duplicate_io_address", "dangling_tag_reference", "orphan_variable_tag",
            "broken_topology_link", "startup_page_missing", "broken_include_chain",
            "protocol_address_warning"
        };

        private readonly ToolContext _context;

        public ProjectAuditService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // find_tag_references
        // ------------------------------------------------------------------

        /// <summary>
        /// Traces references to one or more <b>Variable Tags</b> (exact
        /// <c>tags[]</c> and/or a <c>pattern</c>: anchored wildcard when it
        /// contains <c>*</c>/<c>?</c>, case-insensitive substring otherwise)
        /// across <c>VARIABLE.DBF</c> (definitions), the alarm tables,
        /// <c>TREND.DBF</c>, <c>EQUIP.DBF</c> and all <c>.ci</c> Cicode
        /// files, optionally across the <b>Include</b> chain and optionally
        /// through <b>Graphics Pages</b>. Returns per-tag references grouped
        /// by category plus total counts.
        /// </summary>
        public ToolResult FindTagReferences(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            List<string> requestedTags = ParseRequestedTags(arguments);
            string pattern = TopologyToolArguments.OptionalString(arguments, "pattern");
            if (!string.IsNullOrWhiteSpace(pattern))
            {
                pattern = pattern.Trim();
            }
            else
            {
                pattern = null;
            }

            if (requestedTags.Count == 0 && pattern == null)
            {
                throw TopologyToolArguments.Validation(
                    "Pass at least one of 'tags' (a non-empty string array) or 'pattern'.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "At least one of 'tags' or 'pattern' is required.", "tags"))
                        }
                    }));
            }

            bool includeChain = TopologyToolArguments.GetBool(arguments, "include_chain", false);
            bool includeGraphics;
            List<string> graphicsPagesFilter = ParseGraphicsPagesFilter(arguments, projectName, out includeGraphics);

            AuditSnapshot snapshot = BuildSnapshot(projectName, includeChain, includeGraphics, graphicsPagesFilter);

            List<TargetTag> targets = new List<TargetTag>();
            HashSet<string> targetKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string requested in requestedTags)
            {
                if (targetKeys.Add(requested))
                {
                    targets.Add(new TargetTag { Requested = requested, Canonical = CanonicalTag(snapshot, requested) });
                }
            }

            if (pattern != null)
            {
                foreach (string knownTag in snapshot.TagDisplayByNormalized.Values
                    .OrderBy(t => t, StringComparer.OrdinalIgnoreCase))
                {
                    if (MatchesPattern(knownTag, pattern) && targetKeys.Add(knownTag))
                    {
                        targets.Add(new TargetTag { Requested = knownTag, Canonical = knownTag });
                    }
                }
            }

            List<ReferenceEntry> references = CollectReferences(snapshot);
            Dictionary<TargetTag, List<ReferenceEntry>> matched = new Dictionary<TargetTag, List<ReferenceEntry>>();
            foreach (TargetTag target in targets)
            {
                matched[target] = new List<ReferenceEntry>();
            }

            List<TargetTag> adHocTargets = new List<TargetTag>();
            foreach (ReferenceEntry reference in references)
            {
                TargetTag hit = null;
                foreach (TargetTag target in targets)
                {
                    if (MatchesTarget(reference.Identifier, target))
                    {
                        hit = target;
                        break;
                    }
                }

                if (hit == null && pattern != null && MatchesPattern(reference.Identifier, pattern))
                {
                    string key = CicodeReferenceScanner.Normalize(reference.Identifier);
                    hit = adHocTargets.FirstOrDefault(t =>
                        string.Equals(CicodeReferenceScanner.Normalize(t.Requested), key, StringComparison.OrdinalIgnoreCase));
                    if (hit == null)
                    {
                        hit = new TargetTag { Requested = key, Canonical = null, IsPatternExposed = true };
                        adHocTargets.Add(hit);
                        targets.Add(hit);
                        matched[hit] = new List<ReferenceEntry>();
                    }
                }

                if (hit != null)
                {
                    matched[hit].Add(reference);
                }
            }

            List<object> tagEntries = new List<object>();
            int totalReferences = 0;
            int matchedTags = 0;
            foreach (TargetTag target in targets)
            {
                List<ReferenceEntry> hits = matched[target]
                    .OrderBy(r => CategoryRank(r.Category))
                    .ThenBy(r => r.Slot.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(r => r.Location, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                bool found = target.Canonical != null;
                if (found)
                {
                    matchedTags++;
                }

                totalReferences += hits.Count;
                Dictionary<string, object> byCategory = new Dictionary<string, object>();
                foreach (string category in CategoryOrder)
                {
                    byCategory[category] = hits.Count(r => string.Equals(r.Category, category, StringComparison.Ordinal));
                }

                List<object> referenceList = hits.Select(r => (object)r.ToDictionary()).ToList();
                Dictionary<string, object> entry = new Dictionary<string, object>
                {
                    { "tag", target.Canonical ?? target.Requested },
                    { "requested_tag", target.Requested },
                    { "found_in_variable_dbf", found },
                    { "total_reference_count", hits.Count },
                    { "references_by_category", byCategory },
                    { "references", referenceList }
                };
                tagEntries.Add(entry);
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", snapshot.Own.Name },
                { "tags", tagEntries },
                { "requested_tags", requestedTags.Cast<object>().ToList() },
                { "pattern", pattern },
                { "include_chain", includeChain },
                { "include_graphics_pages", includeGraphics },
                { "total_reference_count", totalReferences },
                { "matched_tag_count", matchedTags },
                { "chain_projects", snapshot.Slots.Select(s => (object)s.Name).ToList() },
                { "graphics_pages_scanned", snapshot.GraphicsPagesScanned }
            };
            return ToolResult.Success(data, snapshot.Warnings);
        }

        // ------------------------------------------------------------------
        // audit_project
        // ------------------------------------------------------------------

        /// <summary>
        /// Runs the deterministic pre-compile **Cross-Reference Audit**:
        /// <c>duplicate_io_address</c>, <c>dangling_tag_reference</c>,
        /// <c>orphan_variable_tag</c>, <c>broken_topology_link</c>,
        /// <c>startup_page_missing</c>, <c>broken_include_chain</c> and the
        /// non-blocking <c>protocol_address_warning</c> (Issue #81).
        /// <c>include_chain</c> defaults to true (the full chain is the
        /// compile-time namespace); <c>include_graphics_pages</c> defaults
        /// to false.
        /// </summary>
        public ToolResult AuditProject(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            bool includeChain = TopologyToolArguments.GetBool(arguments, "include_chain", true);
            bool includeGraphics;
            List<string> graphicsPagesFilter = ParseGraphicsPagesFilter(arguments, projectName, out includeGraphics);

            AuditSnapshot snapshot = BuildSnapshot(projectName, includeChain, includeGraphics, graphicsPagesFilter);
            List<AuditFinding> findings = new List<AuditFinding>();

            findings.AddRange(FindDuplicateIoAddresses(snapshot));
            findings.AddRange(FindDanglingTagReferences(snapshot));
            findings.AddRange(FindOrphanVariableTags(snapshot));
            findings.AddRange(FindBrokenTopologyLinks(snapshot));
            findings.AddRange(FindProtocolAddressWarnings(snapshot));
            findings.AddRange(FindMissingStartupPages(snapshot));
            if (includeChain)
            {
                findings.AddRange(FindBrokenIncludeChain(snapshot));
            }

            List<AuditFinding> ordered = findings
                .OrderBy(f => RuleRank(f.RuleId))
                .ThenBy(f => f.Location, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Symbol, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Message, StringComparer.Ordinal)
                .ToList();

            Dictionary<string, object> countsByRule = new Dictionary<string, object>();
            foreach (string rule in RuleOrder)
            {
                countsByRule[rule] = ordered.Count(f => string.Equals(f.RuleId, rule, StringComparison.Ordinal));
            }

            int errors = ordered.Count(f => f.Severity == "error");
            int warnings = ordered.Count(f => f.Severity == "warning");
            int info = ordered.Count(f => f.Severity == "info");
            Dictionary<string, object> summary = new Dictionary<string, object>
            {
                { "errors", errors },
                { "warnings", warnings },
                { "info", info },
                { "total", ordered.Count },
                { "clean", errors == 0 }
            };

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", snapshot.Own.Name },
                { "include_chain", includeChain },
                { "include_graphics_pages", includeGraphics },
                { "findings", ordered.Select(f => (object)f.ToDictionary()).ToList() },
                { "summary", summary },
                { "counts_by_rule", countsByRule },
                { "chain_projects", snapshot.Slots.Select(s => (object)s.Name).ToList() },
                { "tags_scanned", snapshot.Variables.Count },
                { "cicode_files_scanned", snapshot.CicodeScans.Count },
                { "graphics_pages_scanned", snapshot.GraphicsPagesScanned }
            };
            return ToolResult.Success(data, snapshot.Warnings);
        }

        // ------------------------------------------------------------------
        // Audit rules
        // ------------------------------------------------------------------

        private static List<AuditFinding> FindDuplicateIoAddresses(AuditSnapshot snapshot)
        {
            List<AuditFinding> findings = new List<AuditFinding>();
            Dictionary<string, List<VariableInfo>> groups =
                new Dictionary<string, List<VariableInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (VariableInfo variable in snapshot.Variables)
            {
                if (variable.Unit.Length == 0 || variable.Address.Length == 0)
                {
                    continue;
                }

                string key = variable.Cluster + "|" + variable.Unit + "|" + variable.Address;
                List<VariableInfo> members;
                if (!groups.TryGetValue(key, out members))
                {
                    members = new List<VariableInfo>();
                    groups[key] = members;
                }

                members.Add(variable);
            }

            foreach (KeyValuePair<string, List<VariableInfo>> group in groups)
            {
                if (group.Value.Count < 2)
                {
                    continue;
                }

                VariableInfo first = group.Value[0];
                string symbol = group.Key;
                string tags = string.Join(", ", group.Value.Select(v => v.Name + " (" + v.Slot.Name + ")"));
                findings.Add(new AuditFinding
                {
                    Severity = "error",
                    RuleId = "duplicate_io_address",
                    Location = first.Slot.Name + "/" + first.TableFileName + " (CLUSTER|UNIT|ADDR)",
                    Symbol = symbol,
                    Message = "Multiple live Variable Tags share the same (CLUSTER, UNIT, ADDR) "
                        + "('" + symbol + "'): " + tags + ".",
                    Remediation = "Assign a unique address per IO Device, or remove the duplicate Variable Tag(s)."
                });
            }

            return findings;
        }

        /// <summary>
        /// Issue #81: non-blocking protocol address warnings for every OWN
        /// Project Variable Tag whose UNIT resolves (own + Include chain) to
        /// an IO Device with a known PROTOCOL. Unknown/blank protocols and
        /// the permissive GENERIC protocol produce no findings.
        /// </summary>
        private static List<AuditFinding> FindProtocolAddressWarnings(AuditSnapshot snapshot)
        {
            List<AuditFinding> findings = new List<AuditFinding>();
            foreach (VariableInfo variable in snapshot.Variables)
            {
                if (!variable.Slot.IsOwn || string.IsNullOrWhiteSpace(variable.Unit))
                {
                    continue;
                }

                string protocol;
                if (!snapshot.UnitProtocols.TryGetValue(variable.Unit.Trim(), out protocol)
                    || string.IsNullOrWhiteSpace(protocol))
                {
                    continue;
                }

                string normalizedProtocol = protocol.Trim().ToUpperInvariant();
                foreach (string warning in ProtocolAddressValidator.Validate(protocol, variable.Address, variable.Type))
                {
                    findings.Add(new AuditFinding
                    {
                        Severity = "warning",
                        RuleId = "protocol_address_warning",
                        Location = "VARIABLE.DBF:" + variable.Name,
                        Symbol = variable.Name,
                        Message = "Variable Tag '" + variable.Name + "' on IO Device '" + variable.Unit
                            + "' (PROTOCOL=" + normalizedProtocol + ", TYPE=" + (variable.Type ?? string.Empty)
                            + ") address '" + variable.Address + "': " + warning,
                        Remediation = "Correct the Variable Tag address to a form valid for PROTOCOL '"
                            + normalizedProtocol + "', or change the IO Device PROTOCOL if the address form is intended for a different driver."
                    });
                }
            }

            return findings;
        }

        private List<AuditFinding> FindDanglingTagReferences(AuditSnapshot snapshot)
        {
            List<AuditFinding> findings = new List<AuditFinding>();

            // DBF expression fields: one finding per record/field/symbol.
            foreach (AlarmRowInfo alarm in snapshot.Alarms)
            {
                foreach (KeyValuePair<string, string> field in alarm.ReferenceFields)
                {
                    Dictionary<string, AuditFinding> perField =
                        new Dictionary<string, AuditFinding>(StringComparer.OrdinalIgnoreCase);
                    AddDanglingForExpression(
                        snapshot, perField, field.Value, alarm.Slot.Name + "/" + alarm.TableFileName + " " + field.Key);
                    findings.AddRange(perField.Values);
                }
            }

            foreach (TrendInfo trend in snapshot.Trends)
            {
                Dictionary<string, AuditFinding> perTrend =
                    new Dictionary<string, AuditFinding>(StringComparer.OrdinalIgnoreCase);
                AddDanglingForExpression(
                    snapshot, perTrend, trend.Expr, trend.Slot.Name + "/" + trend.TableFileName + " EXPR");
                findings.AddRange(perTrend.Values);
            }

            // Cicode: per file/symbol, first occurrence anchors the location.
            // Ticket #75 live-hardening: dangling ERRORS are raised only
            // for the OWN Project's Cicode files. Include-chain library
            // Cicode (System/Include/SA_Include/...) references vendor
            // constants defined outside .ci text (compiled headers), so
            // scanning it produced 544 unactionable false positives on a
            // clean real SA starter project (V4.0 live gate, run 1).
            // Chain Cicode still contributes to find_tag_references and
            // orphan detection via CollectReferences; DBF expression
            // dangling checks above remain chain-wide (plain tag names,
            // deterministically resolvable).
            Dictionary<string, AuditFinding> cicodeFindings =
                new Dictionary<string, AuditFinding>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, int> cicodeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (CicodeFileScan scan in snapshot.CicodeScans)
            {
                if (!scan.Slot.IsOwn)
                {
                    continue;
                }
                foreach (CicodeIdentifierOccurrence occurrence in scan.Result.Occurrences)
                {
                    if (!IsDanglingCandidate(snapshot, scan, occurrence))
                    {
                        continue;
                    }

                    string key = scan.Slot.Name + "|" + scan.Result.FileName + "|"
                        + CicodeReferenceScanner.Normalize(occurrence.Identifier);
                    int count;
                    cicodeCounts.TryGetValue(key, out count);
                    cicodeCounts[key] = count + 1;
                    if (!cicodeFindings.ContainsKey(key))
                    {
                        cicodeFindings[key] = new AuditFinding
                        {
                            Severity = "error",
                            RuleId = "dangling_tag_reference",
                            Location = scan.Slot.Name + "/" + scan.Result.FileName + ":"
                                + occurrence.Line + ":" + occurrence.Column,
                            Symbol = occurrence.Identifier,
                            Message = "Cicode identifier '" + occurrence.Identifier + "' in "
                                + scan.Result.FileName + " does not resolve to a Variable Tag, declared "
                                + "function/parameter/variable, Cicode built-in, or equipment item.",
                            Remediation = "Create the Variable Tag, fix the spelling, or declare the identifier in Cicode."
                        };
                    }
                }
            }

            foreach (KeyValuePair<string, AuditFinding> pair in cicodeFindings)
            {
                int count = cicodeCounts[pair.Key];
                if (count > 1)
                {
                    pair.Value.Message += " (" + count + " occurrences in the file.)";
                }

                findings.Add(pair.Value);
            }

            // Graphics Pages: per page/AN/field/symbol (skip static display
            // label text — dynamic text bindings are covered by display_value
            // and display_states).
            foreach (GraphicsExpressionInfo expression in snapshot.GraphicsExpressions)
            {
                if (string.Equals(expression.Field, "text", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Dictionary<string, AuditFinding> perExpression =
                    new Dictionary<string, AuditFinding>(StringComparer.OrdinalIgnoreCase);
                AddDanglingForExpression(snapshot, perExpression, expression.Expression, expression.Location, expression);
                findings.AddRange(perExpression.Values);
            }

            return findings;
        }

        private void AddDanglingForExpression(
            AuditSnapshot snapshot,
            Dictionary<string, AuditFinding> findingsBySymbol,
            string expression,
            string location,
            GraphicsExpressionInfo graphics = null)
        {
            if (string.IsNullOrWhiteSpace(expression))
            {
                return;
            }

            CicodeScanResult scan = CicodeReferenceScanner.Scan(location, expression);
            bool isTrendPen = graphics != null
                && !string.IsNullOrEmpty(graphics.Field)
                && graphics.Field.StartsWith("trend.pens", StringComparison.OrdinalIgnoreCase);
            foreach (CicodeIdentifierOccurrence occurrence in scan.Occurrences)
            {
                if (!IsDanglingCandidate(snapshot, null, occurrence))
                {
                    continue;
                }

                string symbolKey = CicodeReferenceScanner.Normalize(occurrence.Identifier);
                if (isTrendPen
                    && (snapshot.TrendNames.Contains(symbolKey)
                        || snapshot.TrendNames.Contains(CicodeReferenceScanner.LastSegment(symbolKey))))
                {
                    continue;
                }

                if (findingsBySymbol.ContainsKey(symbolKey))
                {
                    continue;
                }

                findingsBySymbol[symbolKey] = new AuditFinding
                {
                    Severity = "error",
                    RuleId = "dangling_tag_reference",
                    Location = location,
                    Symbol = occurrence.Identifier,
                    Message = isTrendPen
                        ? "Trend pen reference '" + occurrence.Identifier + "' at " + location
                            + " does not resolve to a live Trend Tag or Variable Tag in the Project or its Include chain."
                        : "Tag reference '" + occurrence.Identifier + "' at " + location
                            + " does not resolve to a live Variable Tag in the Project or its Include chain.",
                    Remediation = isTrendPen
                        ? "Bind the Trend Object pen to an existing Trend Tag or Variable Tag."
                        : (graphics != null
                            ? "Bind the Graphics Page object to an existing Variable Tag or create the missing Variable Tag."
                            : "Create the Variable Tag, fix the spelling, or remove the dangling reference.")
                };
            }
        }

        private static List<AuditFinding> FindOrphanVariableTags(AuditSnapshot snapshot)
        {
            HashSet<string> referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ReferenceEntry reference in CollectReferences(snapshot))
            {
                if (reference.Category == "variable_tags" || reference.Category == "equipment")
                {
                    continue;
                }

                string canonical;
                if (TryResolveTag(snapshot, reference.Identifier, out canonical))
                {
                    referenced.Add(CicodeReferenceScanner.Normalize(canonical));
                }
            }

            List<AuditFinding> findings = new List<AuditFinding>();
            foreach (VariableInfo variable in snapshot.Variables)
            {
                if (referenced.Contains(CicodeReferenceScanner.Normalize(variable.Name)))
                {
                    continue;
                }

                findings.Add(new AuditFinding
                {
                    Severity = "info",
                    RuleId = "orphan_variable_tag",
                    Location = variable.Slot.Name + "/" + variable.TableFileName,
                    Symbol = variable.Name,
                    Message = "Variable Tag '" + variable.Name + "' is not referenced by any Alarm, Trend Tag, "
                        + "Cicode file" + (snapshot.IncludeGraphicsPages ? " or Graphics Page" : "") + ".",
                    Remediation = "Reference the tag from an Alarm, Trend Tag, Cicode file or Graphics Page, or delete the unused tag."
                });
            }

            return findings;
        }

        private static List<AuditFinding> FindBrokenTopologyLinks(AuditSnapshot snapshot)
        {
            List<AuditFinding> findings = new List<AuditFinding>();

            foreach (VariableInfo variable in snapshot.Variables)
            {
                AddTopologyFinding(findings, snapshot, variable.Slot, variable.TableFileName, variable.Name,
                    "CLUSTER", variable.Cluster, snapshot.Clusters, snapshot.ClusterTablePresent);
                AddTopologyFinding(findings, snapshot, variable.Slot, variable.TableFileName, variable.Name,
                    "UNIT", variable.Unit, snapshot.Units, snapshot.UnitTablePresent);
                AddTopologyFinding(findings, snapshot, variable.Slot, variable.TableFileName, variable.Name,
                    "EQUIP", variable.Equip, snapshot.Equipment, snapshot.EquipmentTablePresent);
            }

            foreach (AlarmRowInfo alarm in snapshot.Alarms)
            {
                AddTopologyFinding(findings, snapshot, alarm.Slot, alarm.TableFileName, alarm.Tag,
                    "CLUSTER", alarm.Cluster, snapshot.Clusters, snapshot.ClusterTablePresent);
                AddTopologyFinding(findings, snapshot, alarm.Slot, alarm.TableFileName, alarm.Tag,
                    "CATEGORY", alarm.CategoryValue, snapshot.Categories, snapshot.CategoryTablePresent);
                AddTopologyFinding(findings, snapshot, alarm.Slot, alarm.TableFileName, alarm.Tag,
                    "EQUIP", alarm.Equip, snapshot.Equipment, snapshot.EquipmentTablePresent);
            }

            foreach (TrendInfo trend in snapshot.Trends)
            {
                AddTopologyFinding(findings, snapshot, trend.Slot, trend.TableFileName, trend.Name,
                    "CLUSTER", trend.Cluster, snapshot.Clusters, snapshot.ClusterTablePresent);
                AddTopologyFinding(findings, snapshot, trend.Slot, trend.TableFileName, trend.Name,
                    "EQUIP", trend.Equip, snapshot.Equipment, snapshot.EquipmentTablePresent);
            }

            return findings;
        }

        private static void AddTopologyFinding(
            List<AuditFinding> findings,
            AuditSnapshot snapshot,
            ProjectSlot slot,
            string tableFileName,
            string recordName,
            string fieldName,
            string value,
            HashSet<string> knownValues,
            bool tablePresent)
        {
            if (!tablePresent || string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (knownValues.Contains(value.Trim()))
            {
                return;
            }

            string tableLabel = fieldName == "CATEGORY" ? "ALMCAT.DBF (category.DBF)"
                : fieldName == "CLUSTER" ? "CLUSTER.DBF"
                : fieldName == "UNIT" ? "UNITS.DBF"
                : "EQUIP.DBF";
            findings.Add(new AuditFinding
            {
                Severity = "error",
                RuleId = "broken_topology_link",
                Location = slot.Name + "/" + tableFileName + " " + fieldName,
                Symbol = value.Trim(),
                Message = "Record '" + recordName + "' references missing " + fieldName + " value '"
                    + value.Trim() + "' (no live " + tableLabel + " row in the Project or its Include chain).",
                Remediation = "Create the referenced " + fieldName + " record or correct the reference."
            });
        }

        private static List<AuditFinding> FindMissingStartupPages(AuditSnapshot snapshot)
        {
            List<AuditFinding> findings = new List<AuditFinding>();
            foreach (ParameterInfo parameter in snapshot.Parameters)
            {
                bool isGateStartup = string.Equals(parameter.Section, "Page", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(parameter.Name, "Startup", StringComparison.OrdinalIgnoreCase);
                bool isMultiMonitorStartup = string.Equals(parameter.Section, "MultiMonitors", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(parameter.Name, "StartupPageScreen1", StringComparison.OrdinalIgnoreCase);
                if (!isGateStartup && !isMultiMonitorStartup)
                {
                    continue;
                }

                string pageName = parameter.Data.Trim();
                if (pageName.Length == 0 || snapshot.Pages.Contains(pageName))
                {
                    continue;
                }

                string key = "[" + parameter.Section + "]" + parameter.Name;
                findings.Add(new AuditFinding
                {
                    Severity = "warning",
                    RuleId = "startup_page_missing",
                    Location = parameter.Slot.Name + "/" + parameter.TableFileName + " " + key,
                    Symbol = pageName,
                    Message = "Project Parameter '" + key + "' references Graphics Page '" + pageName
                        + "', which is not present in PAGES.DBF (or the Include chain).",
                    Remediation = "Create the startup Graphics Page or point the parameter at an existing page."
                });
            }

            return findings;
        }

        private static List<AuditFinding> FindBrokenIncludeChain(AuditSnapshot snapshot)
        {
            List<AuditFinding> findings = new List<AuditFinding>();
            foreach (BrokenIncludeInfo broken in snapshot.Chain.BrokenIncludes)
            {
                findings.Add(new AuditFinding
                {
                    Severity = "error",
                    RuleId = "broken_include_chain",
                    Location = broken.ParentDisplay + "/INCLUDE.DBF NAME",
                    Symbol = broken.EntryName,
                    Message = "Include '" + broken.EntryName + "' referenced by '" + broken.ParentDisplay
                        + "' is broken (" + broken.Reason + ").",
                    Remediation = "Register the included Project in MASTER.DBF (or remove the Include) and ensure its directory exists."
                });
            }

            foreach (string cyclePath in snapshot.Chain.CircularPaths)
            {
                string first = cyclePath.Split(new[] { " -> " }, StringSplitOptions.None)[0];
                findings.Add(new AuditFinding
                {
                    Severity = "error",
                    RuleId = "broken_include_chain",
                    Location = first + "/INCLUDE.DBF NAME",
                    Symbol = first,
                    Message = "Circular Include chain detected: " + cyclePath + ".",
                    Remediation = "Remove one Include link from the cycle so the Include graph is acyclic."
                });
            }

            foreach (string projectDisplay in snapshot.Chain.MissingIncludeTables)
            {
                findings.Add(new AuditFinding
                {
                    Severity = "error",
                    RuleId = "broken_include_chain",
                    Location = projectDisplay + "/INCLUDE.DBF",
                    Symbol = projectDisplay,
                    Message = "Project '" + projectDisplay + "' has no readable INCLUDE.DBF table; "
                        + "its context could not be traversed.",
                    Remediation = "Restore INCLUDE.DBF in the Project directory."
                });
            }

            return findings;
        }

        // ------------------------------------------------------------------
        // Reference collection (shared by find + audit)
        // ------------------------------------------------------------------

        private static List<ReferenceEntry> CollectReferences(AuditSnapshot snapshot)
        {
            List<ReferenceEntry> references = new List<ReferenceEntry>();

            foreach (VariableInfo variable in snapshot.Variables)
            {
                references.Add(new ReferenceEntry
                {
                    Category = "variable_tags",
                    Slot = variable.Slot,
                    Identifier = variable.Name,
                    Location = variable.Slot.Name + "/" + variable.TableFileName + " NAME",
                    Extra = new Dictionary<string, object>
                    {
                        { "tag_name", variable.Name },
                        { "record_index", variable.Index },
                        { "unit", variable.Unit },
                        { "cluster", variable.Cluster },
                        { "address", variable.Address },
                        { "equipment", variable.Equip }
                    }
                });
            }

            foreach (EquipmentInfo equipment in snapshot.EquipmentRows)
            {
                references.Add(new ReferenceEntry
                {
                    Category = "equipment",
                    Slot = equipment.Slot,
                    Identifier = equipment.Name,
                    Location = equipment.Slot.Name + "/" + equipment.TableFileName + " NAME",
                    Extra = new Dictionary<string, object>
                    {
                        { "equipment_name", equipment.Name },
                        { "record_index", equipment.Index }
                    }
                });
            }

            foreach (AlarmRowInfo alarm in snapshot.Alarms)
            {
                foreach (KeyValuePair<string, string> field in alarm.ReferenceFields)
                {
                    CicodeScanResult scan = CicodeReferenceScanner.Scan(alarm.TableFileName, field.Value);
                    foreach (CicodeIdentifierOccurrence occurrence in scan.Occurrences)
                    {
                        references.Add(new ReferenceEntry
                        {
                            Category = alarm.Category,
                            Slot = alarm.Slot,
                            Identifier = occurrence.Identifier,
                            Location = alarm.Slot.Name + "/" + alarm.TableFileName + " " + field.Key,
                            Extra = new Dictionary<string, object>
                            {
                                { "alarm_name", alarm.Tag },
                                { "alarm_type", alarm.AlarmType },
                                { "field", field.Key },
                                { "expression", field.Value },
                                { "record_index", alarm.Index }
                            }
                        });
                    }
                }
            }

            foreach (TrendInfo trend in snapshot.Trends)
            {
                foreach (KeyValuePair<string, string> field in trend.ReferenceFields)
                {
                    CicodeScanResult scan = CicodeReferenceScanner.Scan(trend.TableFileName, field.Value);
                    foreach (CicodeIdentifierOccurrence occurrence in scan.Occurrences)
                    {
                        references.Add(new ReferenceEntry
                        {
                            Category = "trends",
                            Slot = trend.Slot,
                            Identifier = occurrence.Identifier,
                            Location = trend.Slot.Name + "/" + trend.TableFileName + " " + field.Key,
                            Extra = new Dictionary<string, object>
                            {
                                { "trend_name", trend.Name },
                                { "field", field.Key },
                                { "expression", field.Value },
                                { "record_index", trend.Index }
                            }
                        });
                    }
                }
            }

            foreach (CicodeFileScan scan in snapshot.CicodeScans)
            {
                foreach (CicodeIdentifierOccurrence occurrence in scan.Result.Occurrences)
                {
                    string normalized = CicodeReferenceScanner.Normalize(occurrence.Identifier);
                    if (scan.Result.DeclaredNames.Contains(normalized)
                        || scan.Result.DeclaredNames.Contains(CicodeReferenceScanner.LastSegment(normalized))
                        || scan.Result.DeclaredNames.Contains(CicodeReferenceScanner.FirstSegment(normalized)))
                    {
                        continue;
                    }

                    if (CicodeReferenceScanner.IsBuiltinOrKeyword(normalized)
                        && !TryResolveTag(snapshot, normalized, out _))
                    {
                        continue;
                    }

                    references.Add(new ReferenceEntry
                    {
                        Category = "cicode_files",
                        Slot = scan.Slot,
                        Identifier = occurrence.Identifier,
                        Location = scan.Slot.Name + "/" + scan.Result.FileName + ":"
                            + occurrence.Line + ":" + occurrence.Column,
                        Extra = new Dictionary<string, object>
                        {
                            { "file", scan.Result.FileName },
                            { "line", occurrence.Line },
                            { "column", occurrence.Column },
                            { "snippet", occurrence.Snippet }
                        }
                    });
                }
            }

            foreach (GraphicsExpressionInfo expression in snapshot.GraphicsExpressions)
            {
                CicodeScanResult scan = CicodeReferenceScanner.Scan(expression.PageName, expression.Expression);
                foreach (CicodeIdentifierOccurrence occurrence in scan.Occurrences)
                {
                    if (CicodeReferenceScanner.IsBuiltinOrKeyword(occurrence.Identifier)
                        && !TryResolveTag(snapshot, occurrence.Identifier, out _))
                    {
                        continue;
                    }

                    references.Add(new ReferenceEntry
                    {
                        Category = "graphics_pages",
                        Slot = expression.Slot,
                        Identifier = occurrence.Identifier,
                        Location = expression.Location,
                        Extra = new Dictionary<string, object>
                        {
                            { "page_name", expression.PageName },
                            { "animation_number", expression.AnimationNumber },
                            { "field", expression.Field },
                            { "expression", expression.Expression }
                        }
                    });
                }
            }

            return references;
        }

        // ------------------------------------------------------------------
        // Snapshot building
        // ------------------------------------------------------------------

        private AuditSnapshot BuildSnapshot(
            string projectName,
            bool includeChain,
            bool includeGraphicsPages,
            List<string> graphicsPagesFilter = null)
        {
            string userRoot = ResolveUserRootOrNull();
            RegistryLookup registry = LoadRegistry(userRoot);
            string ownDirectory;
            string ownDisplay;
            string reason;
            ownDirectory = ResolveProjectDirectory(projectName, registry, userRoot, out ownDisplay, out reason);
            if (ownDirectory == null)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectName + "' is not registered in MASTER.DBF.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", reason ?? "not_registered" }
                    });
            }

            ChainWalkResult chain = WalkChain(
                projectName, ownDirectory, ownDisplay, registry, userRoot, includeChain);

            AuditSnapshot snapshot = new AuditSnapshot
            {
                Own = chain.Own,
                Slots = chain.Projects,
                Chain = chain,
                IncludeGraphicsPages = includeGraphicsPages,
                Warnings = new List<string>(chain.Warnings)
            };

            foreach (ProjectSlot slot in chain.Projects)
            {
                LoadSlotTables(snapshot, slot);
                LoadSlotCicode(snapshot, slot);
            }

            if (includeGraphicsPages)
            {
                LoadGraphicsExpressions(snapshot, graphicsPagesFilter);
            }

            return snapshot;
        }

        private void LoadSlotTables(AuditSnapshot snapshot, ProjectSlot slot)
        {
            LoadedTable variables = LoadTable(snapshot, slot, "variable");
            snapshot.Tables[slot.Name + "|variable"] = variables;
            foreach (DbfRecord record in variables.LiveRecords)
            {
                string name = FieldString(record, "NAME");
                if (name.Length == 0)
                {
                    continue;
                }

                VariableInfo info = new VariableInfo
                {
                    Slot = slot,
                    TableFileName = variables.ActualFileName,
                    Index = record.Index,
                    Name = name,
                    Type = FieldString(record, "TYPE"),
                    Unit = FieldString(record, "UNIT"),
                    Address = FieldString(record, "ADDR"),
                    Cluster = FieldString(record, "CLUSTER"),
                    Equip = FieldString(record, "EQUIP")
                };
                snapshot.Variables.Add(info);
                string normalized = CicodeReferenceScanner.Normalize(name);
                if (!snapshot.TagDisplayByNormalized.ContainsKey(normalized))
                {
                    snapshot.TagDisplayByNormalized[normalized] = name;
                }
            }

            LoadAlarmRows(snapshot, slot, "digalm", "digital", "digital_alarms", new[] { "VAR_A", "VAR_B", "VAR_C" });
            LoadAlarmRows(snapshot, slot, "anaalm", "analog", "analog_alarms", new[] { "VAR" });
            LoadAlarmRows(snapshot, slot, "advalm", "advanced", "advanced_alarms", new[] { "EXPR" });

            LoadedTable trends = LoadTable(snapshot, slot, "trend");
            snapshot.Tables[slot.Name + "|trend"] = trends;
            foreach (DbfRecord record in trends.LiveRecords)
            {
                Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (HasField(trends, "EXPR"))
                {
                    fields["EXPR"] = FieldString(record, "EXPR");
                }

                if (HasField(trends, "TRIG") && FieldString(record, "TRIG").Length > 0)
                {
                    fields["TRIG"] = FieldString(record, "TRIG");
                }

                string trendName = FieldString(record, "NAME");
                snapshot.Trends.Add(new TrendInfo
                {
                    Slot = slot,
                    TableFileName = trends.ActualFileName,
                    Index = record.Index,
                    Name = trendName,
                    Expr = FieldString(record, "EXPR"),
                    Cluster = FieldString(record, "CLUSTER"),
                    Equip = FieldString(record, "EQUIP"),
                    ReferenceFields = fields
                });
                if (trendName.Length > 0)
                {
                    snapshot.TrendNames.Add(CicodeReferenceScanner.Normalize(trendName));
                }
            }

            LoadedTable equipment = LoadTable(snapshot, slot, "equip");
            snapshot.Tables[slot.Name + "|equip"] = equipment;
            snapshot.EquipmentTablePresent |= equipment.Present;
            foreach (DbfRecord record in equipment.LiveRecords)
            {
                string name = FieldString(record, "NAME");
                if (name.Length == 0)
                {
                    continue;
                }

                snapshot.EquipmentRows.Add(new EquipmentInfo
                {
                    Slot = slot,
                    TableFileName = equipment.ActualFileName,
                    Index = record.Index,
                    Name = name
                });
                snapshot.Equipment.Add(name);
            }

            LoadedTable clusters = LoadTable(snapshot, slot, "cluster");
            snapshot.ClusterTablePresent |= clusters.Present;
            foreach (DbfRecord record in clusters.LiveRecords)
            {
                string name = FieldString(record, "NAME");
                if (name.Length > 0)
                {
                    snapshot.Clusters.Add(name);
                }
            }

            LoadedTable units = LoadTable(snapshot, slot, "units");
            snapshot.UnitTablePresent |= units.Present;
            foreach (DbfRecord record in units.LiveRecords)
            {
                string name = FieldString(record, "NAME");
                if (name.Length > 0)
                {
                    snapshot.Units.Add(name);
                    if (!snapshot.UnitProtocols.ContainsKey(name))
                    {
                        snapshot.UnitProtocols[name] = FieldString(record, "PROTOCOL");
                    }
                }
            }

            LoadedTable categories = LoadTable(snapshot, slot, "category");
            snapshot.CategoryTablePresent |= categories.Present;
            foreach (DbfRecord record in categories.LiveRecords)
            {
                string name = FieldString(record, "CATEGORY");
                if (name.Length > 0)
                {
                    snapshot.Categories.Add(name);
                }
            }

            LoadedTable parameters = LoadTable(snapshot, slot, "param");
            foreach (DbfRecord record in parameters.LiveRecords)
            {
                snapshot.Parameters.Add(new ParameterInfo
                {
                    Slot = slot,
                    TableFileName = parameters.ActualFileName,
                    Section = FieldString(record, "SECTION"),
                    Name = FieldString(record, "NAME"),
                    Data = FieldString(record, "DATA")
                });
            }

            LoadedTable pages = LoadTable(snapshot, slot, "pages");
            snapshot.Tables[slot.Name + "|pages"] = pages;
            foreach (DbfRecord record in pages.LiveRecords)
            {
                string name = FieldString(record, "NAME");
                if (name.Length > 0)
                {
                    snapshot.Pages.Add(name);
                    snapshot.PageRows.Add(new PageInfo { Slot = slot, Name = name });
                }
            }
        }

        private static void LoadAlarmRows(
            AuditSnapshot snapshot, ProjectSlot slot, string stem, string alarmType, string category, string[] candidateFields)
        {
            LoadedTable table = LoadTableFor(snapshot, slot, stem);
            if (table == null)
            {
                return;
            }

            foreach (DbfRecord record in table.LiveRecords)
            {
                Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string fieldName in candidateFields)
                {
                    if (!HasField(table, fieldName))
                    {
                        continue;
                    }

                    string value = FieldString(record, fieldName);
                    if (value.Length > 0)
                    {
                        fields[fieldName] = value;
                    }
                }

                snapshot.Alarms.Add(new AlarmRowInfo
                {
                    Slot = slot,
                    TableFileName = table.ActualFileName,
                    AlarmType = alarmType,
                    Category = category,
                    Index = record.Index,
                    Tag = FieldString(record, "TAG"),
                    Cluster = FieldString(record, "CLUSTER"),
                    CategoryValue = FieldString(record, "CATEGORY"),
                    Equip = FieldString(record, "EQUIP"),
                    ReferenceFields = fields
                });
            }
        }

        private static LoadedTable LoadTableFor(AuditSnapshot snapshot, ProjectSlot slot, string stem)
        {
            LoadedTable table;
            string key = slot.Name + "|" + stem;
            if (snapshot.Tables.TryGetValue(key, out table))
            {
                return table;
            }

            table = LoadTable(snapshot, slot, stem);
            snapshot.Tables[key] = table;
            return table;
        }

        private static LoadedTable LoadTable(AuditSnapshot snapshot, ProjectSlot slot, string stem)
        {
            string fileName = stem + ".DBF";
            string path = FindFileCaseInsensitive(slot.Directory, fileName);
            if (path == null)
            {
                return new LoadedTable
                {
                    Slot = slot,
                    ActualFileName = fileName,
                    Present = false,
                    LiveRecords = new List<DbfRecord>()
                };
            }

            string actual = Path.GetFileName(path);
            try
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(path);
                return new LoadedTable
                {
                    Slot = slot,
                    ActualFileName = actual,
                    Present = true,
                    Table = table,
                    LiveRecords = table.Records.Where(r => !r.IsDeleted).ToList()
                };
            }
            catch (DbfFormatException ex)
            {
                snapshot.Warnings.Add("table_unreadable: " + slot.Name + "/" + actual
                    + " could not be read (" + ex.Message + "); it was skipped.");
                return new LoadedTable
                {
                    Slot = slot,
                    ActualFileName = actual,
                    Present = true,
                    LiveRecords = new List<DbfRecord>()
                };
            }
        }

        private static bool HasField(LoadedTable table, string fieldName)
        {
            return table.Table != null && table.Table.FindField(fieldName) != null;
        }

        private void LoadSlotCicode(AuditSnapshot snapshot, ProjectSlot slot)
        {
            foreach (string path in ListCicodeFiles(slot.Directory))
            {
                string fileName = Path.GetFileName(path);
                string content;
                try
                {
                    content = DecodeCicodeBytes(File.ReadAllBytes(path));
                }
                catch (IOException ex)
                {
                    snapshot.Warnings.Add("cicode_unreadable: " + slot.Name + "/" + fileName
                        + " could not be read (" + ex.Message + "); it was skipped.");
                    continue;
                }
                catch (UnauthorizedAccessException ex)
                {
                    snapshot.Warnings.Add("cicode_unreadable: " + slot.Name + "/" + fileName
                        + " could not be read (" + ex.Message + "); it was skipped.");
                    continue;
                }

                CicodeScanResult result = CicodeReferenceScanner.Scan(fileName, content);
                snapshot.CicodeScans.Add(new CicodeFileScan { Slot = slot, Result = result });
                foreach (string declared in result.DeclaredNames)
                {
                    snapshot.GlobalDeclaredNames.Add(declared);
                }
            }
        }

        private static List<string> ParseGraphicsPagesFilter(
            IReadOnlyDictionary<string, object> arguments,
            string projectName,
            out bool includeGraphics)
        {
            bool explicitIncludeProvided = arguments != null
                && arguments.ContainsKey("include_graphics_pages")
                && arguments["include_graphics_pages"] != null;
            includeGraphics = TopologyToolArguments.GetBool(arguments, "include_graphics_pages", false);

            var pages = new List<string>();
            if (arguments == null || !arguments.ContainsKey("graphics_pages") || arguments["graphics_pages"] == null)
            {
                return pages;
            }

            IList<object> rawList = arguments["graphics_pages"] as IList<object>;
            if (rawList == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'graphics_pages' must be an array of non-empty page name strings.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'graphics_pages' must be an array of strings.", "graphics_pages"))
                        }
                    }));
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rawList.Count; i++)
            {
                string pageName = rawList[i] as string;
                if (string.IsNullOrWhiteSpace(pageName))
                {
                    throw TopologyToolArguments.Validation(
                        "Each entry in 'graphics_pages' must be a non-empty page name string.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Invalid empty or non-string entry in 'graphics_pages' at index " + i + ".", "graphics_pages[" + i + "]"))
                            }
                        }));
                }

                string trimmed = pageName.Trim();
                if (seen.Add(trimmed))
                {
                    pages.Add(trimmed);
                }
            }

            if (pages.Count > 0)
            {
                if (explicitIncludeProvided && !includeGraphics)
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'graphics_pages' cannot be combined with 'include_graphics_pages: false'.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Omit 'include_graphics_pages' or set it to true when specifying 'graphics_pages'.", "graphics_pages"))
                            }
                        }));
                }

                includeGraphics = true;
            }

            return pages;
        }

        private void LoadGraphicsExpressions(AuditSnapshot snapshot, List<string> graphicsPagesFilter)
        {
            IGraphicsBuilderBridge bridge = _context != null ? _context.GraphicsBuilder : null;
            if (bridge == null)
            {
                snapshot.Warnings.Add("graphics_pages_unavailable: include_graphics_pages was requested "
                    + "but no Graphics Builder bridge is configured; Graphics Pages were not scanned.");
                snapshot.GraphicsPagesScanned = 0;
                return;
            }

            HashSet<string> filterSet = null;
            HashSet<string> matchedRequested = null;
            if (graphicsPagesFilter != null && graphicsPagesFilter.Count > 0)
            {
                filterSet = new HashSet<string>(graphicsPagesFilter, StringComparer.OrdinalIgnoreCase);
                matchedRequested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            snapshot.GraphicsPagesScanned = 0;
            foreach (PageInfo page in snapshot.PageRows)
            {
                // Scope Graphics Builder page scanning to the audited Project's
                // own PAGES.DBF: opening inherited vendor/Include pages (such as
                // SA_Include / Tab_Style_Include templates) stalls COM on
                // ActiveX modals and emits false vendor-template findings.
                if (!ReferenceEquals(page.Slot, snapshot.Own))
                {
                    continue;
                }

                if (filterSet != null)
                {
                    if (!filterSet.Contains(page.Name))
                    {
                        continue;
                    }

                    matchedRequested.Add(page.Name);
                }

                snapshot.GraphicsPagesScanned++;
                IReadOnlyList<GraphicsPageObject> objects;
                try
                {
                    objects = bridge.EnumeratePageObjects(snapshot.Own.Name, page.Name)
                        ?? new List<GraphicsPageObject>();
                }
                catch (Exception ex)
                {
                    snapshot.Warnings.Add("graphics_page_scan_failed: page '" + page.Name + "' from project '"
                        + page.Slot.Name + "' could not be inspected (" + ex.Message + "); it was skipped.");
                    continue;
                }

                foreach (GraphicsPageObject obj in objects)
                {
                    if (obj == null)
                    {
                        continue;
                    }

                    foreach (KeyValuePair<string, string> expression in GraphicsObjectExpressions(obj))
                    {
                        if (string.IsNullOrWhiteSpace(expression.Value))
                        {
                            continue;
                        }

                        snapshot.GraphicsExpressions.Add(new GraphicsExpressionInfo
                        {
                            Slot = page.Slot,
                            PageName = page.Name,
                            AnimationNumber = obj.AnimationNumber,
                            Field = expression.Key,
                            Expression = expression.Value,
                            Location = page.Slot.Name + "/" + page.Name + " AN" + obj.AnimationNumber + " " + expression.Key
                        });
                    }
                }
            }

            if (graphicsPagesFilter != null && matchedRequested != null)
            {
                foreach (string requestedPage in graphicsPagesFilter)
                {
                    if (!matchedRequested.Contains(requestedPage))
                    {
                        snapshot.Warnings.Add("graphics_page_not_found: page '" + requestedPage
                            + "' was requested in graphics_pages but was not found in Project '"
                            + snapshot.Own.Name + "' PAGES.DBF.");
                    }
                }
            }
        }

        /// <summary>
        /// Every expression-bearing read-back field a bridge object can
        /// carry (text/display, animations, symbol set, touch, movement,
        /// scaling, rotation, slider, trend pens, access disable, alarm
        /// indicator, visibility). Genie substitution values are not
        /// exposed by the bridge DTO, so Genie objects contribute whatever
        /// expression fields are populated.
        /// </summary>
        private static List<KeyValuePair<string, string>> GraphicsObjectExpressions(GraphicsPageObject obj)
        {
            List<KeyValuePair<string, string>> expressions = new List<KeyValuePair<string, string>>();
            Action<string, string> add = delegate (string field, string value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    expressions.Add(new KeyValuePair<string, string>(field, value));
                }
            };
            Action<string, IEnumerable<string>> addMany = delegate (string field, IEnumerable<string> values)
            {
                if (values == null)
                {
                    return;
                }

                foreach (string value in values)
                {
                    add(field, value);
                }
            };

            add("text", obj.Text);
            add("visibility", obj.Visibility);
            if (obj.AlarmIndicator != null)
            {
                add("alarm_indicator.expr", obj.AlarmIndicator.Expr);
            }

            if (obj.DisplayValue != null)
            {
                addMany("display_value", obj.DisplayValue.Values);
            }

            if (obj.DisplayStates != null)
            {
                addMany("display_states", obj.DisplayStates.Expressions);
            }

            if (obj.FillColorAnimation != null)
            {
                addMany("fill_color_animation", obj.FillColorAnimation.Expressions);
            }

            if (obj.FillLevel != null)
            {
                add("fill_level", obj.FillLevel.Expression);
            }

            if (obj.SymbolSet != null)
            {
                addMany("symbol_set", obj.SymbolSet.Expressions);
            }

            if (obj.Touch != null)
            {
                add("touch.expression", obj.Touch.Expression);
            }

            if (obj.TouchActions != null)
            {
                if (obj.TouchActions.Down != null)
                {
                    add("touch.down.expression", obj.TouchActions.Down.Expression);
                }

                if (obj.TouchActions.Up != null)
                {
                    add("touch.up.expression", obj.TouchActions.Up.Expression);
                }

                if (obj.TouchActions.Repeat != null)
                {
                    add("touch.repeat.expression", obj.TouchActions.Repeat.Expression);
                }
            }

            AddAxis(expressions, "movement.horizontal", obj.Movement != null ? obj.Movement.Horizontal : null);
            AddAxis(expressions, "movement.vertical", obj.Movement != null ? obj.Movement.Vertical : null);
            AddAxis(expressions, "scaling.horizontal", obj.Scaling != null ? obj.Scaling.Horizontal : null);
            AddAxis(expressions, "scaling.vertical", obj.Scaling != null ? obj.Scaling.Vertical : null);
            AddAxis(expressions, "rotation", obj.Rotation);
            AddAxis(expressions, "slider.horizontal", obj.Slider != null ? obj.Slider.Horizontal : null);
            AddAxis(expressions, "slider.vertical", obj.Slider != null ? obj.Slider.Vertical : null);
            AddAxis(expressions, "slider.rotational", obj.Slider != null ? obj.Slider.Rotational : null);

            if (obj.Access != null && obj.Access.Disable != null)
            {
                add("access.disable.expression", obj.Access.Disable.Expression);
            }

            if (obj.Trend != null && obj.Trend.Pens != null)
            {
                for (int i = 0; i < obj.Trend.Pens.Count; i++)
                {
                    TrendPen pen = obj.Trend.Pens[i];
                    if (pen != null)
                    {
                        add("trend.pens[" + i + "]", pen.Expression);
                    }
                }
            }

            return expressions;
        }

        private static void AddAxis(List<KeyValuePair<string, string>> expressions, string field, TransformationAxisSpec axis)
        {
            if (axis != null && !string.IsNullOrWhiteSpace(axis.Expression))
            {
                expressions.Add(new KeyValuePair<string, string>(field, axis.Expression));
            }
        }

        // ------------------------------------------------------------------
        // Matching helpers
        // ------------------------------------------------------------------

        private static string CanonicalTag(AuditSnapshot snapshot, string requested)
        {
            string canonical;
            return TryResolveTag(snapshot, requested, out canonical) ? canonical : null;
        }

        private static bool TryResolveTag(AuditSnapshot snapshot, string identifier, out string canonical)
        {
            canonical = null;
            string normalized = CicodeReferenceScanner.Normalize(identifier);
            if (normalized.Length == 0)
            {
                return false;
            }

            string display;
            if (snapshot.TagDisplayByNormalized.TryGetValue(normalized, out display))
            {
                canonical = display;
                return true;
            }

            string last = CicodeReferenceScanner.LastSegment(normalized);
            if (!string.Equals(last, normalized, StringComparison.OrdinalIgnoreCase)
                && snapshot.TagDisplayByNormalized.TryGetValue(last, out display))
            {
                canonical = display;
                return true;
            }

            return false;
        }

        private static bool MatchesTarget(string identifier, TargetTag target)
        {
            string normalized = CicodeReferenceScanner.Normalize(identifier);
            string wanted = CicodeReferenceScanner.Normalize(target.Canonical ?? target.Requested);
            if (string.Equals(normalized, wanted, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Simple (unqualified) targets also match the last segment of
            // an equipment-qualified reference.
            if (wanted.IndexOfAny(new[] { '.', '\\' }) < 0)
            {
                return string.Equals(
                    CicodeReferenceScanner.LastSegment(normalized), wanted, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static bool MatchesPattern(string identifier, string pattern)
        {
            string normalized = CicodeReferenceScanner.Normalize(identifier);
            string last = CicodeReferenceScanner.LastSegment(normalized);
            if (pattern.IndexOf('*') >= 0 || pattern.IndexOf('?') >= 0)
            {
                return WildcardMatch(normalized, pattern) || WildcardMatch(last, pattern);
            }

            return normalized.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0
                || last.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool WildcardMatch(string value, string pattern)
        {
            // Anchored whole-value match with * (any run) and ? (one char).
            int v = 0;
            int p = 0;
            int star = -1;
            int starValue = 0;
            while (v < value.Length)
            {
                if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(value[v])))
                {
                    p++;
                    v++;
                }
                else if (p < pattern.Length && pattern[p] == '*')
                {
                    star = p;
                    starValue = v;
                    p++;
                }
                else if (star >= 0)
                {
                    p = star + 1;
                    starValue++;
                    v = starValue;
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

        private static bool IsDanglingCandidate(
            AuditSnapshot snapshot, CicodeFileScan scan, CicodeIdentifierOccurrence occurrence)
        {
            string normalized = CicodeReferenceScanner.Normalize(occurrence.Identifier);
            if (normalized.Length == 0)
            {
                return false;
            }

            string resolved;
            if (TryResolveTag(snapshot, normalized, out resolved))
            {
                return false;
            }

            HashSet<string> declared = scan != null ? snapshot.GlobalDeclaredNames : EmptyDeclared;
            string last = CicodeReferenceScanner.LastSegment(normalized);
            string first = CicodeReferenceScanner.FirstSegment(normalized);
            if (declared.Contains(normalized) || declared.Contains(last) || declared.Contains(first))
            {
                return false;
            }

            if (CicodeReferenceScanner.IsBuiltinOrKeyword(normalized))
            {
                return false;
            }

            if (occurrence.IsCall)
            {
                return false;
            }

            if (IsEquipmentReference(snapshot, normalized))
            {
                return false;
            }

            return true;
        }

        private static readonly HashSet<string> EmptyDeclared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static bool IsEquipmentReference(AuditSnapshot snapshot, string normalized)
        {
            if (snapshot.Equipment.Contains(normalized))
            {
                return true;
            }

            foreach (string equipment in snapshot.Equipment)
            {
                if (normalized.Length > equipment.Length
                    && normalized.StartsWith(equipment, StringComparison.OrdinalIgnoreCase)
                    && (normalized[equipment.Length] == '.' || normalized[equipment.Length] == '\\'))
                {
                    return true;
                }
            }

            return false;
        }

        private static int CategoryRank(string category)
        {
            int rank = Array.IndexOf(CategoryOrder, category);
            return rank < 0 ? CategoryOrder.Length : rank;
        }

        private static int RuleRank(string ruleId)
        {
            int rank = Array.IndexOf(RuleOrder, ruleId);
            return rank < 0 ? RuleOrder.Length : rank;
        }

        // ------------------------------------------------------------------
        // Arguments / project resolution / chain walk
        // ------------------------------------------------------------------

        private static string RequireProjectName(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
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

            return projectName;
        }

        private static List<string> ParseRequestedTags(IReadOnlyDictionary<string, object> arguments)
        {
            List<string> tags = new List<string>();
            object value;
            if (!arguments.TryGetValue("tags", out value) || value == null)
            {
                return tags;
            }

            string text = value as string;
            IEnumerable enumerable = text == null ? value as IEnumerable : null;
            if (enumerable == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'tags' must be an array of strings.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'tags' must be an array of strings.", "tags"))
                        }
                    }));
            }

            foreach (object item in enumerable)
            {
                string tag = item as string;
                if (tag == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'tags' must be an array of strings.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Every entry of 'tags' must be a string.", "tags"))
                            }
                        }));
                }

                string trimmed = tag.Trim();
                if (trimmed.Length > 0)
                {
                    tags.Add(trimmed);
                }
            }

            return tags;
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

        private sealed class RegistryLookup
        {
            public bool Present;
            public readonly Dictionary<string, string> Paths =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string> DisplayNames =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private static RegistryLookup LoadRegistry(string userRoot)
        {
            RegistryLookup registry = new RegistryLookup();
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
                    return registry;
                }

                registry.Present = true;
                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string name = FieldString(record, "NAME");
                    if (name.Length == 0 || registry.Paths.ContainsKey(name))
                    {
                        continue;
                    }

                    registry.Paths[name] = FieldString(record, "PATH");
                    registry.DisplayNames[name] = name;
                }
            }
            catch (DbfFormatException)
            {
                return new RegistryLookup();
            }

            return registry;
        }

        private string ResolveProjectDirectory(
            string name, RegistryLookup registry, string userRoot, out string displayName, out string reason)
        {
            displayName = name;
            reason = null;

            string registeredDisplay;
            if (registry.DisplayNames.TryGetValue(name, out registeredDisplay))
            {
                displayName = registeredDisplay;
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
                if (!registry.DisplayNames.ContainsKey(name))
                {
                    displayName = DirectoryLeafName(fromHost, name);
                }

                return fromHost;
            }

            string registryPath;
            if (registry.Paths.TryGetValue(name, out registryPath) && !string.IsNullOrWhiteSpace(registryPath))
            {
                string trimmed = registryPath.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (Directory.Exists(trimmed))
                {
                    return trimmed;
                }
            }

            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, name);
                if (Directory.Exists(candidate))
                {
                    if (!registry.DisplayNames.ContainsKey(name))
                    {
                        displayName = DirectoryLeafName(candidate, name);
                    }

                    return candidate;
                }

                string enumerated = FindDirectoryCaseInsensitive(userRoot, name);
                if (enumerated != null)
                {
                    if (!registry.DisplayNames.ContainsKey(name))
                    {
                        displayName = DirectoryLeafName(enumerated, name);
                    }

                    return enumerated;
                }
            }

            reason = registry.Present && !registry.Paths.ContainsKey(name)
                ? "not_registered_in_master"
                : registry.Paths.ContainsKey(name) ? "directory_missing" : "not_registered";
            return null;
        }

        private sealed class ChainWalkState
        {
            public RegistryLookup Registry;
            public string UserRoot;
            public List<ProjectSlot> Projects = new List<ProjectSlot>();
            public List<string> Warnings = new List<string>();
            public List<BrokenIncludeInfo> BrokenIncludes = new List<BrokenIncludeInfo>();
            public List<string> CircularPaths = new List<string>();
            public List<string> MissingIncludeTables = new List<string>();
            public HashSet<string> Visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> BrokenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> CircularKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> StackKeys = new List<string>();
            public List<string> StackDisplay = new List<string>();
        }

        private ChainWalkResult WalkChain(
            string projectName, string ownDirectory, string ownDisplay,
            RegistryLookup registry, string userRoot, bool includeChain)
        {
            ChainWalkState state = new ChainWalkState { Registry = registry, UserRoot = userRoot };
            ProjectSlot own = new ProjectSlot { Name = ownDisplay, Directory = ownDirectory, IsOwn = true };
            state.Projects.Add(own);
            state.Visited.Add(projectName.ToUpperInvariant());

            if (includeChain)
            {
                state.StackKeys.Add(projectName.ToUpperInvariant());
                state.StackDisplay.Add(ownDisplay);
                List<string> includes;
                string failure;
                if (TryLoadIncludes(ownDirectory, out includes, out failure))
                {
                    foreach (string includeName in includes)
                    {
                        EnterChainNode(state, includeName, ownDisplay);
                    }
                }
                else
                {
                    state.MissingIncludeTables.Add(ownDisplay);
                    state.Warnings.Add("include_chain_broken: Project '" + ownDisplay
                        + "' has no readable INCLUDE.DBF (" + failure + ").");
                }

                state.StackKeys.Clear();
                state.StackDisplay.Clear();
            }

            return new ChainWalkResult
            {
                Own = own,
                Projects = state.Projects,
                Warnings = state.Warnings,
                BrokenIncludes = state.BrokenIncludes,
                CircularPaths = state.CircularPaths,
                MissingIncludeTables = state.MissingIncludeTables
            };
        }

        private void EnterChainNode(ChainWalkState state, string nameAsWritten, string parentDisplay)
        {
            string trimmed = (nameAsWritten ?? string.Empty).Trim();
            string key = trimmed.ToUpperInvariant();
            if (trimmed.Length == 0)
            {
                return;
            }

            int stackIndex = state.StackKeys.IndexOf(key);
            if (stackIndex >= 0)
            {
                List<string> cycle = new List<string>();
                for (int i = stackIndex; i < state.StackDisplay.Count; i++)
                {
                    cycle.Add(state.StackDisplay[i]);
                }

                cycle.Add(trimmed);
                string cyclePath = string.Join(" -> ", cycle);
                if (state.CircularKeys.Add(cyclePath))
                {
                    state.CircularPaths.Add(cyclePath);
                }

                return;
            }

            if (state.Visited.Contains(key))
            {
                return;
            }

            string display;
            string reason;
            string directory = ResolveProjectDirectory(trimmed, state.Registry, state.UserRoot, out display, out reason);
            bool registered = !state.Registry.Present || state.Registry.Paths.ContainsKey(trimmed);
            if (directory == null)
            {
                state.Visited.Add(key);
                string brokenReason = !registered ? "not_registered_in_master" : (reason ?? "directory_missing");
                AddBrokenInclude(state, parentDisplay, trimmed, brokenReason);
                return;
            }

            if (!registered)
            {
                AddBrokenInclude(state, parentDisplay, trimmed, "not_registered_in_master");
            }

            ProjectSlot slot = new ProjectSlot { Name = display, Directory = directory, IsOwn = false };
            state.Projects.Add(slot);
            state.Visited.Add(key);

            List<string> includes;
            string failure;
            if (!TryLoadIncludes(directory, out includes, out failure))
            {
                state.MissingIncludeTables.Add(display);
                state.Warnings.Add("include_chain_broken: Project '" + display
                    + "' has no readable INCLUDE.DBF (" + failure + ").");
                return;
            }

            state.StackKeys.Add(key);
            state.StackDisplay.Add(display);
            foreach (string includeName in includes)
            {
                EnterChainNode(state, includeName, display);
            }

            state.StackKeys.RemoveAt(state.StackKeys.Count - 1);
            state.StackDisplay.RemoveAt(state.StackDisplay.Count - 1);
        }

        private static void AddBrokenInclude(ChainWalkState state, string parentDisplay, string entryName, string reason)
        {
            string key = (parentDisplay ?? string.Empty).ToUpperInvariant() + "|" + entryName.ToUpperInvariant();
            if (!state.BrokenKeys.Add(key))
            {
                return;
            }

            state.BrokenIncludes.Add(new BrokenIncludeInfo
            {
                ParentDisplay = parentDisplay,
                EntryName = entryName,
                Reason = reason
            });
            state.Warnings.Add("include_chain_broken: Include '" + entryName + "' referenced by '"
                + parentDisplay + "' could not be resolved (" + reason + ").");
        }

        private static bool TryLoadIncludes(string projectDirectory, out List<string> includeNames, out string failure)
        {
            includeNames = new List<string>();
            failure = null;
            string filePath = FindFileCaseInsensitive(projectDirectory, IncludeDbfFileName);
            if (filePath == null)
            {
                failure = "include_table_missing";
                return false;
            }

            try
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(filePath);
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

                    string name = FieldString(record, "NAME");
                    if (name.Length > 0)
                    {
                        includeNames.Add(name);
                    }
                }

                return true;
            }
            catch (DbfFormatException ex)
            {
                failure = "include_table_unreadable: " + ex.Message;
                return false;
            }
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
                if (string.Equals(
                    Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    name, StringComparison.OrdinalIgnoreCase))
                {
                    return directory;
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

        private static List<string> ListCicodeFiles(string projectDirectory)
        {
            List<string> files = new List<string>();
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return files;
            }

            foreach (string path in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetExtension(Path.GetFileName(path)), CicodeExtension, StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(path);
                }
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files;
        }

        private static string DecodeCicodeBytes(byte[] bytes)
        {
            int offset = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                offset = 3;
            }

            byte[] slice = bytes;
            if (offset > 0)
            {
                slice = new byte[bytes.Length - offset];
                Array.Copy(bytes, offset, slice, 0, slice.Length);
            }

            try
            {
                return StrictUtf8.GetString(slice);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(1252).GetString(slice);
            }
        }

        private static string FieldString(DbfRecord record, string fieldName)
        {
            object value;
            if (record == null || record.Values == null || !record.Values.TryGetValue(fieldName, out value) || value == null)
            {
                return string.Empty;
            }

            string text = value as string;
            if (text != null)
            {
                return text.Trim();
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        // ------------------------------------------------------------------
        // Internal model
        // ------------------------------------------------------------------

        private sealed class ProjectSlot
        {
            public string Name;
            public string Directory;
            public bool IsOwn;
        }

        private sealed class BrokenIncludeInfo
        {
            public string ParentDisplay;
            public string EntryName;
            public string Reason;
        }

        private sealed class ChainWalkResult
        {
            public ProjectSlot Own;
            public List<ProjectSlot> Projects;
            public List<string> Warnings;
            public List<BrokenIncludeInfo> BrokenIncludes;
            public List<string> CircularPaths;
            public List<string> MissingIncludeTables;
        }

        private sealed class LoadedTable
        {
            public ProjectSlot Slot;
            public string ActualFileName;
            public bool Present;
            public DbfTableFile Table;
            public List<DbfRecord> LiveRecords;
        }

        private sealed class VariableInfo
        {
            public ProjectSlot Slot;
            public string TableFileName;
            public int Index;
            public string Name;
            public string Type;
            public string Unit;
            public string Address;
            public string Cluster;
            public string Equip;
        }

        private sealed class AlarmRowInfo
        {
            public ProjectSlot Slot;
            public string TableFileName;
            public string AlarmType;
            public string Category;
            public int Index;
            public string Tag;
            public string Cluster;
            public string CategoryValue;
            public string Equip;
            public Dictionary<string, string> ReferenceFields;
        }

        private sealed class TrendInfo
        {
            public ProjectSlot Slot;
            public string TableFileName;
            public int Index;
            public string Name;
            public string Expr;
            public string Cluster;
            public string Equip;
            public Dictionary<string, string> ReferenceFields;
        }

        private sealed class EquipmentInfo
        {
            public ProjectSlot Slot;
            public string TableFileName;
            public int Index;
            public string Name;
        }

        private sealed class ParameterInfo
        {
            public ProjectSlot Slot;
            public string TableFileName;
            public string Section;
            public string Name;
            public string Data;
        }

        private sealed class PageInfo
        {
            public ProjectSlot Slot;
            public string Name;
        }

        private sealed class CicodeFileScan
        {
            public ProjectSlot Slot;
            public CicodeScanResult Result;
        }

        private sealed class GraphicsExpressionInfo
        {
            public ProjectSlot Slot;
            public string PageName;
            public int AnimationNumber;
            public string Field;
            public string Expression;
            public string Location;
        }

        private sealed class TargetTag
        {
            public string Requested;
            public string Canonical;
            public bool IsPatternExposed;
        }

        private sealed class ReferenceEntry
        {
            public string Category;
            public ProjectSlot Slot;
            public string Identifier;
            public string Location;
            public Dictionary<string, object> Extra;

            public Dictionary<string, object> ToDictionary()
            {
                Dictionary<string, object> entry = new Dictionary<string, object>
                {
                    { "category", Category },
                    { "source_project", Slot.Name },
                    { "location", Location },
                    { "symbol", Identifier }
                };
                if (Extra != null)
                {
                    foreach (KeyValuePair<string, object> pair in Extra)
                    {
                        entry[pair.Key] = pair.Value;
                    }
                }

                return entry;
            }
        }

        private sealed class AuditFinding
        {
            public string Severity;
            public string RuleId;
            public string Location;
            public string Symbol;
            public string Message;
            public string Remediation;

            public Dictionary<string, object> ToDictionary()
            {
                return new Dictionary<string, object>
                {
                    { "severity", Severity },
                    { "rule_id", RuleId },
                    { "location", Location },
                    { "symbol", Symbol },
                    { "message", Message },
                    { "remediation", Remediation }
                };
            }
        }

        private sealed class AuditSnapshot
        {
            public AuditSnapshot()
            {
                Slots = new List<ProjectSlot>();
                Warnings = new List<string>();
                Tables = new Dictionary<string, LoadedTable>(StringComparer.OrdinalIgnoreCase);
                Variables = new List<VariableInfo>();
                TagDisplayByNormalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Alarms = new List<AlarmRowInfo>();
                Trends = new List<TrendInfo>();
                TrendNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                EquipmentRows = new List<EquipmentInfo>();
                Equipment = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Clusters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Units = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                UnitProtocols = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Parameters = new List<ParameterInfo>();
                Pages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                PageRows = new List<PageInfo>();
                CicodeScans = new List<CicodeFileScan>();
                GlobalDeclaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                GraphicsExpressions = new List<GraphicsExpressionInfo>();
            }

            public ProjectSlot Own;
            public List<ProjectSlot> Slots;
            public ChainWalkResult Chain;
            public bool IncludeGraphicsPages;
            public List<string> Warnings;
            public Dictionary<string, LoadedTable> Tables;
            public List<VariableInfo> Variables;
            public Dictionary<string, string> TagDisplayByNormalized;
            public List<AlarmRowInfo> Alarms;
            public List<TrendInfo> Trends;
            public HashSet<string> TrendNames;
            public List<EquipmentInfo> EquipmentRows;
            public HashSet<string> Equipment;
            public HashSet<string> Clusters;
            public HashSet<string> Units;
            public Dictionary<string, string> UnitProtocols;
            public HashSet<string> Categories;
            public bool ClusterTablePresent;
            public bool UnitTablePresent;
            public bool CategoryTablePresent;
            public bool EquipmentTablePresent;
            public List<ParameterInfo> Parameters;
            public HashSet<string> Pages;
            public List<PageInfo> PageRows;
            public List<CicodeFileScan> CicodeScans;
            public HashSet<string> GlobalDeclaredNames;
            public List<GraphicsExpressionInfo> GraphicsExpressions;
            public int GraphicsPagesScanned;
        }
    }

}
