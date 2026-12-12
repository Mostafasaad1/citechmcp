using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// One catalogued graphics-library object (ADR-0019 Spike B kinds):
    /// <c>kind</c> is the extension truth of its source file —
    /// <c>.ctt</c> → <c>template</c>, <c>.ctm</c> → <c>super_genie</c>,
    /// <c>.ctl</c> → <c>symbol</c>, and live <c>SYMBOL.DBF</c> rows →
    /// <c>symbol</c>. <see cref="Library"/> is the library file stem
    /// and <see cref="LibraryFile"/> the file name with extension
    /// (null for a <c>SYMBOL.DBF</c> row with no matching library file
    /// on disk). The <c>Symbol*</c> fields carry the stored
    /// <c>SYMBOL.DBF</c> values for DBF-sourced entries only.
    /// </summary>
    public sealed class GraphicsCatalogEntry
    {
        public string Kind { get; set; }

        public string Name { get; set; }

        public string Library { get; set; }

        public string LibraryFile { get; set; }

        public string SourceProject { get; set; }

        public int SearchOrder { get; set; }

        public bool FromSymbolDbf { get; set; }

        public string SymbolType { get; set; }

        public string SymbolProject { get; set; }

        public string SymbolName { get; set; }

        public Dictionary<string, object> ToDictionary(bool includePreview)
        {
            var entry = new Dictionary<string, object>
            {
                { "kind", Kind },
                { "name", Name },
                { "library", Library },
                { "library_file", LibraryFile },
                { "file_name", LibraryFile },
                { "source_project", SourceProject },
                { "search_order", SearchOrder }
            };
            if (FromSymbolDbf)
            {
                entry["type"] = SymbolType;
                entry["project"] = SymbolProject;
                entry["symbol_name"] = SymbolName;
            }

            if (includePreview)
            {
                // The metadata catalog captures no preview bytes; the
                // key is present (null) only when a preview was asked for.
                entry["preview"] = null;
            }

            return entry;
        }
    }

    /// <summary>
    /// An immutable-by-convention catalog snapshot for one
    /// <c>(project_name, include_chain_fingerprint)</c> pair: every
    /// live <b>Symbol</b>/<b>Super Genie</b>/<b>Template</b> across the
    /// recursive <b>Include</b> chain in DFS order (own <b>Project</b>
    /// first), the chain project names behind it, and any warnings
    /// raised while building it (so a cache hit reports the same
    /// warnings a fresh build would).
    /// </summary>
    public sealed class GraphicsLibraryCatalog
    {
        public string ProjectName { get; set; }

        public string Fingerprint { get; set; }

        public List<GraphicsCatalogEntry> Entries { get; set; }

        public List<string> ChainProjects { get; set; }

        public List<string> Warnings { get; set; }

        /// <summary>
        /// True when any library file failed to open while building this
        /// snapshot (transient lock/sharing violation). Degraded
        /// catalogs must not be cached, so a transient lock never
        /// permanently poisons the session cache with missing entries.
        /// </summary>
        public bool HasReadFailures { get; set; }
    }

    /// <summary>
    /// Memory-only graphics library catalog cache (ticket #39,
    /// ADR-0019): lives on the per-process
    /// <see cref="CitechMcp.Core.Tools.ToolContext"/> and is never
    /// persisted. Keys are
    /// <c>(project_name, include_chain_fingerprint)</c> where the
    /// fingerprint covers, per chain project, the project name and
    /// directory, the <c>INCLUDE.DBF</c> and <c>SYMBOL.DBF</c> stamps,
    /// and the sorted <c>file:length:lastWriteTimeUtcTicks</c> stamp
    /// of every <c>.ctt</c>/<c>.ctl</c>/<c>.ctm</c> file — so any
    /// library-file creation, deletion, or edit, and any
    /// <c>INCLUDE.DBF</c> change, simply misses and rebuilds. No
    /// Graphics Builder session is ever required to warm or validate
    /// the cache.
    /// </summary>
    public sealed class GraphicsLibraryCatalogCache
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, GraphicsLibraryCatalog> _entries =
            new Dictionary<string, GraphicsLibraryCatalog>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Builds the cache key for a (project, fingerprint) pair.</summary>
        public static string KeyFor(string projectName, string fingerprint)
        {
            return (projectName ?? string.Empty) + "|" + (fingerprint ?? string.Empty);
        }

        public GraphicsLibraryCatalog TryGet(string key)
        {
            lock (_gate)
            {
                GraphicsLibraryCatalog catalog;
                return key != null && _entries.TryGetValue(key, out catalog) ? catalog : null;
            }
        }

        public void Put(string key, GraphicsLibraryCatalog catalog)
        {
            if (key == null || catalog == null)
            {
                return;
            }

            lock (_gate)
            {
                // Evict any superseded fingerprint for the same Project
                // (case-insensitive) so repeated INCLUDE.DBF/library
                // edits don't accumulate stale multi-thousand-entry
                // catalogs in the 32-bit process.
                var superseded = new List<string>();
                foreach (KeyValuePair<string, GraphicsLibraryCatalog> pair in _entries)
                {
                    if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string existingProject = pair.Value != null ? pair.Value.ProjectName : null;
                    string existingFingerprint = pair.Value != null ? pair.Value.Fingerprint : null;
                    bool sameProject;
                    if (!string.IsNullOrWhiteSpace(existingProject) && !string.IsNullOrWhiteSpace(catalog.ProjectName))
                    {
                        sameProject = string.Equals(existingProject, catalog.ProjectName, StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        sameProject = string.Equals(ProjectOfKey(pair.Key), ProjectOfKey(key), StringComparison.OrdinalIgnoreCase);
                    }

                    bool differentFingerprint;
                    if (existingFingerprint != null && catalog.Fingerprint != null)
                    {
                        differentFingerprint = !string.Equals(existingFingerprint, catalog.Fingerprint, StringComparison.Ordinal);
                    }
                    else
                    {
                        differentFingerprint = !string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase);
                    }

                    if (sameProject && differentFingerprint)
                    {
                        superseded.Add(pair.Key);
                    }
                }

                foreach (string staleKey in superseded)
                {
                    _entries.Remove(staleKey);
                }

                _entries[key] = catalog;
            }
        }

        private static string ProjectOfKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return string.Empty;
            }

            int separator = key.IndexOf('|');
            return separator >= 0 ? key.Substring(0, separator) : key;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _entries.Clear();
            }
        }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _entries.Count;
                }
            }
        }
    }
}
