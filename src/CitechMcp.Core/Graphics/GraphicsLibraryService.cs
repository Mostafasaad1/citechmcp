using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Parameters;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Graphics read/lifecycle service behind the ticket #14 tools
    /// (<c>list_graphics_pages</c>, <c>list_graphics_library</c>,
    /// <c>inspect_genie</c>, <c>inspect_graphics_page</c>,
    /// <c>create_graphics_page</c>). Page/library listings are
    /// filesystem + <c>PAGES.DBF</c>/<c>SYMBOL.DBF</c> reads across the
    /// recursive <b>Include</b> chain (the chain walk mirrors the
    /// Variable Tag service: DFS pre-order, visited set, cycle/broken
    /// warnings instead of failures); <b>Genie</b> probing and page
    /// inspection/creation go through the <see cref="IGraphicsBuilderBridge"/>
    /// seam. Page identity follows ADR 0007/spec: the page <c>NAME</c>
    /// equals its <c>.ctg</c> file stem, matched case-insensitively,
    /// canonical (stored) casing returned.
    ///
    /// <c>create_graphics_page</c> deliberately does <b>not</b> take
    /// <b>Studio Lockout</b> by default: it is a Graphics Builder session
    /// operation, not a configuration-table write (Studio Lockout
    /// guards DBF writes only). It still enforces the System Project
    /// block, the per-Project write lock, the no-overwrite identity
    /// rule, and a <b>Snapshot Backup</b> of <c>PAGES.DBF</c> first.
    /// Ticket #59 (ADR-0022 scoped ADR-0018 amendment) adds the opt-in
    /// <c>set_as_startup:true</c> lane, which alone takes
    /// <b>Studio Lockout</b> + <b>Runtime Lockout</b> before Builder
    /// contact and then upserts the startup parameters into
    /// <c>param.dbf</c> under the same lock and operation id.
    ///
    /// Ticket #26 adds same-Project `copy_graphics_page` (COM-first
    /// `PageOpen`+`PageSaveAs`, ADR 0015 Lane B; Builder-mediated, so
    /// no Studio/Runtime Lockout like create), `overwrite:true` on
    /// create (backup of the page-owned pair + `PAGES.DBF`, then the
    /// existing create lane silently replaces), and
    /// `delete_graphics_page` as a coordinated Core fallback —
    /// `PageDelete` is live-dead (0x80020009 in 7/7 spike attempts) and
    /// is never called: close the active page if open, Snapshot
    /// Backup the pair + `PAGES.DBF`, remove only the pair, logically
    /// delete the PAGES row via the DBF engine, and rebuild/drop the
    /// stale `pages.NDX`/`pgdynobj.NDX` indexes. Delete is a Core
    /// file+DBF mutation, so unlike the Builder-mediated lanes it
    /// takes Studio Lockout and Runtime Lockout.
    /// </summary>
    public sealed class GraphicsLibraryService
    {
        private const int DefaultLimit = 500;
        private const int MaxLimit = 5000;
        private const int DefaultSearchLimit = 50;
        private const int MaxSearchLimit = 500;
        private const int PreviewSearchLimitCap = 5;
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string PagesDbfFileName = "PAGES.DBF";
        private const string SymbolDbfFileName = "SYMBOL.DBF";
        private const string PageFileExtension = ".ctg";

        private static readonly string[] LibraryExtensions = { ".ctt", ".ctl", ".ctm" };

        /// <summary>
        /// Property names that are standard <b>Genie</b> placement fields
        /// rather than author-defined substitution parameters. Evidence:
        /// live <c>LibraryObjectFirstPropertyEx</c> probing observed
        /// <c>Tag</c>, <c>Privilege</c>, <c>X</c>, <c>Y</c>, <c>Mode</c>,
        /// <c>ArrayAN</c>, <c>Row</c>, <c>RowOffset</c> (ADR 0007); the
        /// ticket also names <c>Width</c>/<c>Height</c> geometry fields.
        /// Marked, never dropped: scratch-page fidelity proof is
        /// deferred to the hardening ticket.
        /// </summary>
        private static readonly HashSet<string> LikelyStandardParameters =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Tag", "Privilege", "X", "Y", "Width", "Height", "Mode", "ArrayAN", "Row", "RowOffset"
            };

        private readonly ToolContext _context;

        public GraphicsLibraryService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // list_graphics_pages
        // ------------------------------------------------------------------

        /// <summary>
        /// Union of <c>*.ctg</c> files and live <c>PAGES.DBF</c> rows
        /// across the <b>Project</b> + <b>Include</b> chain, merged per
        /// source <b>Project</b> by case-insensitive page identity.
        /// Orphan files (no row) and missing files (row, no file) are
        /// flagged, not dropped; broken chain links warn.
        /// </summary>
        public ToolResult ListGraphicsPages(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            int limit;
            int offset;
            ParseLimitOffset(arguments, out limit, out offset);

            ChainResult chain = BuildChain(projectName);
            List<string> warnings = new List<string>(chain.Warnings);

            var entries = new List<PageEntry>();
            foreach (ChainProject project in chain.Projects)
            {
                Dictionary<string, string> files = ScanPageFiles(project.Directory); // stem -> file name
                LoadedPages pages;
                List<PagesRowInfo> rows = TryLoadPagesRows(project, warnings, out pages)
                    ? pages.Rows
                    : new List<PagesRowInfo>();

                var byKey = new Dictionary<string, PageEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, string> pair in files)
                {
                    var entry = new PageEntry
                    {
                        SourceProject = project.Name,
                        SearchOrder = project.SearchOrder,
                        FileStem = pair.Key.Length > 0 ? Path.GetFileNameWithoutExtension(pair.Value) : pair.Key,
                        FileName = pair.Value,
                        HasFile = true
                    };
                    byKey[entry.FileStem] = entry;
                }

                foreach (PagesRowInfo row in rows)
                {
                    PageEntry entry;
                    if (!byKey.TryGetValue(row.Name, out entry))
                    {
                        entry = new PageEntry
                        {
                            SourceProject = project.Name,
                            SearchOrder = project.SearchOrder
                        };
                        byKey[row.Name] = entry;
                    }

                    entry.RowName = row.Name;
                    entry.HasPagesRow = true;
                    entry.Template = row.Template;
                    entry.Title = row.Title;
                    entry.Alias = row.Alias;
                }

                entries.AddRange(byKey.Values);
            }

            // duplicate_in_chain: same identity (case-insensitively) in
            // more than one distinct chain Project.
            var projectsByName = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (PageEntry entry in entries)
            {
                HashSet<string> projects;
                if (!projectsByName.TryGetValue(entry.CanonicalName, out projects))
                {
                    projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    projectsByName[entry.CanonicalName] = projects;
                }

                projects.Add(entry.SourceProject);
            }

            entries.Sort(delegate (PageEntry left, PageEntry right)
            {
                int byProject = left.SearchOrder.CompareTo(right.SearchOrder);
                if (byProject != 0)
                {
                    return byProject;
                }

                int byName = string.Compare(left.CanonicalName, right.CanonicalName, StringComparison.OrdinalIgnoreCase);
                if (byName != 0)
                {
                    return byName;
                }

                return string.Compare(left.CanonicalName, right.CanonicalName, StringComparison.Ordinal);
            });

            int totalCount = entries.Count;
            List<PageEntry> page = entries.Skip(offset).Take(limit).ToList();

            var pageList = new List<object>();
            foreach (PageEntry entry in page)
            {
                HashSet<string> projects;
                bool duplicate = projectsByName.TryGetValue(entry.CanonicalName, out projects)
                    && projects.Count > 1;
                pageList.Add(entry.ToDictionary(duplicate));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "pages", pageList },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, warnings);
        }

        // ------------------------------------------------------------------
        // list_graphics_library
        // ------------------------------------------------------------------

        /// <summary>
        /// Graphics library across the <b>Include</b> chain with
        /// <c>source_project</c> annotation, from the filesystem and
        /// <c>SYMBOL.DBF</c> only (Builder is never attached):
        /// <c>*.ctt</c> files are <c>template</c> style libraries,
        /// <c>*.ctl</c> files are <c>genie_library</c>,
        /// <c>*.ctm</c> files are <c>super_genie_library</c>, and live
        /// <c>SYMBOL.DBF</c> rows are <c>symbol</c> entries carrying
        /// their stored type/project/library/symbol_name fields.
        /// </summary>
        public ToolResult ListGraphicsLibrary(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            int limit;
            int offset;
            ParseLimitOffset(arguments, out limit, out offset);

            ChainResult chain = BuildChain(projectName);
            List<string> warnings = new List<string>(chain.Warnings);

            var entries = new List<LibraryEntry>();
            foreach (ChainProject project in chain.Projects)
            {
                foreach (string extension in LibraryExtensions)
                {
                    string kind = extension == ".ctt"
                        ? "template"
                        : extension == ".ctl" ? "genie_library" : "super_genie_library";
                    foreach (string fileName in ScanLibraryFiles(project.Directory, extension))
                    {
                        entries.Add(new LibraryEntry
                        {
                            Kind = kind,
                            Name = Path.GetFileNameWithoutExtension(fileName),
                            SourceProject = project.Name,
                            SearchOrder = project.SearchOrder,
                            FileName = fileName
                        });
                    }
                }

                LoadedSymbolTable symbols;
                if (TryLoadSymbolRows(project, warnings, out symbols))
                {
                    foreach (SymbolRowInfo row in symbols.Rows)
                    {
                        entries.Add(new LibraryEntry
                        {
                            Kind = "symbol",
                            Name = row.SymbolName,
                            SourceProject = project.Name,
                            SearchOrder = project.SearchOrder,
                            SymbolType = row.Type,
                            SymbolProject = row.Project,
                            SymbolLibrary = row.Library,
                            SymbolName = row.SymbolName
                        });
                    }
                }
            }

            entries.Sort(delegate (LibraryEntry left, LibraryEntry right)
            {
                int byProject = left.SearchOrder.CompareTo(right.SearchOrder);
                if (byProject != 0)
                {
                    return byProject;
                }

                int byKind = KindRank(left.Kind).CompareTo(KindRank(right.Kind));
                if (byKind != 0)
                {
                    return byKind;
                }

                int byName = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
                if (byName != 0)
                {
                    return byName;
                }

                return string.Compare(left.Name, right.Name, StringComparison.Ordinal);
            });

            int totalCount = entries.Count;
            List<LibraryEntry> page = entries.Skip(offset).Take(limit).ToList();

            var entryList = new List<object>();
            var kindCounts = new Dictionary<string, object>
            {
                { "template", 0 }, { "genie_library", 0 }, { "super_genie_library", 0 }, { "symbol", 0 }
            };
            foreach (LibraryEntry entry in entries)
            {
                kindCounts[entry.Kind] = (int)kindCounts[entry.Kind] + 1;
            }

            foreach (LibraryEntry entry in page)
            {
                entryList.Add(entry.ToDictionary());
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "entries", entryList },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "kind_counts", kindCounts },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, warnings);
        }

        private static int KindRank(string kind)
        {
            switch (kind)
            {
                case "template": return 0;
                case "genie_library": return 1;
                case "super_genie_library": return 2;
                default: return 3;
            }
        }

        // ------------------------------------------------------------------
        // search_graphics_library (ticket #39, ADR-0019 + Spike B)
        // ------------------------------------------------------------------

        /// <summary>
        /// Cached keyword search over every live <b>Symbol</b>,
        /// <b>Super Genie</b>, and <b>Template</b> in the recursive
        /// <b>Include</b> chain (own <b>Project</b> first, DFS order),
        /// sourced offline from the <c>.ctt</c>/<c>.ctl</c>/<c>.ctm</c>
        /// binary directories (<see cref="CitectLibraryDirectoryReader"/>)
        /// plus any live <c>SYMBOL.DBF</c> rows deduplicated against
        /// <c>.ctl</c> entries by
        /// <c>(source_project, library, symbol_name)</c>. Metadata-only
        /// by default: zero Graphics Builder COM contact. The catalog
        /// is cached on the tool context per
        /// <c>(project_name, include_chain_fingerprint)</c> (see
        /// <see cref="GraphicsLibraryCatalogCache"/>), stat-validated
        /// on every call so <c>INCLUDE.DBF</c>/<c>SYMBOL.DBF</c>/library
        /// changes invalidate automatically.
        ///
        /// <c>kind: "genie"</c> is the superset convenience filter
        /// matching <c>super_genie ∪ symbol</c> (stock property-bearing
        /// objects live in <c>.ctm</c>; a custom property-bearing
        /// <c>.ctl</c> Genie is indistinguishable offline), while each
        /// entry's own <c>kind</c> always carries its extension truth.
        /// <c>include_preview: true</c> caps the limit at
        /// <see cref="PreviewSearchLimitCap"/> (explicit larger limits
        /// fail <c>validation_failed</c>; an omitted limit defaults to
        /// the cap) and marks entries <c>preview: null</c> — no preview
        /// bytes are captured by this metadata search.
        /// </summary>
        public ToolResult SearchGraphicsLibrary(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);

            string query = TopologyToolArguments.OptionalString(arguments, "query");
            if (string.IsNullOrWhiteSpace(query))
            {
                query = null;
            }

            string kind = TopologyToolArguments.OptionalString(arguments, "kind");
            if (string.IsNullOrWhiteSpace(kind))
            {
                kind = null;
            }
            else
            {
                kind = kind.Trim().ToLowerInvariant();
                if (kind != "symbol" && kind != "genie" && kind != "super_genie" && kind != "template")
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'kind' must be one of 'symbol', 'genie', 'super_genie', 'template', or omitted for all kinds.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "kind", kind },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Argument 'kind' must be one of 'symbol', 'genie', 'super_genie', 'template', or omitted for all kinds.", "kind"))
                            }
                        }));
                }
            }

            string library = TopologyToolArguments.OptionalString(arguments, "library");
            if (string.IsNullOrWhiteSpace(library))
            {
                library = null;
            }
            else
            {
                library = library.Trim();
                if (!CitectHostEnvironment.IsSinglePathSegment(library))
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'library' must be a single library name or stem without path separators.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "library", library },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Argument 'library' must be a single library name or stem without path separators.", "library"))
                            }
                        }));
                }

                library = LibraryStemOf(library);
                if (library.Length == 0)
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'library' must name a library file stem.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Argument 'library' must name a library file stem.", "library"))
                            }
                        }));
                }
            }

            bool includePreview = TopologyToolArguments.GetBool(arguments, "include_preview", false);
            object limitValue;
            bool hasExplicitLimit = arguments.TryGetValue("limit", out limitValue) && limitValue != null;
            int limit = TopologyToolArguments.GetInt(arguments, "limit", includePreview ? PreviewSearchLimitCap : DefaultSearchLimit);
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

            if (includePreview && hasExplicitLimit && limit > PreviewSearchLimitCap)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'limit' must be at most " + PreviewSearchLimitCap + " when 'include_preview' is true.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "include_preview", true },
                        { "limit", limit },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'limit' must be at most " + PreviewSearchLimitCap + " when 'include_preview' is true.", "limit"))
                        }
                    }));
            }

            if (!includePreview && limit > MaxSearchLimit)
            {
                limit = MaxSearchLimit;
            }

            ChainResult chain = BuildChain(projectName);
            List<string> warnings = new List<string>(chain.Warnings);

            bool cached;
            GraphicsLibraryCatalog catalog = GetOrBuildCatalog(chain, out cached);

            if (catalog.Warnings != null)
            {
                warnings.AddRange(catalog.Warnings);
            }

            if (includePreview)
            {
                warnings.Add("include_preview_not_captured: Preview capture is not available for catalogued library entries; "
                    + "entries are metadata-only (preview: null). Use inspect_genie for substitution fields of a returned match.");
            }

            string[] tokens = query == null
                ? new string[0]
                : query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

            List<GraphicsCatalogEntry> filtered = catalog.Entries
                .Where(entry => MatchesQuery(entry, tokens)
                    && MatchesKind(entry, kind)
                    && (library == null || string.Equals(entry.Library, library, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            var kindCounts = new Dictionary<string, object>
            {
                { "symbol", 0 }, { "super_genie", 0 }, { "template", 0 }
            };
            foreach (GraphicsCatalogEntry entry in filtered)
            {
                if (kindCounts.ContainsKey(entry.Kind))
                {
                    kindCounts[entry.Kind] = (int)kindCounts[entry.Kind] + 1;
                }
            }

            int totalCount = filtered.Count;
            List<GraphicsCatalogEntry> page = filtered.Skip(offset).Take(limit).ToList();
            var entryList = new List<object>();
            foreach (GraphicsCatalogEntry entry in page)
            {
                entryList.Add(entry.ToDictionary(includePreview));
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "query", query },
                { "kind", kind },
                { "library", library },
                { "include_preview", includePreview },
                { "cached", cached },
                { "entries", entryList },
                { "total_count", totalCount },
                { "truncated", offset + page.Count < totalCount },
                { "limit", limit },
                { "offset", offset },
                { "kind_counts", kindCounts },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, warnings);
        }

        /// <summary>
        /// The cached V3 graphics library catalog for a <b>Project</b>
        /// (ticket #45): the same stat-validated
        /// <see cref="GraphicsLibraryCatalogCache"/> snapshot
        /// <c>search_graphics_library</c> uses, exposed so Symbol Set
        /// authoring can pre-validate every
        /// <c>{library_name, symbol_name}</c> frame offline against the
        /// active <b>Include</b> chain before any Graphics Builder
        /// contact. Never attaches Builder.
        /// </summary>
        public GraphicsLibraryCatalog GetLibraryCatalog(string projectName)
        {
            ValidateSingleSegmentProjectName(projectName);
            ChainResult chain = BuildChain(projectName);
            bool cached;
            return GetOrBuildCatalog(chain, out cached);
        }

        private GraphicsLibraryCatalog GetOrBuildCatalog(ChainResult chain, out bool cached)
        {
            string fingerprint = CatalogFingerprint(chain);
            GraphicsLibraryCatalogCache cache = _context != null ? _context.GraphicsLibraryCatalogCache : null;
            string cacheKey = GraphicsLibraryCatalogCache.KeyFor(chain.Own.Name, fingerprint);
            GraphicsLibraryCatalog catalog = cache != null ? cache.TryGet(cacheKey) : null;
            cached = catalog != null;
            if (catalog == null)
            {
                catalog = BuildCatalog(chain, fingerprint);
                if (cache != null && !catalog.HasReadFailures)
                {
                    cache.Put(cacheKey, catalog);
                }
            }

            return catalog;
        }

        private static bool MatchesQuery(GraphicsCatalogEntry entry, string[] tokens)
        {
            foreach (string token in tokens)
            {
                if (!ContainsIgnoreCase(entry.Name, token)
                    && !ContainsIgnoreCase(entry.Library, token)
                    && !ContainsIgnoreCase(entry.SourceProject, token))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool ContainsIgnoreCase(string value, string token)
        {
            return value != null && token != null
                && value.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool MatchesKind(GraphicsCatalogEntry entry, string kind)
        {
            if (kind == null)
            {
                return true;
            }

            // Spike B lock: "genie" is the super_genie ∪ symbol superset.
            if (string.Equals(kind, "genie", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(entry.Kind, "super_genie", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Kind, "symbol", StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(entry.Kind, kind, StringComparison.OrdinalIgnoreCase);
        }

        private static string LibraryStemOf(string library)
        {
            string name = (library ?? string.Empty).Trim();
            foreach (string extension in LibraryExtensions)
            {
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return name.Substring(0, name.Length - extension.Length);
                }
            }

            return name;
        }

        private static string CatalogFingerprint(ChainResult chain)
        {
            var parts = new List<string>();
            foreach (ChainProject project in chain.Projects)
            {
                string includePath = FindFileCaseInsensitive(project.Directory, IncludeDbfFileName);
                string symbolPath = FindFileCaseInsensitive(project.Directory, SymbolDbfFileName);
                var libraryStamps = new List<string>();
                foreach (string extension in LibraryExtensions)
                {
                    foreach (string fileName in ScanLibraryFiles(project.Directory, extension))
                    {
                        libraryStamps.Add(fileName + "|" + FileStamp(Path.Combine(project.Directory, fileName)));
                    }
                }

                libraryStamps.Sort(StringComparer.OrdinalIgnoreCase);
                parts.Add(project.Name + "|" + (project.Directory ?? string.Empty)
                    + "|" + FileStamp(includePath)
                    + "|" + FileStamp(symbolPath)
                    + "|" + string.Join(",", libraryStamps));
            }

            return string.Join(";", parts);
        }

        private GraphicsLibraryCatalog BuildCatalog(ChainResult chain, string fingerprint)
        {
            var warnings = new List<string>();
            var entries = new List<GraphicsCatalogEntry>();
            bool hasReadFailures = false;
            foreach (ChainProject project in chain.Projects)
            {
                var symbolKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string extension in LibraryExtensions)
                {
                    string kind = extension == ".ctt"
                        ? "template"
                        : extension == ".ctl" ? "symbol" : "super_genie";
                    foreach (string fileName in ScanLibraryFiles(project.Directory, extension))
                    {
                        string stem = Path.GetFileNameWithoutExtension(fileName);
                        string filePath = Path.Combine(project.Directory, fileName);
                        IReadOnlyList<CitectLibraryDirectoryEntry> directoryEntries;
                        string readError;
                        if (!CitectLibraryDirectoryReader.TryReadDirectoryEntries(filePath, out directoryEntries, out readError))
                        {
                            hasReadFailures = true;
                            warnings.Add("library_read_failed: could not read library file '" + fileName
                                + "' in Project '" + project.Name + "': " + readError
                                + " The catalog snapshot is degraded and will not be cached; retry after the file is unlocked.");
                            continue;
                        }

                        foreach (CitectLibraryDirectoryEntry directoryEntry in directoryEntries)
                        {
                            entries.Add(new GraphicsCatalogEntry
                            {
                                Kind = kind,
                                Name = directoryEntry.Name,
                                Library = stem,
                                LibraryFile = fileName,
                                SourceProject = project.Name,
                                SearchOrder = project.SearchOrder
                            });
                            if (kind == "symbol")
                            {
                                symbolKeys.Add(SymbolDedupeKey(project.Name, stem, directoryEntry.Name));
                            }
                        }
                    }
                }

                LoadedSymbolTable symbols;
                if (TryLoadSymbolRows(project, warnings, out symbols))
                {
                    foreach (SymbolRowInfo row in symbols.Rows)
                    {
                        string libraryStem = LibraryStemOf(row.Library);
                        string key = SymbolDedupeKey(project.Name, libraryStem, row.SymbolName);
                        if (symbolKeys.Contains(key))
                        {
                            continue;
                        }

                        symbolKeys.Add(key);
                        entries.Add(new GraphicsCatalogEntry
                        {
                            Kind = "symbol",
                            Name = row.SymbolName,
                            Library = libraryStem,
                            LibraryFile = FindLibraryFileForStem(project, libraryStem),
                            SourceProject = project.Name,
                            SearchOrder = project.SearchOrder,
                            FromSymbolDbf = true,
                            SymbolType = row.Type,
                            SymbolProject = row.Project,
                            SymbolName = row.SymbolName
                        });
                    }
                }
            }

            return new GraphicsLibraryCatalog
            {
                ProjectName = chain.Own.Name,
                Fingerprint = fingerprint,
                Entries = entries,
                ChainProjects = chain.Projects.Select(p => p.Name).ToList(),
                Warnings = warnings,
                HasReadFailures = hasReadFailures
            };
        }

        private static string SymbolDedupeKey(string sourceProject, string library, string symbolName)
        {
            return (sourceProject ?? string.Empty) + "|" + (library ?? string.Empty) + "|" + (symbolName ?? string.Empty);
        }

        private static string FindLibraryFileForStem(ChainProject project, string libraryStem)
        {
            if (string.IsNullOrWhiteSpace(libraryStem))
            {
                return null;
            }

            foreach (string extension in new[] { ".ctl", ".ctm", ".ctt" })
            {
                foreach (string fileName in ScanLibraryFiles(project.Directory, extension))
                {
                    if (string.Equals(Path.GetFileNameWithoutExtension(fileName), libraryStem.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return fileName;
                    }
                }
            }

            return null;
        }

        // ------------------------------------------------------------------
        // inspect_genie
        // ------------------------------------------------------------------

        /// <summary>
        /// Probes a <b>Genie</b>'s substitution parameters through the
        /// bridge (<c>LibraryObjectFirstPropertyEx</c> route, ADR 0007 —
        /// read-only, nothing persisted) behind the memory-only cache on
        /// the tool context. The cache key is
        /// <c>(project, genie, library argument)</c>; entries validate
        /// against the resolved <c>(source project + library + genie)</c>,
        /// the source library file stamp (size + mtime), and an
        /// <b>Include</b>-chain fingerprint, and the result reports
        /// <c>cached</c>. Likely-standard placement fields are marked
        /// (<c>is_likely_standard</c>), never dropped.
        /// </summary>
        public ToolResult InspectGenie(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string genieName = TopologyToolArguments.RequireString(arguments, "genie_name");
            string libraryName = TopologyToolArguments.OptionalString(arguments, "library_name");
            if (string.IsNullOrWhiteSpace(libraryName))
            {
                libraryName = null;
            }
            else if (!CitectHostEnvironment.IsSinglePathSegment(libraryName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'library_name' must be a single library name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "library_name", libraryName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'library_name' must be a single library name without path separators.", "library_name"))
                        }
                    }));
            }

            if (libraryName != null)
            {
                foreach (string extension in new[] { ".ctl", ".ctm", ".ctt" })
                {
                    if (libraryName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    {
                        libraryName = libraryName.Substring(0, libraryName.Length - extension.Length);
                        break;
                    }
                }
            }

            IGraphicsBuilderBridge bridge = RequireBridge();
            ChainResult chain = BuildChain(projectName);
            string fingerprint = ChainFingerprint(chain);
            GenieSchemaCache cache = _context.GraphicsGenieCache;
            string cacheKey = chain.Own.Name + "|" + genieName + "|" + (libraryName ?? string.Empty);

            GenieSchema schema = null;
            bool cached = false;
            GenieSchemaCacheEntry entry = cache != null ? cache.TryGet(cacheKey) : null;
            if (entry != null && entry.Schema != null
                && string.Equals(entry.ChainFingerprint, fingerprint, StringComparison.Ordinal)
                && string.Equals(entry.ResolvedKey, ResolvedKeyOf(entry.Schema, genieName), StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    entry.SourceStamp,
                    SourceStampFor(chain, entry.Schema.SourceProject, entry.Schema.LibraryName),
                    StringComparison.Ordinal))
            {
                schema = entry.Schema;
                cached = true;
            }

            if (schema == null)
            {
                schema = bridge.ProbeGenieSchema(chain.Own.Name, genieName, libraryName);
                if (schema == null)
                {
                    var notFoundDetails = new Dictionary<string, object>
                    {
                        { "project_name", chain.Own.Name },
                        { "genie_name", genieName }
                    };
                    if (libraryName != null)
                    {
                        notFoundDetails["library_name"] = libraryName;
                    }

                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Genie '" + genieName + "' was not found in Project '" + chain.Own.Name + "' or its Include chain"
                            + (libraryName != null ? " library '" + libraryName + "'" : string.Empty) + ".",
                        notFoundDetails);
                }

                if (cache != null)
                {
                    cache.Put(cacheKey, new GenieSchemaCacheEntry
                    {
                        Schema = schema,
                        ResolvedKey = ResolvedKeyOf(schema, genieName),
                        SourceStamp = SourceStampFor(chain, schema.SourceProject, schema.LibraryName),
                        ChainFingerprint = fingerprint
                    });
                }
            }

            List<GenieParameter> parameters = EffectiveParameters(schema);
            var parameterList = new List<object>();
            var substitutionNames = new List<object>();
            foreach (GenieParameter parameter in parameters)
            {
                bool standard = parameter.Name != null
                    && LikelyStandardParameters.Contains(parameter.Name.Trim());
                parameterList.Add(new Dictionary<string, object>
                {
                    { "name", parameter.Name },
                    { "default_value", parameter.DefaultValue },
                    { "is_likely_standard", standard }
                });
                if (!standard)
                {
                    substitutionNames.Add(parameter.Name);
                }
            }

            string resolvedLibrary = schema.LibraryName ?? libraryName;
            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "genie_name", string.IsNullOrEmpty(schema.GenieName) ? genieName : schema.GenieName },
                { "library", resolvedLibrary },
                { "library_name", resolvedLibrary },
                { "source_project", schema.SourceProject },
                { "kind", KindOfResolvedLibrary(chain, schema) },
                { "parameters", parameterList },
                { "substitution_parameters", substitutionNames },
                { "parameter_count", parameterList.Count },
                { "cached", cached }
            };
            return ToolResult.Success(data, chain.Warnings);
        }

        private static List<GenieParameter> EffectiveParameters(GenieSchema schema)
        {
            var parameters = new List<GenieParameter>();
            if (schema.Parameters != null && schema.Parameters.Count > 0)
            {
                foreach (GenieParameter parameter in schema.Parameters)
                {
                    if (parameter != null && !string.IsNullOrEmpty(parameter.Name))
                    {
                        parameters.Add(parameter);
                    }
                }

                if (parameters.Count > 0)
                {
                    return parameters;
                }
            }

            if (schema.SubstitutionParameters != null)
            {
                foreach (string name in schema.SubstitutionParameters)
                {
                    if (!string.IsNullOrEmpty(name))
                    {
                        parameters.Add(new GenieParameter { Name = name, DefaultValue = null });
                    }
                }
            }

            return parameters;
        }

        private static string ResolvedKeyOf(GenieSchema schema, string genieName)
        {
            string source = schema != null ? schema.SourceProject : null;
            string library = schema != null ? schema.LibraryName : null;
            string genie = schema != null && !string.IsNullOrEmpty(schema.GenieName) ? schema.GenieName : genieName;
            return (source ?? string.Empty) + "|" + (library ?? string.Empty) + "|" + (genie ?? string.Empty);
        }

        private static string KindOfResolvedLibrary(ChainResult chain, GenieSchema schema)
        {
            string fileName = FindLibraryFileName(chain, schema.SourceProject, schema.LibraryName);
            if (fileName != null && fileName.EndsWith(".ctm", StringComparison.OrdinalIgnoreCase))
            {
                return "super_genie";
            }

            return "genie";
        }

        // ------------------------------------------------------------------
        // inspect_graphics_page
        // ------------------------------------------------------------------

        /// <summary>
        /// Inspects one <b>Graphics Page</b>: the page must exist (live
        /// PAGES row or <c>.ctg</c> file, resolved own-Project-first
        /// across the chain) before Builder is attached. Returns the
        /// page identity block plus every object with its <b>AN</b>,
        /// class/type, and the class-gated rich read-back the bridge
        /// DTO carries (ticket #27, ADR 0015 Lane C: geometry, colours,
        /// visibility/alarm, Text-family + display value, Button,
        /// touch/access, Genie library identity). Rich fields are
        /// additive and emitted only when present/read successfully;
        /// the <c>an</c>/<c>animation_number</c>/<c>object_type</c>/
        /// <c>class</c> fields are unchanged. Mismatch/modal failures
        /// and RPC session-loss failures propagate from the bridge.
        /// </summary>
        public ToolResult InspectGraphicsPage(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string pageName = TopologyToolArguments.RequireString(arguments, "page_name");
            ValidatePageName(projectName, pageName);

            ChainResult chain = BuildChain(projectName);
            List<string> warnings = new List<string>(chain.Warnings);
            PageIdentity identity = FindPageIdentity(chain, pageName, warnings);
            if (identity == null)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Graphics Page '" + pageName + "' was not found (no live PAGES row or .ctg file) in Project '" + chain.Own.Name + "' or its Include chain.",
                    new Dictionary<string, object>
                    {
                        { "project_name", chain.Own.Name },
                        { "page_name", pageName },
                        { "reason", "page_not_found" }
                    });
            }

            IGraphicsBuilderBridge bridge = RequireBridge();
            bridge.AttachOrLaunch(chain.Own.Name);
            IReadOnlyList<GraphicsPageObject> objects =
                bridge.EnumeratePageObjects(chain.Own.Name, identity.Name) ?? new List<GraphicsPageObject>();

            // Ticket #54 (ADR-0021 §9): compact additive page_appearance
            // when the bridge can read it; null (unavailable) omits the key
            // so V1–V3.1 shapes stay byte-identical.
            Dictionary<string, object> pageAppearance = null;
            PageAppearanceInfo appearanceInfo = bridge.ReadPageAppearance(chain.Own.Name, identity.Name);
            if (appearanceInfo != null)
            {
                pageAppearance = PageAppearanceWire.ToDictionary(appearanceInfo);
            }

            var objectList = new List<object>();
            foreach (GraphicsPageObject obj in objects)
            {
                var entry = new Dictionary<string, object>
                {
                    { "an", obj.AnimationNumber },
                    { "animation_number", obj.AnimationNumber },
                    { "object_type", obj.ObjectType },
                    { "class", obj.ObjectType }
                };

                if (obj.X.HasValue) entry["x"] = obj.X.Value;
                if (obj.Y.HasValue) entry["y"] = obj.Y.Value;
                if (obj.Width.HasValue) entry["width"] = obj.Width.Value;
                if (obj.Height.HasValue) entry["height"] = obj.Height.Value;
                // Legacy palette ints are emitted only for real palette
                // indices; the -1 "TrueColor, no palette equivalent"
                // sentinel (ADR-0020 §2) is never surfaced as a colour —
                // the structured hex fields below carry the TrueColor.
                if (obj.FillColor.HasValue && IsPaletteIndex(obj.FillColor.Value)) entry["fill_color"] = obj.FillColor.Value;
                if (obj.LineColor.HasValue && IsPaletteIndex(obj.LineColor.Value)) entry["line_color"] = obj.LineColor.Value;
                if (obj.FillOnColorEx.HasValue) entry["fill_on_color_ex"] = obj.FillOnColorEx.Value;
                if (obj.FillOffColorEx.HasValue) entry["fill_off_color_ex"] = obj.FillOffColorEx.Value;
                if (obj.LineOnColorEx.HasValue) entry["line_on_color_ex"] = obj.LineOnColorEx.Value;
                if (obj.LineOffColorEx.HasValue) entry["line_off_color_ex"] = obj.LineOffColorEx.Value;
                AddStaticColorHex(entry, "fill", obj.FillColorValue);
                AddStaticColorHex(entry, "line", obj.LineColorValue);
                if (obj.Visibility != null) entry["visibility"] = obj.Visibility;
                if (obj.AlarmIndicator != null) entry["alarm_indicator"] = AlarmIndicatorToDictionary(obj.AlarmIndicator);
                if (obj.Text != null) entry["text"] = obj.Text;
                if (obj.TextColor.HasValue && IsPaletteIndex(obj.TextColor.Value)) entry["text_color"] = obj.TextColor.Value;
                AddStaticColorHex(entry, "text", obj.TextColorValue);
                if (obj.TextFont != null) entry["text_font"] = obj.TextFont;
                if (obj.TextFontSize.HasValue) entry["text_font_size"] = obj.TextFontSize.Value;
                if (obj.TextOnColorEx.HasValue) entry["text_on_color_ex"] = obj.TextOnColorEx.Value;
                if (obj.TextOffColorEx.HasValue) entry["text_off_color_ex"] = obj.TextOffColorEx.Value;
                if (obj.DisplayValue != null) entry["display_value"] = DisplayValueToDictionary(obj.DisplayValue);
                // Ticket #52 compact visual read-back: non-default fields
                // only (text_style 0 / text_align left / line_width 1 /
                // line_style solid / corner_radius 0 / gradient off /
                // effect_3d none / ellipse normal with 0/0 angles are all
                // omitted) so un-styled objects stay compact.
                AddVisualDesignEntries(entry, obj);
                // Ticket #46 gated animation read-back: emitted only when
                // the bridge populated the DTO (un-animated objects stay
                // compact); fill_level/display_states are additionally
                // class-gated here so an incompatible DTO never leaks.
                if (obj.FillColorAnimation != null)
                {
                    entry["fill_color_animation"] = FillAndDisplayAnimationWire.FillColorAnimationToDictionary(obj.FillColorAnimation);
                }

                if (obj.FillLevel != null
                    && GraphicsAnimationCompatibility.IsCompatible(obj.ObjectType, GraphicsAnimationCompatibility.CategoryFillLevel))
                {
                    entry["fill_level"] = FillAndDisplayAnimationWire.FillLevelToDictionary(obj.FillLevel);
                }

                if (obj.DisplayStates != null
                    && string.Equals(
                        GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType),
                        GraphicsAnimationCompatibility.ClassText,
                        StringComparison.Ordinal))
                {
                    entry["display_states"] = FillAndDisplayAnimationWire.DisplayStatesToDictionary(obj.DisplayStates);
                }
                if (obj.Button != null) entry["button"] = ButtonToDictionary(obj.Button);
                AddTouchEntry(entry, obj);
                if (obj.AccessGeneral != null) entry["access_general"] = AccessGeneralToDictionary(obj.AccessGeneral);
                AddTransformAccessEntries(entry, obj);
                if (obj.GenieLibrary != null) entry["genie_library"] = obj.GenieLibrary;
                if (obj.GenieName != null) entry["genie_name"] = obj.GenieName;
                if (obj.GenieKind.HasValue) entry["genie_kind"] = obj.GenieKind.Value;
                // Symbol Set read-back (ticket #45): additive and gated —
                // emitted only when the Set carries at least one
                // expression or assigned frame, so cleared sets and
                // un-animated objects stay compact.
                if (obj.SymbolSet != null && obj.SymbolSet.HasContent)
                {
                    entry["symbol_set"] = SymbolSetToDictionary(obj.SymbolSet);
                }

                // Ticket #53 (ADR-0021 §6) gated geometry/trend read-back:
                // points only on Pipe/PolyLineV2, closed only on
                // PolyLineV2, trend only on Trend-class objects.
                string normalizedClass = GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType);
                bool isPipeClass = string.Equals(normalizedClass, GraphicsAnimationCompatibility.ClassPipe, StringComparison.Ordinal);
                bool isPolyLineV2Class = string.Equals(normalizedClass, GraphicsAnimationCompatibility.ClassPolyLineV2, StringComparison.Ordinal);
                if (obj.Points != null && obj.Points.Count > 0 && (isPipeClass || isPolyLineV2Class))
                {
                    entry["points"] = PidGeometryAndTrendWire.PointsToObjects(obj.Points);
                }

                if (obj.Closed.HasValue && isPolyLineV2Class)
                {
                    entry["closed"] = obj.Closed.Value;
                }

                if (obj.Trend != null && GraphicsAnimationCompatibility.IsTrendClass(obj.ObjectType))
                {
                    entry["trend"] = PidGeometryAndTrendWire.TrendToDictionary(obj.Trend);
                }

                objectList.Add(entry);
            }

            var data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "page_name", identity.Name },
                { "page", identity.ToDictionary() },
                { "objects", objectList },
                { "object_count", objectList.Count }
            };
            if (pageAppearance != null)
            {
                data["page_appearance"] = pageAppearance;
            }

            // Ticket #59 (ADR-0022): default deterministic layout
            // diagnostics computed purely from the already-read geometry
            // and appearance above (zero extra COM calls).
            data["layout_diagnostics"] = LayoutDiagnosticsAnalyzer.Analyze(objects, appearanceInfo);

            return ToolResult.Success(data, warnings);
        }

        private static bool IsPaletteIndex(int value)
        {
            return value >= 0 && value <= 255;
        }

        /// <summary>
        /// Additive TrueColor read-back (ticket #44): emits
        /// <c>&lt;prefix&gt;_color_hex</c> ("#RRGGBB") for structured
        /// TrueColor values and <c>&lt;prefix&gt;_flash_color_hex</c> only
        /// when the colour actually flashes (Off != On). Palette values
        /// stay covered by the legacy integer fields.
        /// </summary>
        private static void AddStaticColorHex(Dictionary<string, object> entry, string prefix, GraphicsColorValue color)
        {
            if (color == null || color.IsPalette)
            {
                return;
            }

            entry[prefix + "_color_hex"] = color.Hex;
            if (color.IsFlashing)
            {
                entry[prefix + "_flash_color_hex"] = color.FlashHex;
            }
        }

        private static Dictionary<string, object> AlarmIndicatorToDictionary(AlarmIndicatorProperties alarm)
        {
            var entry = new Dictionary<string, object>();
            if (alarm.Enabled.HasValue) entry["enabled"] = alarm.Enabled.Value;
            if (alarm.Expr != null) entry["expr"] = alarm.Expr;
            if (alarm.FrameColor.HasValue) entry["frame_color"] = alarm.FrameColor.Value;
            if (alarm.BorderWidth.HasValue) entry["border_width"] = alarm.BorderWidth.Value;
            if (alarm.BorderPadding.HasValue) entry["border_padding"] = alarm.BorderPadding.Value;
            if (alarm.BorderIsInside.HasValue) entry["border_is_inside"] = alarm.BorderIsInside.Value;
            if (alarm.FlagEnabled.HasValue) entry["flag_enabled"] = alarm.FlagEnabled.Value;
            if (alarm.FlagLocation.HasValue) entry["flag_location"] = alarm.FlagLocation.Value;
            if (alarm.EquipHierarchy.HasValue) entry["equip_hierarchy"] = alarm.EquipHierarchy.Value;
            if (alarm.Include.HasValue) entry["include"] = alarm.Include.Value;
            return entry;
        }

        private static Dictionary<string, object> DisplayValueToDictionary(DisplayValueProperties displayValue)
        {
            var entry = new Dictionary<string, object>();
            if (displayValue.Type.HasValue) entry["type"] = displayValue.Type.Value;
            if (displayValue.Values != null)
            {
                var values = new List<object>();
                foreach (string value in displayValue.Values)
                {
                    values.Add(value);
                }

                entry["values"] = values;
            }

            return entry;
        }

        /// <summary>
        /// Additive ticket #52 inspect fields (ADR-0021 §5): emits only
        /// non-default visual styling so un-styled objects stay compact
        /// and V1–V3.1 callers are unaffected. Class gating happened in
        /// the bridge on the live object class; the mapping trusts the
        /// DTO values it is handed.
        /// </summary>
        private static void AddVisualDesignEntries(Dictionary<string, object> entry, GraphicsPageObject obj)
        {
            if (obj.TextStyle.HasValue && obj.TextStyle.Value != 0)
            {
                entry["text_style"] = obj.TextStyle.Value;
            }

            if (obj.TextAlignCode.HasValue && obj.TextAlignCode.Value != 0)
            {
                string align = VisualDesignStyling.TextAlignName(obj.TextAlignCode.Value);
                if (align != null) entry["text_align"] = align;
            }

            if (!string.IsNullOrEmpty(obj.DisplayFormat))
            {
                entry["display_format"] = obj.DisplayFormat;
            }

            if (obj.LineWidth.HasValue && obj.LineWidth.Value != 1)
            {
                entry["line_width"] = obj.LineWidth.Value;
            }

            if (obj.LineStyleCode.HasValue && obj.LineStyleCode.Value != 0)
            {
                string lineStyle = VisualDesignStyling.LineStyleName(obj.LineStyleCode.Value);
                if (lineStyle != null) entry["line_style"] = lineStyle;
            }

            if (obj.RectangleStyleCode.HasValue && obj.RectangleStyleCode.Value != 0)
            {
                string rectangleStyle = VisualDesignStyling.RectangleStyleName(obj.RectangleStyleCode.Value);
                if (rectangleStyle != null) entry["rectangle_style"] = rectangleStyle;
            }

            if (obj.Filled.HasValue && obj.Filled.Value)
            {
                entry["filled"] = true;
            }

            if (obj.CornerRadius.HasValue && obj.CornerRadius.Value != 0)
            {
                entry["corner_radius"] = obj.CornerRadius.Value;
            }

            if (obj.Gradient != null && obj.Gradient.ModeCode != 0)
            {
                var gradient = new Dictionary<string, object>
                {
                    { "mode", VisualDesignStyling.GradientModeName(obj.Gradient.ModeCode) }
                };
                if (obj.Gradient.Color != null)
                {
                    gradient["color"] = FillAndDisplayAnimationWire.ColorValue(obj.Gradient.Color);
                }

                if (obj.Gradient.OffColor != null)
                {
                    gradient["flash_color"] = FillAndDisplayAnimationWire.ColorValue(obj.Gradient.OffColor);
                }

                entry["gradient"] = gradient;
            }

            if (obj.Effect3d != null && obj.Effect3d.StyleCode != 0)
            {
                var effect = new Dictionary<string, object>
                {
                    { "style", VisualDesignStyling.EffectStyleName(obj.Effect3d.StyleCode) }
                };
                if (obj.Effect3d.Depth.HasValue) effect["depth"] = obj.Effect3d.Depth.Value;
                if (obj.Effect3d.ShadowColor != null)
                {
                    effect["shadow_color"] = FillAndDisplayAnimationWire.ColorValue(obj.Effect3d.ShadowColor);
                }

                if (obj.Effect3d.HighlightColor != null)
                {
                    effect["highlight_color"] = FillAndDisplayAnimationWire.ColorValue(obj.Effect3d.HighlightColor);
                }

                if (obj.Effect3d.LowlightColor != null)
                {
                    effect["lowlight_color"] = FillAndDisplayAnimationWire.ColorValue(obj.Effect3d.LowlightColor);
                }

                entry["effect_3d"] = effect;
            }

            if (obj.EllipseStyleCode.HasValue && obj.EllipseStyleCode.Value != 0)
            {
                string ellipseStyle = VisualDesignStyling.EllipseStyleName(obj.EllipseStyleCode.Value);
                if (ellipseStyle != null) entry["ellipse_style"] = ellipseStyle;
            }

            if (obj.StartAngle.HasValue && obj.StartAngle.Value != 0)
            {
                entry["start_angle"] = obj.StartAngle.Value;
            }

            if (obj.EndAngle.HasValue && obj.EndAngle.Value != 0)
            {
                entry["end_angle"] = obj.EndAngle.Value;
            }
        }

        private static Dictionary<string, object> ButtonToDictionary(ButtonProperties button)
        {
            var entry = new Dictionary<string, object>();
            if (button.Type.HasValue) entry["type"] = button.Type.Value;
            if (button.Text != null) entry["text"] = button.Text;
            if (button.TextFont != null) entry["text_font"] = button.TextFont;
            if (button.Library != null) entry["library"] = button.Library;
            if (button.SymbolName != null) entry["symbol_name"] = button.SymbolName;
            if (button.CustomFillColor.HasValue) entry["custom_fill_color"] = button.CustomFillColor.Value;
            return entry;
        }

        private static Dictionary<string, object> SymbolSetToDictionary(SymbolSetProperties symbolSet)
        {
            var entry = new Dictionary<string, object>();
            if (symbolSet.Type.HasValue) entry["type"] = symbolSet.Type.Value;
            entry["type_code"] = symbolSet.Type.HasValue
                ? (object)symbolSet.Type.Value
                : (symbolSet.Mode != null ? (object)SymbolSetAnimation.TypeCodeForMode(symbolSet.Mode) : null);
            if (symbolSet.Mode != null) entry["mode"] = symbolSet.Mode;
            if (symbolSet.Expressions != null)
            {
                var expressions = new List<object>();
                foreach (string expression in symbolSet.Expressions)
                {
                    expressions.Add(expression);
                }

                entry["expressions"] = expressions;
            }

            if (symbolSet.Symbols != null)
            {
                var symbols = new List<object>();
                foreach (SymbolSetFrame frame in symbolSet.Symbols)
                {
                    if (frame != null) symbols.Add(frame.ToDictionary());
                }

                entry["symbols"] = symbols;
            }

            return entry;
        }

        private static Dictionary<string, object> TouchToDictionary(TouchProperties touch)
        {
            var entry = new Dictionary<string, object>();
            if (touch.Action.HasValue) entry["action"] = touch.Action.Value;
            if (touch.Expression != null) entry["expression"] = touch.Expression;
            if (touch.LogMessage != null) entry["log_message"] = touch.LogMessage;
            // nRepeatRate always reads back 0 in Citect (ADR-0020 §1): omit 0.
            if (touch.RepeatRate.HasValue && touch.RepeatRate.Value != 0) entry["repeat_rate"] = touch.RepeatRate.Value;
            return entry;
        }

        /// <summary>
        /// Touch emission (ticket #47): the multi-action shape
        /// (<c>down</c>/<c>up</c>/<c>repeat</c>) when any action has a
        /// non-empty expression, carrying the legacy V1–V3 fields
        /// (<c>action</c>/<c>expression</c>/<c>log_message</c>/<c>repeat_rate</c>
        /// from the Down read) additively; otherwise the legacy shape only
        /// when a Down expression exists. All-empty touch stays compact.
        /// </summary>
        private static void AddTouchEntry(Dictionary<string, object> entry, GraphicsPageObject obj)
        {
            if (obj.TouchActions != null && obj.TouchActions.HasAnyExpression)
            {
                var touch = obj.Touch != null
                    ? TouchToDictionary(obj.Touch)
                    : new Dictionary<string, object>();
                Dictionary<string, object> down = TouchActionToDictionary(obj.TouchActions.Down);
                if (down != null) touch["down"] = down;
                Dictionary<string, object> up = TouchActionToDictionary(obj.TouchActions.Up);
                if (up != null) touch["up"] = up;
                Dictionary<string, object> repeat = TouchActionToDictionary(obj.TouchActions.Repeat);
                if (repeat != null) touch["repeat"] = repeat;
                entry["touch"] = touch;
                return;
            }

            if (obj.Touch != null && !string.IsNullOrEmpty(obj.Touch.Expression))
            {
                entry["touch"] = TouchToDictionary(obj.Touch);
            }
        }

        private static Dictionary<string, object> TouchActionToDictionary(TouchActionSpec action)
        {
            if (action == null || string.IsNullOrEmpty(action.Expression)) return null;
            var entry = new Dictionary<string, object>
            {
                { "expression", action.Expression }
            };
            if (!string.IsNullOrEmpty(action.LogMessage)) entry["log_message"] = action.LogMessage;
            if (action.RepeatRate.HasValue && action.RepeatRate.Value != 0) entry["repeat_rate"] = action.RepeatRate.Value;
            return entry;
        }

        /// <summary>
        /// Additive #47 inspect blocks (movement/scaling/rotation/slider/
        /// access), emitted only for axes/fields with a non-empty
        /// expression or non-default value so un-animated objects stay
        /// compact (ADR-0020 §5 gating).
        /// </summary>
        private static void AddTransformAccessEntries(Dictionary<string, object> entry, GraphicsPageObject obj)
        {
            if (obj.Movement != null)
            {
                var movement = new Dictionary<string, object>();
                Dictionary<string, object> horizontal = AxisToDictionary(obj.Movement.Horizontal, includeCentre: false, sliderStyle: false);
                if (horizontal != null) movement["horizontal"] = horizontal;
                Dictionary<string, object> vertical = AxisToDictionary(obj.Movement.Vertical, includeCentre: false, sliderStyle: false);
                if (vertical != null) movement["vertical"] = vertical;
                if (movement.Count > 0) entry["movement"] = movement;
            }

            if (obj.Scaling != null)
            {
                var scaling = new Dictionary<string, object>();
                Dictionary<string, object> horizontal = AxisToDictionary(obj.Scaling.Horizontal, includeCentre: true, sliderStyle: false);
                if (horizontal != null) scaling["horizontal"] = horizontal;
                Dictionary<string, object> vertical = AxisToDictionary(obj.Scaling.Vertical, includeCentre: true, sliderStyle: false);
                if (vertical != null) scaling["vertical"] = vertical;
                if (scaling.Count > 0) entry["scaling"] = scaling;
            }

            Dictionary<string, object> rotation = AxisToDictionary(obj.Rotation, includeCentre: true, sliderStyle: false);
            if (rotation != null) entry["rotation"] = rotation;

            if (obj.Slider != null)
            {
                var slider = new Dictionary<string, object>();
                Dictionary<string, object> horizontal = AxisToDictionary(obj.Slider.Horizontal, includeCentre: false, sliderStyle: true);
                if (horizontal != null) slider["horizontal"] = horizontal;
                Dictionary<string, object> vertical = AxisToDictionary(obj.Slider.Vertical, includeCentre: false, sliderStyle: true);
                if (vertical != null) slider["vertical"] = vertical;
                Dictionary<string, object> rotational = AxisToDictionary(obj.Slider.Rotational, includeCentre: true, sliderStyle: true);
                if (rotational != null) slider["rotational"] = rotational;
                if (slider.Count > 0) entry["slider"] = slider;
            }

            Dictionary<string, object> access = AccessToDictionary(obj.Access);
            if (access != null) entry["access"] = access;
        }

        private static Dictionary<string, object> AxisToDictionary(TransformationAxisSpec axis, bool includeCentre, bool sliderStyle)
        {
            if (axis == null || string.IsNullOrEmpty(axis.Expression)) return null;
            var entry = new Dictionary<string, object>
            {
                { "expression", axis.Expression }
            };
            if (sliderStyle)
            {
                if (axis.ContinuousUpdate.HasValue) entry["continuous_update"] = axis.ContinuousUpdate.Value;
            }
            else if (axis.RangeEnabled.HasValue)
            {
                entry["range_enabled"] = axis.RangeEnabled.Value;
            }

            if (axis.RangeMin.HasValue) entry["range_min"] = axis.RangeMin.Value;
            if (axis.RangeMax.HasValue) entry["range_max"] = axis.RangeMax.Value;
            if (axis.OffsetMin.HasValue) entry["offset_min"] = axis.OffsetMin.Value;
            if (axis.OffsetMax.HasValue) entry["offset_max"] = axis.OffsetMax.Value;
            if (includeCentre)
            {
                if (axis.CustomCentre.HasValue) entry["custom_centre"] = axis.CustomCentre.Value;
                if (axis.CentreOffsetRight.HasValue) entry["centre_offset_right"] = axis.CentreOffsetRight.Value;
                if (axis.CentreOffsetDown.HasValue) entry["centre_offset_down"] = axis.CentreOffsetDown.Value;
            }

            return entry;
        }

        private static Dictionary<string, object> AccessToDictionary(AccessSpec access)
        {
            if (access == null) return null;
            bool generalEmpty = string.IsNullOrEmpty(access.Name)
                && string.IsNullOrEmpty(access.Description)
                && string.IsNullOrEmpty(access.Tooltip)
                && IsDefaultEmptyAreaPrivilege(access.Area)
                && IsDefaultEmptyAreaPrivilege(access.Privilege)
                && string.IsNullOrEmpty(access.LogDevice);
            bool disableEmpty = access.Disable == null
                || (string.IsNullOrEmpty(access.Disable.Expression)
                    && access.Disable.InsufficientPrivilege != true);
            if (generalEmpty && disableEmpty) return null;

            var entry = new Dictionary<string, object>();
            if (!string.IsNullOrEmpty(access.Name)) entry["name"] = access.Name;
            if (!string.IsNullOrEmpty(access.Description)) entry["description"] = access.Description;
            if (!string.IsNullOrEmpty(access.Tooltip)) entry["tooltip"] = access.Tooltip;
            if (!IsDefaultEmptyAreaPrivilege(access.Area)) entry["area"] = access.Area;
            if (!IsDefaultEmptyAreaPrivilege(access.Privilege)) entry["privilege"] = access.Privilege;
            if (!string.IsNullOrEmpty(access.LogDevice)) entry["log_device"] = access.LogDevice;
            if (access.Disable != null && !disableEmpty)
            {
                var disable = new Dictionary<string, object>();
                if (access.Disable.Expression != null) disable["expression"] = access.Disable.Expression;
                if (access.Disable.InsufficientPrivilege.HasValue) disable["insufficient_privilege"] = access.Disable.InsufficientPrivilege.Value;
                if (!string.IsNullOrEmpty(access.Disable.Style)) disable["style"] = access.Disable.Style;
                entry["disable"] = disable;
            }

            return entry;
        }

        private static bool IsDefaultEmptyAreaPrivilege(string value)
        {
            return string.IsNullOrEmpty(value) || string.Equals(value.Trim(), "0", StringComparison.Ordinal);
        }

        private static Dictionary<string, object> AccessGeneralToDictionary(AccessGeneralProperties access)
        {
            var entry = new Dictionary<string, object>();
            if (access.Name != null) entry["name"] = access.Name;
            if (access.Description != null) entry["description"] = access.Description;
            if (access.Tooltip != null) entry["tooltip"] = access.Tooltip;
            if (access.Area.HasValue) entry["area"] = access.Area.Value;
            if (access.Privilege.HasValue) entry["privilege"] = access.Privilege.Value;
            if (access.LogDevice != null) entry["log_device"] = access.LogDevice;
            return entry;
        }

        // ------------------------------------------------------------------
        // preview_graphics_page (ticket #16)
        // ------------------------------------------------------------------

        /// <summary>
        /// Captures a visual preview of one <b>Graphics Page</b> through
        /// the bridge (view-only: the page is opened/activated in the
        /// same-Project Builder session; nothing is mutated, saved, or
        /// locked — no per-**Project** write lock and no **Studio
        /// Lockout** because this is a read/view operation whose STA
        /// queue serialization is the bridge's). The page must exist
        /// (live PAGES row or <c>.ctg</c> file, resolved own-Project-first
        /// across the chain) before Builder is attached, so a missing
        /// page fails <c>not_found</c> with zero bridge calls. The
        /// bridge-returned bytes are re-validated here (image magic
        /// bytes + positive dimensions): empty/corrupt captures fail
        /// <c>preview_failed</c>; modal and project-mismatch failures
        /// propagate from the bridge with their frozen codes. The
        /// optional <c>mode</c> argument (ticket #25) defaults to
        /// <c>thumbnail</c> (exact V1 behavior); <c>full</c> asks the
        /// bridge for the whole-client-area <c>PrintWindow</c> lane
        /// with silent thumbnail fallback — an unknown mode fails
        /// <c>validation_failed</c> before any bridge call. On
        /// success the envelope data carries
        /// <c>{page_name, source_project, mime_type, width, height,
        /// capture_source}</c> and the raw bytes ride on the result as
        /// the MCP image payload (never inside the JSON text).
        /// </summary>
        public ToolResult PreviewGraphicsPage(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string pageName = TopologyToolArguments.RequireString(arguments, "page_name");
            ValidatePageName(projectName, pageName);
            // Ticket #25: mode is validated before chain/bridge contact,
            // so an unknown mode is validation_failed with zero bridge calls.
            string mode = PreviewModes.Normalize(TopologyToolArguments.OptionalString(arguments, "mode"));

            ChainResult chain = BuildChain(projectName);
            List<string> warnings = new List<string>(chain.Warnings);
            PageIdentity identity = FindPageIdentity(chain, pageName, warnings);
            if (identity == null)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Graphics Page '" + pageName + "' was not found (no live PAGES row or .ctg file) in Project '" + chain.Own.Name + "' or its Include chain.",
                    new Dictionary<string, object>
                    {
                        { "project_name", chain.Own.Name },
                        { "page_name", pageName },
                        { "reason", "page_not_found" }
                    });
            }

            IGraphicsBuilderBridge bridge = RequireBridge();
            PreviewCapture capture = bridge.CapturePreview(chain.Own.Name, identity.Name, mode);

            string captureSource = capture != null ? capture.CaptureSource : null;
            byte[] imageBytes = capture != null ? capture.ImageBytes : null;
            if (imageBytes == null || imageBytes.Length == 0)
            {
                throw PreviewFailed(chain.Own.Name, identity, captureSource,
                    "empty_preview_bytes",
                    "Graphics Builder returned no preview image bytes for Graphics Page '" + identity.Name
                    + "' in Project '" + chain.Own.Name + "'.");
            }

            string sniffedMime;
            if (!TrySniffImageMime(imageBytes, out sniffedMime))
            {
                throw PreviewFailed(chain.Own.Name, identity, captureSource,
                    "corrupt_preview_bytes",
                    "Graphics Builder returned preview bytes for Graphics Page '" + identity.Name
                    + "' in Project '" + chain.Own.Name + "' that are not a recognised PNG/BMP/JPEG/GIF image (bad magic bytes).");
            }

            int width = capture.Width;
            int height = capture.Height;
            if (width <= 0 || height <= 0)
            {
                TrySniffImageDimensions(imageBytes, sniffedMime, out width, out height);
            }

            if (width <= 0 || height <= 0)
            {
                throw PreviewFailed(chain.Own.Name, identity, captureSource,
                    "corrupt_preview_bytes",
                    "Graphics Builder returned preview bytes for Graphics Page '" + identity.Name
                    + "' in Project '" + chain.Own.Name + "' without decodable image dimensions.");
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "page_name", identity.Name },
                { "source_project", identity.SourceProject },
                { "mime_type", sniffedMime },
                { "width", width },
                { "height", height },
                { "capture_source", string.IsNullOrEmpty(captureSource) ? "unknown" : captureSource },
                // Ticket #60 (ADR-0022 Probe 1): additive capture/crop
                // metadata. capture_width/height mirror the resolved
                // capture dimensions; page/cropped emitted only when the
                // bridge read PageAppearanceGetEx dimensions.
                { "capture_width", width },
                { "capture_height", height }
            };
            if (capture.PageWidth.HasValue)
            {
                data["page_width"] = capture.PageWidth.Value;
            }

            if (capture.PageHeight.HasValue)
            {
                data["page_height"] = capture.PageHeight.Value;
            }

            if (capture.Cropped.HasValue)
            {
                data["cropped"] = capture.Cropped.Value;
            }
            else if (capture.PageWidth.HasValue && capture.PageHeight.HasValue)
            {
                data["cropped"] = width != capture.PageWidth.Value || height != capture.PageHeight.Value;
            }

            return ToolResult.Success(data, warnings, imageBytes, sniffedMime);
        }

        private static ToolException PreviewFailed(string projectName, PageIdentity identity, string captureSource, string reason, string message)
        {
            return new ToolException(
                ToolErrorCode.PreviewFailed,
                message,
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "page_name", identity != null ? identity.Name : null },
                    { "source_project", identity != null ? identity.SourceProject : null },
                    { "capture_source", captureSource },
                    { "reason", reason }
                });
        }

        /// <summary>
        /// Recognises PNG/BMP/JPEG/GIF by magic bytes and returns the
        /// canonical media type. This is the Core-side re-validation of
        /// the bridge-returned bytes (the production bridge additionally
        /// decode-validates via System.Drawing); anything else is
        /// treated as corrupt preview data.
        /// </summary>
        private static bool TrySniffImageMime(byte[] bytes, out string mimeType)
        {
            mimeType = null;
            if (bytes == null || bytes.Length < 4)
            {
                return false;
            }

            // PNG: 89 50 4E 47 0D 0A 1A 0A
            if (bytes.Length >= 8
                && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            {
                mimeType = "image/png";
                return true;
            }

            // BMP: "BM"
            if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            {
                mimeType = "image/bmp";
                return true;
            }

            // JPEG: FF D8 FF
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                mimeType = "image/jpeg";
                return true;
            }

            // GIF: "GIF8"
            if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
            {
                mimeType = "image/gif";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Best-effort header dimensions for the sniffed formats, used
        /// only when the bridge DTO carries none (fakes): PNG IHDR,
        /// BMP BITMAPINFOHEADER, GIF logical screen descriptor, and a
        /// JPEG SOF marker scan. Returns false when no positive
        /// dimensions can be read.
        /// </summary>
        private static bool TrySniffImageDimensions(byte[] bytes, string mimeType, out int width, out int height)
        {
            width = 0;
            height = 0;
            try
            {
                if (mimeType == "image/png" && bytes.Length >= 24)
                {
                    width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                    height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                }
                else if (mimeType == "image/bmp" && bytes.Length >= 26)
                {
                    width = BitConverter.ToInt32(bytes, 18);
                    height = Math.Abs(BitConverter.ToInt32(bytes, 22));
                }
                else if (mimeType == "image/gif" && bytes.Length >= 10)
                {
                    width = BitConverter.ToUInt16(bytes, 6);
                    height = BitConverter.ToUInt16(bytes, 8);
                }
                else if (mimeType == "image/jpeg")
                {
                    return TrySniffJpegDimensions(bytes, out width, out height);
                }
            }
            catch
            {
                width = 0;
                height = 0;
                return false;
            }

            return width > 0 && height > 0;
        }

        private static bool TrySniffJpegDimensions(byte[] bytes, out int width, out int height)
        {
            width = 0;
            height = 0;
            int offset = 2; // past SOI (FF D8)
            while (offset + 9 < bytes.Length)
            {
                if (bytes[offset] != 0xFF)
                {
                    offset++;
                    continue;
                }

                byte marker = bytes[offset + 1];
                // SOF0 (C0), SOF1 (C1), SOF2 (C2): length(2) precision(1) height(2) width(2)
                if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2)
                {
                    height = (bytes[offset + 5] << 8) | bytes[offset + 6];
                    width = (bytes[offset + 7] << 8) | bytes[offset + 8];
                    return width > 0 && height > 0;
                }

                if (marker == 0xD9 || marker == 0xDA)
                {
                    break; // EOI or SOS: no SOF seen
                }

                int segmentLength = (bytes[offset + 2] << 8) | bytes[offset + 3];
                if (segmentLength < 2)
                {
                    break;
                }

                offset += 2 + segmentLength;
            }

            return false;
        }

        // ------------------------------------------------------------------
        // create_graphics_page
        // ------------------------------------------------------------------

        /// <summary>
        /// Creates a <b>Graphics Page</b> from a <b>Template</b> (or
        /// blank) under strict identity rules: the page name must not
        /// already exist as a live PAGES row or a <c>.ctg</c> file
        /// (orphans included, case-insensitive), unless the additive
        /// <c>overwrite:true</c> (ticket #26) asks to rebuild it after
        /// backing up the page-owned pair + `PAGES.DBF`.
        /// <paramref name="templateName"/> forms: <c>&lt;style&gt;</c>
        /// (a <c>.ctt</c> stem in the own <b>Project</b>/chain; the
        /// bridge picks the style's default template),
        /// <c>&lt;style&gt;.ctt</c>, or <c>&lt;style&gt;.&lt;template&gt;</c>.
        /// Holds the per-**Project** write lock across the operation
        /// and backs up <c>PAGES.DBF</c> first; System Projects are
        /// blocked. No <b>Studio Lockout</b> (Builder-session operation,
        /// not a DBF write). Creation is verified afterwards via the
        /// filesystem (`.ctg`/PAGES row) or the active Builder page.
        /// </summary>
        public ToolResult CreateGraphicsPage(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string pageName = TopologyToolArguments.RequireString(arguments, "page_name");
            ValidatePageName(projectName, pageName);
            string templateRaw = TopologyToolArguments.OptionalString(arguments, "template_name");
            if (string.IsNullOrWhiteSpace(templateRaw))
            {
                templateRaw = null;
            }

            // Ticket #26: optional overwrite (default false = exact V1).
            bool overwrite = TopologyToolArguments.GetBool(arguments, "overwrite", false);

            // Ticket #59 (ADR-0022 scoped ADR-0018 amendment): optional
            // set_as_startup (default false = exact V1-V3.2 path). Strict
            // boolean validation: any supplied non-boolean is rejected.
            bool setAsStartup = false;
            object setAsStartupValue;
            if (arguments.TryGetValue("set_as_startup", out setAsStartupValue) && setAsStartupValue != null)
            {
                if (setAsStartupValue is bool)
                {
                    setAsStartup = (bool)setAsStartupValue;
                }
                else
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'set_as_startup' must be a boolean.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "page_name", pageName },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Argument 'set_as_startup' must be a boolean.", "set_as_startup"))
                            }
                        }));
                }
            }

            ThrowIfSystemProject(projectName);

            // Scoped ADR-0018 amendment: only the set_as_startup:true lane
            // takes Studio/Runtime Lockout, and it fails fast BEFORE the
            // write lock, any Snapshot Backup, any Graphics Builder call,
            // and any param.dbf write. The default lane is unchanged.
            if (setAsStartup)
            {
                ThrowIfStudioLockoutForStartup(projectName);
                ThrowIfRuntimeLockoutForStartup(projectName);
            }

            using (ProjectWriteLock writeLock = AcquireCreateLockOnlyOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                ChainProject own = chain.Own;
                List<string> warnings = new List<string>(chain.Warnings);

                // Own-project existence (row OR orphan file). An
                // unreadable PAGES.DBF makes the row check unreliable,
                // so it fails validation instead of risking overwrite.
                Dictionary<string, string> ownFiles = ScanPageFiles(own.Directory);
                bool pagesPresent;
                string pagesParseError;
                List<PagesRowInfo> ownRows = LoadOwnPagesRowsForCreate(own, out pagesPresent, out pagesParseError);
                bool hasRow = ownRows.Any(r => string.Equals(r.Name, pageName, StringComparison.OrdinalIgnoreCase));
                bool hasFile = ownFiles.ContainsKey(pageName);
                List<PageOwnedFile> ownedFiles = FindPageOwnedFiles(own.Directory, pageName);
                bool hasCtfFile = ownedFiles.Any(f => string.Equals(f.Extension, ".ctf", StringComparison.OrdinalIgnoreCase));
                // Ticket #26: with overwrite=true an existing page is
                // rebuilt (backed up first, below); without it the V1
                // refusal is unchanged. A .ctF-only orphan counts as
                // existing only on the overwrite lane (V1 identity
                // remains row/.ctg).
                bool overwritten = overwrite && (hasRow || hasFile || hasCtfFile);
                if ((hasRow || hasFile) && !overwrite)
                {
                    throw TopologyToolArguments.Validation(
                        "Graphics Page '" + pageName + "' already exists in Project '" + own.Name
                        + "' (live PAGES row: " + hasRow + "; .ctg file: " + hasFile + "); creation was refused (pass overwrite:true to rebuild it after a Snapshot Backup).",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", own.Name },
                            { "page_name", pageName },
                            { "reason", "page_exists" },
                            { "has_pages_row", hasRow },
                            { "has_file", hasFile },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Graphics Page '" + pageName + "' already exists (live PAGES row or .ctg file, case-insensitive).", "page_name"))
                            }
                        }));
                }

                TemplateResolution template = templateRaw == null ? null : ResolveTemplate(chain, own, templateRaw);

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>();
                if (overwritten)
                {
                    // Ticket #26 overwrite guard: Snapshot Backup the
                    // page-owned pair (.ctg/.ctF when present) plus
                    // PAGES.DBF under ONE operation_id BEFORE the
                    // PageNew+PageSaveAs lane silently replaces them
                    // (ADR 0015 Lane B). The write lock is held across
                    // checks/backup/bridge/verify.
                    BackupPageOwnedFiles(own, ownedFiles, operationId, operationTimestamp, backups);
                }

                string backup = BackupPagesDbf(own, operationId, operationTimestamp, warnings);
                if (backup != null)
                {
                    backups.Add(backup);
                }

                IGraphicsBuilderBridge bridge = RequireBridge();
                bridge.CreateGraphicsPage(
                    own.Name,
                    pageName,
                    template != null ? template.SourceProject : null,
                    template != null ? template.Style : null,
                    template != null ? template.Template : null);

                // Post-create verification: filesystem first, then the
                // Builder's active page (PageSaveAs leaves the new page
                // active; fake bridges do not write files).
                Dictionary<string, string> postFiles = ScanPageFiles(own.Directory);
                bool postFile = postFiles.ContainsKey(pageName);
                bool postRow = false;
                LoadedPages postPages;
                if (TryLoadPagesRows(own, null, out postPages))
                {
                    postRow = postPages.Rows.Any(r => string.Equals(r.Name, pageName, StringComparison.OrdinalIgnoreCase));
                }

                string verifiedVia = (postFile || postRow)
                    ? "filesystem"
                    : bridge.VerifyActivePage(own.Name, pageName) ? "builder_active_page" : null;
                if (verifiedVia == null)
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Page '" + pageName + "' was created in Project '" + own.Name
                        + "' but could not be verified afterwards (no .ctg/PAGES row on disk and Builder does not report it active).",
                        new Dictionary<string, object>
                        {
                            { "project_name", own.Name },
                            { "page_name", pageName },
                            { "reason", "creation_unverified" },
                            { "operation_id", operationId },
                            { "backups", backups.Cast<object>().ToList() }
                        });
                }

                // Ticket #59 scoped ADR-0018 amendment: with
                // set_as_startup:true the page now exists and is verified,
                // so atomically upsert the startup parameters into
                // param.dbf under the SAME operation_id/timestamp and the
                // already-held per-Project write lock (the ParameterService
                // helper must not re-acquire the lock). The Snapshot Backup
                // of param.dbf joins this operation's backups manifest.
                List<object> startupParametersWritten = null;
                if (setAsStartup)
                {
                    List<Dictionary<string, object>> written;
                    string paramBackup = new ParameterService(_context)
                        .UpsertStartupParametersUnderHeldLock(
                            own.Name, pageName, operationId, operationTimestamp, out written);
                    if (paramBackup != null)
                    {
                        backups.Add(paramBackup);
                    }

                    startupParametersWritten = written.Cast<object>().ToList();
                }

                Dictionary<string, object> templateData = template == null
                    ? null
                    : new Dictionary<string, object>
                    {
                        { "name", template.DisplayName },
                        { "style", template.Style },
                        { "template", template.Template },
                        { "source_project", template.SourceProject }
                    };

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", own.Name },
                    { "page_name", pageName },
                    { "name", pageName },
                    { "source_project", own.Name },
                    { "template_name", templateRaw },
                    { "template", templateData },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() },
                    { "has_file", postFile },
                    { "has_pages_row", postRow },
                    { "verified_via", verifiedVia },
                    { "overwritten", overwritten }
                };
                if (startupParametersWritten != null)
                {
                    data["startup_parameters_written"] = startupParametersWritten;
                }

                return ToolResult.Success(data, warnings);
            }
        }

        // ------------------------------------------------------------------
        // copy_graphics_page / delete_graphics_page (ticket #26)
        // ------------------------------------------------------------------

        /// <summary>
        /// Copies a <b>Graphics Page</b> to a new identity in the same
        /// **Project** through the spike-proven COM lane
        /// (`PageOpen`+`PageSaveAs`, ADR 0015 Lane B) behind the bridge
        /// seam's `CopyGraphicsPage`. Same-Project only: the source
        /// must exist in the OWN **Project** (live PAGES row and/or
        /// `.ctg` file; an Include-only source is `not_found` with the
        /// chain resolution in the details) and the target must not
        /// exist (row, `.ctg`, or `.ctF`, case-insensitive). Holds the
        /// per-**Project** write lock and backs up `PAGES.DBF` first
        /// under the returned `operation_id`; System Projects are
        /// blocked. No **Studio Lockout**/**Runtime Lockout**:
        /// Builder-mediated lane, consistent with create/mutate.
        /// </summary>
        public ToolResult CopyGraphicsPage(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string sourcePageName = TopologyToolArguments.RequireString(arguments, "source_page_name");
            ValidatePageName(projectName, sourcePageName, "source_page_name");
            string targetPageName = TopologyToolArguments.RequireString(arguments, "target_page_name");
            ValidatePageName(projectName, targetPageName, "target_page_name");

            ThrowIfSystemProject(projectName);

            using (ProjectWriteLock writeLock = AcquireCreateLockOnlyOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                ChainProject own = chain.Own;
                List<string> warnings = new List<string>(chain.Warnings);

                Dictionary<string, string> ownFiles = ScanPageFiles(own.Directory);
                bool pagesPresent;
                string pagesParseError;
                List<PagesRowInfo> ownRows = LoadOwnPagesRowsForCreate(own, out pagesPresent, out pagesParseError);
                PagesRowInfo sourceRow = ownRows.FirstOrDefault(r =>
                    string.Equals(r.Name, sourcePageName, StringComparison.OrdinalIgnoreCase));
                string sourceFileName;
                bool hasSourceFile = ownFiles.TryGetValue(sourcePageName, out sourceFileName);
                if (sourceRow == null && !hasSourceFile)
                {
                    // Distinguish an Include-only source (exists in the
                    // chain but not in the own Project) for the details.
                    PageIdentity chainIdentity = FindPageIdentity(chain, sourcePageName, new List<string>());
                    var notFoundDetails = new Dictionary<string, object>
                    {
                        { "project_name", own.Name },
                        { "source_page_name", sourcePageName },
                        { "target_page_name", targetPageName },
                        { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
                    };
                    if (chainIdentity != null)
                    {
                        notFoundDetails["reason"] = "source_not_in_own_project";
                        notFoundDetails["source_project"] = chainIdentity.SourceProject;
                        throw new ToolException(
                            ToolErrorCode.NotFound,
                            "Graphics Page '" + sourcePageName + "' exists only in Include Project '" + chainIdentity.SourceProject
                            + "', not in Project '" + own.Name
                            + "'; copy_graphics_page is same-Project only (no cross-Project copy in V2).",
                            notFoundDetails);
                    }

                    notFoundDetails["reason"] = "page_not_found";
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Graphics Page '" + sourcePageName + "' was not found (no live PAGES row or .ctg file) in Project '" + own.Name + "'.",
                        notFoundDetails);
                }

                string canonicalSource = sourceRow != null
                    ? sourceRow.Name
                    : Path.GetFileNameWithoutExtension(sourceFileName);

                bool hasTargetRow = ownRows.Any(r => string.Equals(r.Name, targetPageName, StringComparison.OrdinalIgnoreCase));
                bool hasTargetFile = ownFiles.ContainsKey(targetPageName);
                bool hasTargetCtf = FindPageOwnedFiles(own.Directory, targetPageName)
                    .Any(f => string.Equals(f.Extension, ".ctf", StringComparison.OrdinalIgnoreCase));
                if (hasTargetRow || hasTargetFile || hasTargetCtf)
                {
                    throw TopologyToolArguments.Validation(
                        "Graphics Page '" + targetPageName + "' already exists in Project '" + own.Name
                        + "' (live PAGES row: " + hasTargetRow + "; .ctg file: " + hasTargetFile
                        + "; .ctF file: " + hasTargetCtf + "); copy was refused.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", own.Name },
                            { "source_page_name", canonicalSource },
                            { "target_page_name", targetPageName },
                            { "page_name", targetPageName },
                            { "reason", "page_exists" },
                            { "has_pages_row", hasTargetRow },
                            { "has_file", hasTargetFile },
                            { "has_ctf_file", hasTargetCtf },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Target Graphics Page '" + targetPageName + "' already exists (live PAGES row or page file, case-insensitive).", "target_page_name"))
                            }
                        }));
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>();
                string backup = BackupPagesDbf(own, operationId, operationTimestamp, warnings);
                if (backup != null)
                {
                    backups.Add(backup);
                }

                IGraphicsBuilderBridge bridge = RequireBridge();
                bridge.CopyGraphicsPage(own.Name, canonicalSource, targetPageName);

                // Post-copy verification mirrors create: filesystem
                // (target .ctg/PAGES row) first, then the Builder's
                // active page (PageSaveAs leaves the target active).
                Dictionary<string, string> postFiles = ScanPageFiles(own.Directory);
                bool postFile = postFiles.ContainsKey(targetPageName);
                bool postRow = false;
                LoadedPages postPages;
                if (TryLoadPagesRows(own, null, out postPages))
                {
                    postRow = postPages.Rows.Any(r => string.Equals(r.Name, targetPageName, StringComparison.OrdinalIgnoreCase));
                }

                string verifiedVia = (postFile || postRow)
                    ? "filesystem"
                    : bridge.VerifyActivePage(own.Name, targetPageName) ? "builder_active_page" : null;
                if (verifiedVia == null)
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Page '" + canonicalSource + "' was copied to '" + targetPageName + "' in Project '" + own.Name
                        + "' but the target could not be verified afterwards (no .ctg/PAGES row on disk and Builder does not report it active).",
                        new Dictionary<string, object>
                        {
                            { "project_name", own.Name },
                            { "source_page_name", canonicalSource },
                            { "target_page_name", targetPageName },
                            { "reason", "copy_unverified" },
                            { "operation_id", operationId },
                            { "backups", backups.Cast<object>().ToList() }
                        });
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "source_page_name", canonicalSource },
                    { "target_page_name", targetPageName },
                    { "source_project", own.Name },
                    { "project_name", own.Name },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() },
                    { "has_file", postFile },
                    { "has_pages_row", postRow },
                    { "verified_via", verifiedVia }
                };
                return ToolResult.Success(data, warnings);
            }
        }

        /// <summary>
        /// Deletes a <b>Graphics Page</b> from its OWN **Project** via
        /// the coordinated fallback (ticket #26): `PageDelete` COM is
        /// live-dead (ADR 0015 Lane B, 0x80020009 in 7/7 attempts) and
        /// is never called. Sequence under the per-**Project** write
        /// lock: System block + **Studio Lockout** + **Runtime
        /// Lockout** first (Core file+DBF mutation, unlike the
        /// Builder-mediated lanes); refuse `not_found` before any
        /// backup/write when neither a live PAGES row nor a page file
        /// exists; close the page first when the attached Builder
        /// session has it active (refusing, files intact, when the
        /// close fails); Snapshot Backup the `.ctg`/`.ctF` pair and
        /// `PAGES.DBF` under ONE `operation_id`; remove only the pair;
        /// logically delete the PAGES row via the Core DBF engine
        /// (atomic swap); delete stale `pages.NDX`/`pgdynobj.NDX` and
        /// rebuild through the vendor ReIndex seam (`pages`-&gt;`NAME`,
        /// `pgdynobj`-&gt;`PAGE`, probe-proven) with the index choice
        /// recorded in warnings. Orphan-only pages (file without row,
        /// row without file, `.ctF`-only) delete what exists and say
        /// so. Shared `.ctf`/`.rdb` files are never touched.
        /// </summary>
        public ToolResult DeleteGraphicsPage(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string pageName = TopologyToolArguments.RequireString(arguments, "page_name");
            ValidatePageName(projectName, pageName);

            using (ProjectWriteLock writeLock = AcquireDeleteLockOrThrow(projectName))
            {
                ChainResult chain = BuildChain(projectName);
                ChainProject own = chain.Own;
                List<string> warnings = new List<string>(chain.Warnings);

                List<PageOwnedFile> ownedFiles = FindPageOwnedFiles(own.Directory, pageName);
                PageOwnedFile ctgFile = ownedFiles.FirstOrDefault(f =>
                    string.Equals(f.Extension, ".ctg", StringComparison.OrdinalIgnoreCase));
                bool hasCtfFile = ownedFiles.Any(f =>
                    string.Equals(f.Extension, ".ctf", StringComparison.OrdinalIgnoreCase));

                LoadedPages pagesLoaded;
                TryLoadOwnPagesStrict(own, out pagesLoaded);
                List<PagesRowInfo> liveRows = pagesLoaded != null ? pagesLoaded.Rows : new List<PagesRowInfo>();
                PagesRowInfo liveRow = liveRows.FirstOrDefault(r =>
                    string.Equals(r.Name, pageName, StringComparison.OrdinalIgnoreCase));
                bool hasRow = liveRow != null;
                bool hasFile = ctgFile != null;

                if (!hasRow && !hasFile && !hasCtfFile)
                {
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Graphics Page '" + pageName + "' was not found (no live PAGES row, .ctg file, or .ctF file) in Project '" + own.Name + "'.",
                        new Dictionary<string, object>
                        {
                            { "project_name", own.Name },
                            { "page_name", pageName },
                            { "reason", "page_not_found" }
                        });
                }

                string canonicalName = hasRow
                    ? liveRow.Name
                    : Path.GetFileNameWithoutExtension((hasFile ? ctgFile : ownedFiles[0]).FileName);

                if (hasFile && !hasRow)
                {
                    warnings.Add("orphan_file: Graphics Page '" + canonicalName
                        + "' has a .ctg file but no live PAGES row in Project '" + own.Name
                        + "'; the page file was deleted and no PAGES row was removed.");
                }
                else if (hasRow && !hasFile)
                {
                    warnings.Add("missing_file: Graphics Page '" + canonicalName
                        + "' has a live PAGES row but no .ctg file in Project '" + own.Name
                        + "'; the PAGES row was logically deleted.");
                }
                else if (!hasRow && !hasFile && hasCtfFile)
                {
                    warnings.Add("orphan_ctf_file: Graphics Page '" + canonicalName
                        + "' has only a .ctF file (no .ctg file, no live PAGES row) in Project '" + own.Name
                        + "'; the .ctF file was deleted.");
                }

                bool closedActivePage = CloseActivePageIfOpen(own, canonicalName, warnings);

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>();
                BackupPageOwnedFiles(own, ownedFiles, operationId, operationTimestamp, backups);
                string pagesBackup = BackupPagesDbf(own, operationId, operationTimestamp, warnings);
                if (pagesBackup != null)
                {
                    backups.Add(pagesBackup);
                }

                var deletedFiles = new List<string>();
                bool deletedPagesRow = false;
                try
                {
                    foreach (PageOwnedFile owned in ownedFiles)
                    {
                        File.Delete(owned.FilePath);
                        deletedFiles.Add(owned.FileName);
                    }

                    if (hasRow && pagesLoaded != null)
                    {
                        int removed = LogicallyDeletePagesRows(pagesLoaded, canonicalName);
                        if (removed > 0)
                        {
                            WritePagesTableAtomically(pagesLoaded, own.Directory);
                            deletedPagesRow = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Page '" + canonicalName + "' deletion failed partway in Project '" + own.Name
                        + "': " + ex.Message
                        + " Snapshot Backups under operation_id '" + operationId + "' allow restore.",
                        new Dictionary<string, object>
                        {
                            { "project_name", own.Name },
                            { "page_name", canonicalName },
                            { "reason", "delete_failed" },
                            { "operation_id", operationId },
                            { "backups", backups.Cast<object>().ToList() },
                            { "deleted_files", deletedFiles.Cast<object>().ToList() }
                        });
                }

                HandleIndexesAfterDelete(own, pagesLoaded, deletedPagesRow, warnings);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "page_name", canonicalName },
                    { "project_name", own.Name },
                    { "deleted_files", deletedFiles.Cast<object>().ToList() },
                    { "backups", backups.Cast<object>().ToList() },
                    { "operation_id", operationId },
                    { "deleted_pages_row", deletedPagesRow },
                    { "closed_active_page", closedActivePage },
                    { "warnings", warnings.Cast<object>().ToList() }
                };
                return ToolResult.Success(data, warnings);
            }
        }

        /// <summary>
        /// Closes <paramref name="canonicalName"/> when the attached
        /// Builder session currently shows it active. The check uses
        /// the existing `VerifyActivePage` surface (production: binds
        /// the running Builder instance per the bridge's established
        /// attach semantics; fake: the simulated active page). A
        /// failed close refuses the delete (clear error, before any
        /// backup or file change).
        /// </summary>
        private bool CloseActivePageIfOpen(ChainProject own, string canonicalName, List<string> warnings)
        {
            IGraphicsBuilderBridge bridge = _context != null ? _context.GraphicsBuilder : null;
            if (bridge == null)
            {
                return false;
            }

            if (!bridge.VerifyActivePage(own.Name, canonicalName))
            {
                return false;
            }

            try
            {
                bridge.CloseGraphicsPage(own.Name, canonicalName);
            }
            catch (ToolException ex)
            {
                var details = new Dictionary<string, object>
                {
                    { "project_name", own.Name },
                    { "page_name", canonicalName },
                    { "reason", "page_active_close_failed" }
                };
                Dictionary<string, object> inner = ex.Details as Dictionary<string, object>;
                if (inner != null)
                {
                    foreach (KeyValuePair<string, object> pair in inner)
                    {
                        if (!details.ContainsKey(pair.Key))
                        {
                            details[pair.Key] = pair.Value;
                        }
                    }
                }

                throw new ToolException(
                    ex.Code,
                    "Graphics Page '" + canonicalName + "' is active in Graphics Builder and could not be closed (PageClose); delete was refused before any file change: " + ex.Message,
                    details);
            }
            catch (Exception ex)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Page '" + canonicalName + "' is active in Graphics Builder and could not be closed (PageClose); delete was refused before any file change: " + ex.Message,
                    new Dictionary<string, object>
                    {
                        { "project_name", own.Name },
                        { "page_name", canonicalName },
                        { "reason", "page_active_close_failed" }
                    });
            }

            warnings.Add("page_closed: Graphics Page '" + canonicalName
                + "' was active in Graphics Builder and was closed (PageClose) before deletion.");
            return true;
        }

        private sealed class TemplateResolution
        {
            public string SourceProject;
            public string Style;
            public string Template;
            public string DisplayName;
        }

        private TemplateResolution ResolveTemplate(ChainResult chain, ChainProject own, string templateRaw)
        {
            string raw = templateRaw.Trim();
            List<object> issues = new List<object>();
            if (raw.IndexOf('\\') >= 0 || raw.IndexOf('/') >= 0 || raw.IndexOf(':') >= 0)
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'template_name' must be a template style name or 'style.template' without path separators.", "template_name"));
            }

            string withoutExtension = raw.EndsWith(".ctt", StringComparison.OrdinalIgnoreCase)
                ? raw.Substring(0, raw.Length - ".ctt".Length)
                : raw;
            string style = withoutExtension;
            string template = null;
            int dot = withoutExtension.IndexOf('.');
            if (dot >= 0)
            {
                style = withoutExtension.Substring(0, dot);
                string rest = withoutExtension.Substring(dot + 1);
                template = rest.Length == 0 ? null : rest;
            }

            if (style.Length == 0)
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'template_name' must name a template style (.ctt stem).", "template_name"));
            }

            List<object> available = AvailableTemplates(chain);
            if (issues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'template_name' is not a well-formed template reference.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", own.Name },
                        { "template_name", templateRaw },
                        { "reason", "template_malformed" },
                        { "available_templates", available },
                        { "issues", issues }
                    }));
            }

            foreach (ChainProject project in chain.Projects)
            {
                foreach (string fileName in ScanLibraryFiles(project.Directory, ".ctt"))
                {
                    string stem = Path.GetFileNameWithoutExtension(fileName);
                    if (string.Equals(stem, style, StringComparison.OrdinalIgnoreCase))
                    {
                        return new TemplateResolution
                        {
                            SourceProject = project.Name,
                            Style = stem,
                            Template = template,
                            DisplayName = template == null ? stem : stem + "." + template
                        };
                    }
                }
            }

            throw TopologyToolArguments.Validation(
                "Template '" + templateRaw + "' was not found as a .ctt style in Project '" + own.Name
                + "' or its Include chain; available templates are listed in the details.",
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    { "project_name", own.Name },
                    { "template_name", templateRaw },
                    { "reason", "template_not_found" },
                    { "available_templates", available },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                            "Template '" + templateRaw + "' does not resolve to a .ctt file in the Project or its Include chain.", "template_name"))
                    }
                }));
        }

        private static List<object> AvailableTemplates(ChainResult chain)
        {
            var available = new List<object>();
            foreach (ChainProject project in chain.Projects)
            {
                foreach (string fileName in ScanLibraryFiles(project.Directory, ".ctt"))
                {
                    available.Add(new Dictionary<string, object>
                    {
                        { "name", Path.GetFileNameWithoutExtension(fileName) },
                        { "source_project", project.Name },
                        { "file_name", fileName }
                    });
                }
            }

            return available;
        }

        // ------------------------------------------------------------------
        // Page identity / scanning
        // ------------------------------------------------------------------

        private sealed class PageEntry
        {
            public string SourceProject;
            public int SearchOrder;
            public string FileStem;
            public string FileName;
            public bool HasFile;
            public string RowName;
            public bool HasPagesRow;
            public string Template;
            public string Title;
            public string Alias;

            public string CanonicalName
            {
                get { return !string.IsNullOrEmpty(RowName) ? RowName : FileStem; }
            }

            public Dictionary<string, object> ToDictionary(bool duplicateInChain)
            {
                string status = HasFile && HasPagesRow ? "ok"
                    : HasFile ? "orphan_file"
                    : "missing_file";
                return new Dictionary<string, object>
                {
                    { "name", CanonicalName },
                    { "source_project", SourceProject },
                    { "has_file", HasFile },
                    { "has_pages_row", HasPagesRow },
                    { "orphan_file", HasFile && !HasPagesRow },
                    { "missing_file", HasPagesRow && !HasFile },
                    { "status", status },
                    { "template", string.IsNullOrEmpty(Template) ? null : Template },
                    { "title", string.IsNullOrEmpty(Title) ? null : Title },
                    { "alias", string.IsNullOrEmpty(Alias) ? null : Alias },
                    { "duplicate_in_chain", duplicateInChain },
                    { "file_name", HasFile ? FileName : null }
                };
            }
        }

        private sealed class PageIdentity
        {
            public string Name;
            public string SourceProject;
            public bool HasFile;
            public string FileName;
            public bool HasPagesRow;
            public string Template;
            public string Title;
            public string Alias;

            public Dictionary<string, object> ToDictionary()
            {
                return new Dictionary<string, object>
                {
                    { "name", Name },
                    { "source_project", SourceProject },
                    { "has_file", HasFile },
                    { "file_name", HasFile ? FileName : null },
                    { "has_pages_row", HasPagesRow },
                    { "orphan_file", HasFile && !HasPagesRow },
                    { "missing_file", HasPagesRow && !HasFile },
                    { "template", string.IsNullOrEmpty(Template) ? null : Template },
                    { "title", string.IsNullOrEmpty(Title) ? null : Title },
                    { "alias", string.IsNullOrEmpty(Alias) ? null : Alias }
                };
            }
        }

        private PageIdentity FindPageIdentity(ChainResult chain, string pageName, List<string> warnings)
        {
            foreach (ChainProject project in chain.Projects)
            {
                Dictionary<string, string> files = ScanPageFiles(project.Directory);
                string fileName;
                bool hasFile = files.TryGetValue(pageName, out fileName);

                LoadedPages pages;
                PagesRowInfo row = null;
                bool hasRow = false;
                if (TryLoadPagesRows(project, warnings, out pages))
                {
                    row = pages.Rows.FirstOrDefault(r =>
                        string.Equals(r.Name, pageName, StringComparison.OrdinalIgnoreCase));
                    hasRow = row != null;
                }

                if (!hasFile && !hasRow)
                {
                    continue;
                }

                return new PageIdentity
                {
                    Name = hasRow ? row.Name : Path.GetFileNameWithoutExtension(fileName),
                    SourceProject = project.Name,
                    HasFile = hasFile,
                    FileName = fileName,
                    HasPagesRow = hasRow,
                    Template = hasRow ? row.Template : null,
                    Title = hasRow ? row.Title : null,
                    Alias = hasRow ? row.Alias : null
                };
            }

            return null;
        }

        private static Dictionary<string, string> ScanPageFiles(string projectDirectory)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return files;
            }

            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetExtension(file), PageFileExtension, StringComparison.OrdinalIgnoreCase))
                {
                    files[Path.GetFileNameWithoutExtension(file)] = Path.GetFileName(file);
                }
            }

            return files;
        }

        private static List<string> ScanLibraryFiles(string projectDirectory, string extension)
        {
            var names = new List<string>();
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return names;
            }

            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetExtension(file), extension, StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(Path.GetFileName(file));
                }
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        private sealed class LibraryEntry
        {
            public string Kind;
            public string Name;
            public string SourceProject;
            public int SearchOrder;
            public string FileName;
            public string SymbolType;
            public string SymbolProject;
            public string SymbolLibrary;
            public string SymbolName;

            public Dictionary<string, object> ToDictionary()
            {
                var entry = new Dictionary<string, object>
                {
                    { "kind", Kind },
                    { "name", Name },
                    { "source_project", SourceProject }
                };
                if (Kind == "symbol")
                {
                    entry["type"] = SymbolType;
                    entry["project"] = SymbolProject;
                    entry["library"] = SymbolLibrary;
                    entry["symbol_name"] = SymbolName;
                }
                else
                {
                    entry["library"] = Name;
                    entry["file_name"] = FileName;
                }

                return entry;
            }
        }

        // ------------------------------------------------------------------
        // PAGES.DBF / SYMBOL.DBF loading
        // ------------------------------------------------------------------

        private sealed class PagesRowInfo
        {
            public string Name;
            public string Template;
            public string Title;
            public string Alias;
        }

        private sealed class LoadedPages
        {
            public string FilePath;
            public string ActualFileName;
            public DbfTableFile Table;
            public List<PagesRowInfo> Rows;
        }

        private bool TryLoadPagesRows(ChainProject project, List<string> warnings, out LoadedPages loaded)
        {
            loaded = null;
            string filePath = FindFileCaseInsensitive(project.Directory, PagesDbfFileName);
            if (filePath == null)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: Project '" + project.Name
                        + "' has no PAGES.DBF; its Graphics Page rows were skipped.");
                }

                return false;
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: Project '" + project.Name
                        + "' PAGES.DBF is not readable (" + ex.Message + "); its Graphics Page rows were skipped.");
                }

                return false;
            }

            if (table.FindField("NAME") == null)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: Project '" + project.Name
                        + "' PAGES.DBF has no NAME field; its Graphics Page rows were skipped.");
                }

                return false;
            }

            var rows = new List<PagesRowInfo>();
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

                rows.Add(new PagesRowInfo
                {
                    Name = name,
                    Template = FieldString(record.Values, "PAGE_INCL"),
                    Title = FieldString(record.Values, "TITLE"),
                    Alias = FieldString(record.Values, "ALIAS")
                });
            }

            loaded = new LoadedPages
            {
                FilePath = filePath,
                ActualFileName = Path.GetFileName(filePath),
                Table = table,
                Rows = rows
            };
            return true;
        }

        private List<PagesRowInfo> LoadOwnPagesRowsForCreate(ChainProject own, out bool pagesPresent, out string parseError)
        {
            pagesPresent = false;
            parseError = null;
            string filePath = FindFileCaseInsensitive(own.Directory, PagesDbfFileName);
            if (filePath == null)
            {
                return new List<PagesRowInfo>();
            }

            pagesPresent = true;
            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                throw TopologyToolArguments.Validation(
                    "Table 'PAGES.DBF' in Project '" + own.Name + "' is not a readable dBASE III file: " + ex.Message
                    + "; page creation was refused because the PAGES row existence check would be unreliable.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", own.Name },
                        { "dbf_file", Path.GetFileName(filePath) },
                        { "reason", "pages_table_unreadable" },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message, "dbf_file")) }
                    }));
            }

            var rows = new List<PagesRowInfo>();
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

                rows.Add(new PagesRowInfo
                {
                    Name = name,
                    Template = FieldString(record.Values, "PAGE_INCL"),
                    Title = FieldString(record.Values, "TITLE"),
                    Alias = FieldString(record.Values, "ALIAS")
                });
            }

            return rows;
        }

        private sealed class SymbolRowInfo
        {
            public string Type;
            public string Project;
            public string Library;
            public string SymbolName;
        }

        private sealed class LoadedSymbolTable
        {
            public string FilePath;
            public string ActualFileName;
            public List<SymbolRowInfo> Rows;
        }

        private bool TryLoadSymbolRows(ChainProject project, List<string> warnings, out LoadedSymbolTable loaded)
        {
            loaded = null;
            string filePath = FindFileCaseInsensitive(project.Directory, SymbolDbfFileName);
            if (filePath == null)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: Project '" + project.Name
                        + "' has no SYMBOL.DBF; its Symbols were skipped.");
                }

                return false;
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: Project '" + project.Name
                        + "' SYMBOL.DBF is not readable (" + ex.Message + "); its Symbols were skipped.");
                }

                return false;
            }

            if (table.FindField("SYMBOLNAME") == null)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: Project '" + project.Name
                        + "' SYMBOL.DBF has no SYMBOLNAME field; its Symbols were skipped.");
                }

                return false;
            }

            var rows = new List<SymbolRowInfo>();
            foreach (DbfRecord record in table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string symbolName = FieldString(record.Values, "SYMBOLNAME");
                if (symbolName.Length == 0)
                {
                    continue;
                }

                rows.Add(new SymbolRowInfo
                {
                    Type = FieldString(record.Values, "TYPE"),
                    Project = FieldString(record.Values, "PROJECT"),
                    Library = FieldString(record.Values, "LIBRARY"),
                    SymbolName = symbolName
                });
            }

            loaded = new LoadedSymbolTable
            {
                FilePath = filePath,
                ActualFileName = Path.GetFileName(filePath),
                Rows = rows
            };
            return true;
        }

        // ------------------------------------------------------------------
        // Stamps / fingerprints (Genie cache validation)
        // ------------------------------------------------------------------

        private static string FileStamp(string filePath)
        {
            if (filePath == null || !File.Exists(filePath))
            {
                return "missing";
            }

            var info = new FileInfo(filePath);
            return info.Length.ToString(CultureInfo.InvariantCulture)
                + ":" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }

        private static string ChainFingerprint(ChainResult chain)
        {
            var parts = new List<string>();
            foreach (ChainProject project in chain.Projects)
            {
                string includePath = FindFileCaseInsensitive(project.Directory, IncludeDbfFileName);
                parts.Add(project.Name + "|" + (project.Directory ?? string.Empty) + "|" + FileStamp(includePath));
            }

            return string.Join(";", parts);
        }

        private static string FindLibraryFileName(ChainResult chain, string sourceProject, string libraryName)
        {
            if (string.IsNullOrWhiteSpace(sourceProject) || string.IsNullOrWhiteSpace(libraryName))
            {
                return null;
            }

            ChainProject project = chain.Projects.FirstOrDefault(p =>
                string.Equals(p.Name, sourceProject.Trim(), StringComparison.OrdinalIgnoreCase));
            if (project == null)
            {
                return null;
            }

            string candidate = FindFileCaseInsensitive(project.Directory, libraryName);
            if (candidate != null)
            {
                return Path.GetFileName(candidate);
            }

            foreach (string extension in new[] { ".ctl", ".ctm", ".ctt" })
            {
                candidate = FindFileCaseInsensitive(project.Directory, libraryName.Trim() + extension);
                if (candidate != null)
                {
                    return Path.GetFileName(candidate);
                }
            }

            return null;
        }

        private static string SourceStampFor(ChainResult chain, string sourceProject, string libraryName)
        {
            if (string.IsNullOrWhiteSpace(sourceProject) || string.IsNullOrWhiteSpace(libraryName))
            {
                return null;
            }

            ChainProject project = chain.Projects.FirstOrDefault(p =>
                string.Equals(p.Name, sourceProject.Trim(), StringComparison.OrdinalIgnoreCase));
            if (project == null)
            {
                return "unresolved-project";
            }

            string fileName = FindLibraryFileName(chain, sourceProject, libraryName);
            if (fileName == null)
            {
                return "missing";
            }

            return FileStamp(Path.Combine(project.Directory, fileName));
        }

        // ------------------------------------------------------------------
        // Validation helpers
        // ------------------------------------------------------------------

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

        /// <summary>
        /// Page identity validation mirroring project names: a page name
        /// is a single segment that must also be a legal <c>.ctg</c>
        /// file stem (it becomes one) and fit the 64-byte PAGES NAME
        /// field in system ANSI.
        /// </summary>
        private static void ValidatePageName(string projectName, string pageName, string argumentName = "page_name")
        {
            List<object> issues = new List<object>();
            string name = pageName ?? string.Empty;

            if (!CitectHostEnvironment.IsSinglePathSegment(name))
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument '" + argumentName + "' must be a single Graphics Page name without path separators.", argumentName));
            }

            bool illegal = false;
            foreach (char c in name)
            {
                if (c < 32 || Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0)
                {
                    illegal = true;
                    break;
                }
            }

            if (illegal)
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument '" + argumentName + "' contains a character that is illegal in a Windows/Citect Graphics Page name (it becomes a .ctg file stem).", argumentName));
            }

            if (name.EndsWith(".", StringComparison.Ordinal))
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument '" + argumentName + "' must not end with a dot.", argumentName));
            }

            string stem = name.Split('.')[0].Trim();
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            foreach (string candidate in reserved)
            {
                if (string.Equals(stem, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument '" + argumentName + "' is a reserved Windows device name.", argumentName));
                    break;
                }
            }

            try
            {
                byte[] encoded = DbfTableFile.TextEncoding.GetBytes(name);
                if (encoded.Length > 64)
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument '" + argumentName + "' is " + encoded.Length + " byte(s) in system ANSI but the PAGES.DBF NAME field width is 64.", argumentName));
                }
            }
            catch (EncoderFallbackException)
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument '" + argumentName + "' contains a character that cannot be encoded in system ANSI (CP1252).", argumentName));
            }

            if (issues.Count > 0)
            {
                var details = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { argumentName, pageName },
                    { "issues", issues }
                };
                if (!string.Equals(argumentName, "page_name", StringComparison.Ordinal))
                {
                    details["page_name"] = pageName;
                }

                throw TopologyToolArguments.Validation(
                    "Argument '" + argumentName + "' is not a legal Citect Graphics Page name.",
                    TopologyToolArguments.DetailsWithIssues(details));
            }
        }

        private static void ParseLimitOffset(IReadOnlyDictionary<string, object> arguments, out int limit, out int offset)
        {
            limit = TopologyToolArguments.GetInt(arguments, "limit", DefaultLimit);
            offset = TopologyToolArguments.GetInt(arguments, "offset", 0);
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
                        { "issues", issues }
                    }));
            }

            if (limit > MaxLimit)
            {
                limit = MaxLimit;
            }
        }

        // ------------------------------------------------------------------
        // Guards, lock, backup (create path; no Studio Lockout — see class remarks)
        // ------------------------------------------------------------------

        private IGraphicsBuilderBridge RequireBridge()
        {
            if (_context == null || _context.GraphicsBuilder == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics tools require a Graphics Builder bridge, which is not configured.");
            }

            return _context.GraphicsBuilder;
        }

        private void ThrowIfSystemProject(string projectName)
        {
            if (!SystemProjectClassifier.IsSystemProject(projectName))
            {
                return;
            }

            SystemProjectClassification hitKind = SystemProjectClassifier.Classify(projectName);
            throw new ToolException(
                ToolErrorCode.SystemProjectReadonly,
                "Project '" + projectName + "' is a System Project and is read-only.",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "reason", "system_project" },
                    { "classifier_hit", hitKind == SystemProjectClassification.ShippedName ? "shipped_name" : "include_suffix" }
                });
        }

        private ProjectWriteLock AcquireCreateLockOnlyOrThrow(string projectName)
        {
            // NOTE: no Studio Lockout here by design — page creation is a
            // Graphics Builder session operation, not a DBF write.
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

        // ------------------------------------------------------------------
        // Ticket #26 lifecycle helpers (page-owned pair, DBF swap, indexes)
        // ------------------------------------------------------------------

        private sealed class PageOwnedFile
        {
            public string FilePath;
            public string FileName;
            public string Extension;
        }

        /// <summary>
        /// The page-owned file set for one page identity (ADR 0015
        /// Lane B): `&lt;page&gt;.ctg` + `&lt;page&gt;.ctF` with a
        /// case-insensitive stem match. Nothing else is ever returned —
        /// shared `.ctf` faceplates of other pages and `.rdb` runtime
        /// files cannot match another page's stem here and are never
        /// candidates for backup or deletion.
        /// </summary>
        private static List<PageOwnedFile> FindPageOwnedFiles(string projectDirectory, string pageName)
        {
            var files = new List<PageOwnedFile>();
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return files;
            }

            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                string extension = Path.GetExtension(file);
                if (!string.Equals(extension, ".ctg", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(extension, ".ctf", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.Equals(Path.GetFileNameWithoutExtension(file), pageName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                files.Add(new PageOwnedFile
                {
                    FilePath = file,
                    FileName = Path.GetFileName(file),
                    Extension = extension
                });
            }

            files.Sort(delegate (PageOwnedFile left, PageOwnedFile right)
            {
                int byKind = string.Equals(left.Extension, ".ctg", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                int byKindRight = string.Equals(right.Extension, ".ctg", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                int byRank = byKind.CompareTo(byKindRight);
                return byRank != 0
                    ? byRank
                    : string.Compare(left.FileName, right.FileName, StringComparison.OrdinalIgnoreCase);
            });
            return files;
        }

        /// <summary>
        /// Snapshot Backups the already-discovered page-owned files
        /// into the `pages\` contract directory, pruning per source
        /// file, all under the caller's single operation_id.
        /// </summary>
        private void BackupPageOwnedFiles(
            ChainProject own,
            List<PageOwnedFile> ownedFiles,
            string operationId,
            string operationTimestamp,
            List<string> backups)
        {
            string pagesDirectory = Path.Combine(
                ResolveBackupsRoot(), own.Name.Trim(), SnapshotBackupStore.PagesDirectoryName);
            foreach (PageOwnedFile owned in ownedFiles)
            {
                string candidate = SnapshotBackupStore.CopySnapshot(
                    owned.FilePath, pagesDirectory, owned.FileName, operationId, operationTimestamp);
                SnapshotBackupStore.PruneSource(pagesDirectory, owned.FileName);
                backups.Add(candidate);
            }
        }

        /// <summary>
        /// Loads the own-Project PAGES table for mutation. A present
        /// but unreadable PAGES.DBF (or one without a NAME field)
        /// refuses with `validation_failed` — row state must be known
        /// before any file is deleted. An absent PAGES.DBF loads as
        /// null (orphan-file-only deletes still proceed file-side).
        /// </summary>
        private bool TryLoadOwnPagesStrict(ChainProject own, out LoadedPages loaded)
        {
            LoadedPages result;
            if (TryLoadPagesRows(own, null, out result))
            {
                loaded = result;
                return true;
            }

            string filePath = FindFileCaseInsensitive(own.Directory, PagesDbfFileName);
            if (filePath != null)
            {
                throw TopologyToolArguments.Validation(
                    "Table 'PAGES.DBF' in Project '" + own.Name + "' is not a readable dBASE III file with a NAME field; page deletion was refused because the PAGES row state would be unreliable.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", own.Name },
                        { "dbf_file", Path.GetFileName(filePath) },
                        { "reason", "pages_table_unreadable" },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "PAGES.DBF could not be read (missing NAME field or malformed dBASE III).", "dbf_file"))
                        }
                    }));
            }

            loaded = null;
            return false;
        }

        /// <summary>Logically deletes every live PAGES row for the page (dBASE deletion flag) and returns the count.</summary>
        private static int LogicallyDeletePagesRows(LoadedPages loaded, string pageName)
        {
            int removed = 0;
            foreach (DbfRecord record in loaded.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, "NAME");
                if (!string.Equals(name, pageName, StringComparison.OrdinalIgnoreCase) || name.Length == 0)
                {
                    continue;
                }

                byte[] raw = (byte[])record.RawBytes.Clone();
                DbfTableFile.SetRecordDeleted(raw, true);
                record.RawBytes = raw;
                record.IsDeleted = true;
                removed++;
            }

            if (removed > 0 && loaded.Rows != null)
            {
                loaded.Rows.RemoveAll(r => string.Equals(r.Name, pageName, StringComparison.OrdinalIgnoreCase));
            }

            return removed;
        }

        /// <summary>Atomic PAGES.DBF swap (temp file + File.Replace), mirroring the Core DBF writers.</summary>
        private static void WritePagesTableAtomically(LoadedPages loaded, string projectDirectory)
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

        private static List<string> DeleteStaleNdx(string projectDirectory, string stem)
        {
            var deleted = new List<string>();
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory)
                || string.IsNullOrWhiteSpace(stem))
            {
                return deleted;
            }

            string expected = stem + ".ndx";
            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetFileName(file), expected, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                    deleted.Add(Path.GetFileName(file));
                }
            }

            return deleted;
        }

        /// <summary>
        /// Post-delete index freshness (ticket #26): stale `pages.NDX`
        /// (only when the PAGES row set changed) and stale
        /// `pgdynobj.NDX` are deleted first — a stale index is never
        /// left pointing at the deleted page — then rebuilt through
        /// the vendor ReIndex seam (`pages`-&gt;`NAME` already mapped;
        /// `pgdynobj`-&gt;`PAGE` probe-proven, see ProjectIndexHelper).
        /// Every outcome is recorded in warnings: rebuilt, removed
        /// without a rebuilder, or rebuild-failed (Builder rebuilds
        /// `pgdynobj.NDX` on open; pack rebuilds `pages.NDX`).
        /// `pgdynobj.DBF` rows themselves are not touched by the
        /// fallback (only its index freshness is owned here).
        /// </summary>
        private void HandleIndexesAfterDelete(
            ChainProject own,
            LoadedPages pagesLoaded,
            bool pagesRowDeleted,
            List<string> warnings)
        {
            var requests = new List<IndexRebuildRequest>();
            IProjectIndexRebuilder rebuilder = _context != null ? _context.IndexRebuilder : null;

            if (pagesRowDeleted && pagesLoaded != null)
            {
                DeleteStaleNdx(own.Directory, Path.GetFileNameWithoutExtension(pagesLoaded.ActualFileName));
                string keyColumn;
                if (rebuilder != null && ProjectIndexHelper.TryGetKeyColumn("pages", out keyColumn))
                {
                    requests.Add(new IndexRebuildRequest(pagesLoaded.ActualFileName, keyColumn));
                }
                else
                {
                    warnings.Add("pages_index_removed: stale pages.NDX was removed after the PAGES row deletion and was not rebuilt"
                        + (rebuilder == null ? " (no index rebuilder configured)" : " (no known ReIndex key column)")
                        + "; pack_project rebuilds it.");
                }
            }

            string pgdynobjPath = FindFileCaseInsensitive(own.Directory, "pgdynobj.DBF");
            if (pgdynobjPath != null)
            {
                DeleteStaleNdx(own.Directory, "pgdynobj");
                string keyColumn;
                if (rebuilder != null && ProjectIndexHelper.TryGetKeyColumn("pgdynobj", out keyColumn))
                {
                    requests.Add(new IndexRebuildRequest(Path.GetFileName(pgdynobjPath), keyColumn));
                }
                else
                {
                    warnings.Add("pgdynobj_index_removed: stale pgdynobj.NDX was removed after the page deletion and was not rebuilt"
                        + (rebuilder == null ? " (no index rebuilder configured)" : " (no known ReIndex key column)")
                        + "; Graphics Builder rebuilds it on open.");
                }
            }
            else if (DeleteStaleNdx(own.Directory, "pgdynobj").Count > 0)
            {
                warnings.Add("pgdynobj_index_removed: stale pgdynobj.NDX had no pgdynobj.DBF beside it and was removed; Graphics Builder rebuilds it on open.");
            }

            if (requests.Count == 0 || rebuilder == null)
            {
                return;
            }

            IndexRebuildResult result;
            try
            {
                result = rebuilder.RebuildIndexes(own.Directory, requests);
            }
            catch (Exception ex)
            {
                foreach (IndexRebuildRequest request in requests)
                {
                    warnings.Add("index_rebuild_failed: '" + request.DbfFileName + "' rebuild threw (" + ex.Message
                        + "); the stale index was removed and will be rebuilt on next Builder open/pack.");
                }

                return;
            }

            if (result == null)
            {
                return;
            }

            foreach (string rebuilt in result.RebuiltIndexes)
            {
                warnings.Add("index_rebuilt: '" + rebuilt + "' was rebuilt after the page deletion.");
            }

            foreach (IndexRebuildFailure failure in result.Failures)
            {
                warnings.Add("index_rebuild_failed: '" + failure.DbfFileName + "' (" + failure.Reason
                    + "); the stale index was removed and will be rebuilt on next Builder open/pack.");
            }
        }

        private void ThrowIfStudioLockout(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Page writes require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectStudioRunning())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; Graphics Page deletion is blocked (Studio Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "studio_running" }
                    });
            }
        }

        /// <summary>
        /// Studio Lockout for the scoped <c>set_as_startup:true</c> lane
        /// (ticket #59, ADR-0022): checked before any Builder contact so a
        /// running Studio never leaves a half-created page without its
        /// <c>param.dbf</c> startup wiring.
        /// </summary>
        private void ThrowIfStudioLockoutForStartup(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Page writes require a host environment, which is not configured.");
            }

            // Ticket #61 live refinement: a bound Graphics Builder session
            // always carries its own CitectIDE Project Editor companion
            // (parent CtDraw32; closing/killing it kills the Builder), so
            // only an INDEPENDENT Studio session blocks this scoped lane.
            // The bridge-launched flow already wrote param.dbf with such a
            // companion alive inside the same call (#59 accepted behavior).
            if (_context.HostEnvironment.IsCitectStudioRunningOutsideGraphicsBuilder())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; creating a Graphics Page with set_as_startup:true is blocked (Studio Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "studio_running" },
                        { "set_as_startup", true }
                    });
            }
        }

        /// <summary>Runtime Lockout companion to <see cref="ThrowIfStudioLockoutForStartup"/>.</summary>
        private void ThrowIfRuntimeLockoutForStartup(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Page writes require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; creating a Graphics Page with set_as_startup:true is blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" },
                        { "set_as_startup", true }
                    });
            }
        }

        private void ThrowIfRuntimeLockout(string projectName)
        {
            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; Graphics Page deletion is blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" }
                    });
            }
        }

        /// <summary>
        /// Delete guard pipeline: System block -&gt; Studio Lockout -&gt;
        /// Runtime Lockout -&gt; per-Project write lock (the Core DBF
        /// write order). Delete is a Core file+DBF mutation, unlike
        /// the Builder-mediated create/copy lanes.
        /// </summary>
        private ProjectWriteLock AcquireDeleteLockOrThrow(string projectName)
        {
            ThrowIfSystemProject(projectName);
            ThrowIfStudioLockout(projectName);
            ThrowIfRuntimeLockout(projectName);
            return AcquireCreateLockOnlyOrThrow(projectName);
        }

        private string BackupPagesDbf(ChainProject own, string operationId, string operationTimestamp, List<string> warnings)
        {
            string filePath = FindFileCaseInsensitive(own.Directory, PagesDbfFileName);
            if (filePath == null)
            {
                warnings.Add("pages_dbf_missing: Project '" + own.Name
                    + "' has no PAGES.DBF; no Snapshot Backup of PAGES.DBF was taken before creation.");
                return null;
            }

            string backupDirectory = Path.Combine(ResolveBackupsRoot(), own.Name.Trim());
            string candidate = SnapshotBackupStore.CopySnapshot(
                filePath, backupDirectory, Path.GetFileName(filePath), operationId, operationTimestamp);
            SnapshotBackupStore.PruneSource(backupDirectory, Path.GetFileName(filePath));
            return candidate;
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

        // ------------------------------------------------------------------
        // Include chain (adapted from the Variable Tag / Project services:
        // DFS pre-order, own Project first, visited set for diamonds,
        // stack for cycles; broken links warn, never fail the read)
        // ------------------------------------------------------------------

        private sealed class ChainProject
        {
            public string Name;
            public string Directory;
            public int SearchOrder;
            public bool IsOwn;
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
