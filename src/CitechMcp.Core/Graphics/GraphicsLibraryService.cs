using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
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
    /// <b>Studio Lockout</b>: it is a Graphics Builder session
    /// operation, not a configuration-table write (Studio Lockout
    /// guards DBF writes only). It still enforces the System Project
    /// block, the per-Project write lock, the no-overwrite identity
    /// rule, and a <b>Snapshot Backup</b> of <c>PAGES.DBF</c> first.
    /// </summary>
    public sealed class GraphicsLibraryService
    {
        private const int DefaultLimit = 500;
        private const int MaxLimit = 5000;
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
        /// class/type, and the properties the bridge DTO carries.
        /// Mismatch/modal failures propagate from the bridge.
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

            var objectList = new List<object>();
            foreach (GraphicsPageObject obj in objects)
            {
                objectList.Add(new Dictionary<string, object>
                {
                    { "an", obj.AnimationNumber },
                    { "animation_number", obj.AnimationNumber },
                    { "object_type", obj.ObjectType },
                    { "class", obj.ObjectType }
                });
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "page_name", identity.Name },
                { "page", identity.ToDictionary() },
                { "objects", objectList },
                { "object_count", objectList.Count }
            };
            return ToolResult.Success(data, warnings);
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
                { "capture_source", string.IsNullOrEmpty(captureSource) ? "unknown" : captureSource }
            };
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
        /// (orphans included, case-insensitive; no overwrite in V1).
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

            ThrowIfSystemProject(projectName);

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
                if (hasRow || hasFile)
                {
                    throw TopologyToolArguments.Validation(
                        "Graphics Page '" + pageName + "' already exists in Project '" + own.Name
                        + "' (live PAGES row: " + hasRow + "; .ctg file: " + hasFile + "); creation was refused (no overwrite in V1).",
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
                    { "verified_via", verifiedVia }
                };
                return ToolResult.Success(data, warnings);
            }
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
        private static void ValidatePageName(string projectName, string pageName)
        {
            List<object> issues = new List<object>();
            string name = pageName ?? string.Empty;

            if (!CitectHostEnvironment.IsSinglePathSegment(name))
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'page_name' must be a single Graphics Page name without path separators.", "page_name"));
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
                    "Argument 'page_name' contains a character that is illegal in a Windows/Citect Graphics Page name (it becomes a .ctg file stem).", "page_name"));
            }

            if (name.EndsWith(".", StringComparison.Ordinal))
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'page_name' must not end with a dot.", "page_name"));
            }

            string stem = name.Split('.')[0].Trim();
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            foreach (string candidate in reserved)
            {
                if (string.Equals(stem, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'page_name' is a reserved Windows device name.", "page_name"));
                    break;
                }
            }

            try
            {
                byte[] encoded = DbfTableFile.TextEncoding.GetBytes(name);
                if (encoded.Length > 64)
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'page_name' is " + encoded.Length + " byte(s) in system ANSI but the PAGES.DBF NAME field width is 64.", "page_name"));
                }
            }
            catch (EncoderFallbackException)
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'page_name' contains a character that cannot be encoded in system ANSI (CP1252).", "page_name"));
            }

            if (issues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'page_name' is not a legal Citect Graphics Page name.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "page_name", pageName },
                        { "issues", issues }
                    }));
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
