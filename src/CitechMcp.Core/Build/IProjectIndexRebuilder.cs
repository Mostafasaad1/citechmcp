using System.Collections.Generic;

namespace CitechMcp.Core.Build
{
    /// <summary>
    /// One table-index rebuild request: the DBF file name (bare file name
    /// inside the Project directory) and the key column the vendor
    /// indexer builds the <c>.ndx</c> on (ADR 0011: vendor
    /// <c>ReIndex.exe iniPath filename column</c>).
    /// </summary>
    public sealed class IndexRebuildRequest
    {
        public IndexRebuildRequest(string dbfFileName, string keyColumn)
        {
            DbfFileName = dbfFileName;
            KeyColumn = keyColumn;
        }

        public string DbfFileName { get; }

        public string KeyColumn { get; }
    }

    /// <summary>One failed index rebuild (file name + human-readable reason).</summary>
    public sealed class IndexRebuildFailure
    {
        public IndexRebuildFailure(string dbfFileName, string reason)
        {
            DbfFileName = dbfFileName;
            Reason = reason;
        }

        public string DbfFileName { get; }

        public string Reason { get; }
    }

    /// <summary>
    /// Outcome of a rebuild batch: <c>.ndx</c> file names recreated and
    /// per-table failures. Failures are data, not exceptions — native
    /// pack reports them as warnings (compile then surfaces any missing
    /// index structurally as F4019, ADR 0010/0011).
    /// </summary>
    public sealed class IndexRebuildResult
    {
        public List<string> RebuiltIndexes { get; } = new List<string>();

        public List<IndexRebuildFailure> Failures { get; } = new List<IndexRebuildFailure>();
    }

    /// <summary>
    /// Core-internal seam over vendor index rebuilding (ADR 0011). The
    /// production implementation lives in the Server project and launches
    /// the resolved vendor <c>ReIndex.exe</c> per table; tests substitute
    /// a fake that records requests and can simulate failure. Keeps the
    /// two-seam architecture: Core stays process-free.
    /// </summary>
    public interface IProjectIndexRebuilder
    {
        IndexRebuildResult RebuildIndexes(string projectDirectory, IReadOnlyList<IndexRebuildRequest> requests);
    }
}
