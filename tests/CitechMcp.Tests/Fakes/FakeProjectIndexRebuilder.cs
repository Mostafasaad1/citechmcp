using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Build;

namespace CitechMcp.Tests.Fakes
{
    /// <summary>
    /// Scripted <see cref="IProjectIndexRebuilder"/> for pack tests
    /// (ADR 0011): records every request, optionally recreates dummy
    /// <c>.ndx</c> stub files, and simulates per-table failure or a
    /// missing vendor exe. No real process is launched.
    /// </summary>
    public sealed class FakeProjectIndexRebuilder : IProjectIndexRebuilder
    {
        /// <summary>Every invocation's requests, in call order.</summary>
        public List<IndexRebuildRequest> Requests { get; } = new List<IndexRebuildRequest>();

        /// <summary>DBF file names (case-insensitive) that must fail.</summary>
        public HashSet<string> FailForDbfFiles { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Simulates a missing vendor executable for every request.</summary>
        public bool SimulateMissingExe { get; set; }

        /// <summary>When true (default), successful rebuilds write a dummy .ndx stub.</summary>
        public bool CreateIndexFiles { get; set; } = true;

        public IndexRebuildResult RebuildIndexes(string projectDirectory, IReadOnlyList<IndexRebuildRequest> requests)
        {
            var result = new IndexRebuildResult();
            Requests.AddRange(requests);
            foreach (IndexRebuildRequest request in requests)
            {
                if (SimulateMissingExe)
                {
                    result.Failures.Add(new IndexRebuildFailure(
                        request.DbfFileName, "ReIndex.exe not found at '<fake>'."));
                    continue;
                }

                if (FailForDbfFiles.Contains(request.DbfFileName))
                {
                    result.Failures.Add(new IndexRebuildFailure(
                        request.DbfFileName, "fake rebuild failure (exit 5)."));
                    continue;
                }

                string ndxName = Path.ChangeExtension(request.DbfFileName, ".NDX");
                if (CreateIndexFiles)
                {
                    File.WriteAllBytes(
                        Path.Combine(projectDirectory, ndxName), new byte[1024]);
                }

                result.RebuiltIndexes.Add(ndxName);
            }

            return result;
        }
    }
}
