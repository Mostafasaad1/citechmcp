using System;
using System.Collections.Generic;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// One cached <b>Genie</b> probe: the schema plus the validation
    /// fingerprint it was probed under (resolved source library, source
    /// file stamp, and <b>Include</b>-chain fingerprint). A later probe
    /// reuses the entry only when every fingerprint component still
    /// matches, so any source-file or chain change re-probes.
    /// </summary>
    public sealed class GenieSchemaCacheEntry
    {
        public GenieSchema Schema { get; set; }

        /// <summary><c>sourceProject|library|genie</c> the schema resolved under (when known).</summary>
        public string ResolvedKey { get; set; }

        /// <summary>Size + last-write stamp of the resolved source library file at probe time.</summary>
        public string SourceStamp { get; set; }

        /// <summary>Fingerprint of the requested <b>Project</b>'s <b>Include</b> chain at probe time.</summary>
        public string ChainFingerprint { get; set; }
    }

    /// <summary>
    /// Memory-only <b>Genie</b> schema cache (spec story 28, ticket #14):
    /// lives on the per-process <see cref="CitechMcp.Core.Tools.ToolContext"/>
    /// and is never persisted. Keys are
    /// <c>(project, genie, library argument)</c> case-insensitively;
    /// entries validate against the resolved source
    /// <c>(source project + library + genie)</c>, the source file stamp
    /// (size + mtime), and an <b>Include</b>-chain fingerprint (chain
    /// projects plus each <c>INCLUDE.DBF</c> stamp), so edits to the
    /// source library or to the chain invalidate transparently.
    /// </summary>
    public sealed class GenieSchemaCache
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, GenieSchemaCacheEntry> _entries =
            new Dictionary<string, GenieSchemaCacheEntry>(StringComparer.OrdinalIgnoreCase);

        public GenieSchemaCacheEntry TryGet(string key)
        {
            lock (_gate)
            {
                GenieSchemaCacheEntry entry;
                return key != null && _entries.TryGetValue(key, out entry) ? entry : null;
            }
        }

        public void Put(string key, GenieSchemaCacheEntry entry)
        {
            if (key == null || entry == null)
            {
                return;
            }

            lock (_gate)
            {
                _entries[key] = entry;
            }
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
