using System;
using System.Collections.Generic;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// A mutation batch failed after at least the attach/page-open phase
    /// (ticket #15, ADR 0008): some operations may already have been
    /// applied to the in-memory page. Carries the applied operation
    /// indexes plus the failure diagnostic so the caller can roll the
    /// page back to its pre-batch <b>Snapshot Backup</b> and report
    /// applied-then-rolled-back operations. Attach/project-mismatch and
    /// modal failures that occur before any operation is applied are
    /// <b>not</b> reported through this type — they propagate as plain
    /// <see cref="ToolException"/>s with their frozen codes and need no
    /// rollback.
    /// </summary>
    public sealed class GraphicsMutationBatchException : Exception
    {
        public GraphicsMutationBatchException(
            IReadOnlyList<int> appliedOperationIndexes,
            int? failedOperationIndex,
            string phase,
            ToolErrorCode failureCode,
            string failureMessage,
            object failureDetails)
            : base(failureMessage)
        {
            AppliedOperationIndexes = appliedOperationIndexes ?? new List<int>();
            FailedOperationIndex = failedOperationIndex;
            Phase = phase ?? "operations";
            FailureCode = failureCode;
            FailureMessage = failureMessage ?? string.Empty;
            FailureDetails = failureDetails;
        }

        /// <summary>Indexes of operations that were applied before the failure (about to be rolled back by the caller).</summary>
        public IReadOnlyList<int> AppliedOperationIndexes { get; }

        /// <summary>Index of the failing operation, or null when the failure happened in the save/verify phase.</summary>
        public int? FailedOperationIndex { get; }

        /// <summary>Failing phase: <c>operations</c>, <c>save</c>, or <c>verify</c>.</summary>
        public string Phase { get; }

        /// <summary>Frozen error code of the underlying failure (for example <c>builder_modal_dialog</c> mid-batch).</summary>
        public ToolErrorCode FailureCode { get; }

        public string FailureMessage { get; }

        public object FailureDetails { get; }
    }
}
