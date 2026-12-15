namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Outcome of an explicit Graphics Builder project selection
    /// (Issue #82, ADR-0025 Probe 3; extends ADR-0009): the bridge
    /// invoked <c>ProjectSelect</c> at most once and verified the
    /// <c>ProjectSelected</c> readback afterwards — the COM return
    /// value is never trusted. <see cref="Switched"/> is false when
    /// Builder already had the target selected (no
    /// <c>ProjectSelect</c> call was needed). A failed switch does
    /// not return this DTO: the bridge throws
    /// <c>builder_project_mismatch</c> with before/after evidence.
    /// </summary>
    public sealed class BuilderProjectSelectionResult
    {
        /// <summary>Registry project name the caller asked to select.</summary>
        public string SelectedProject { get; set; }

        /// <summary><c>ProjectSelected</c> readback captured before any switch attempt (null when Builder reported none).</summary>
        public string PreviousProject { get; set; }

        /// <summary>True when <c>ProjectSelect</c> was invoked and the readback moved to the target; false when already selected.</summary>
        public bool Switched { get; set; }

        /// <summary>Final <c>ProjectSelected</c> readback (registry name or PROJECT.CIT internal name, case-insensitive match).</summary>
        public string ProjectSelectedReadback { get; set; }

        /// <summary>Expected PROJECT.CIT internal name when readable; null otherwise.</summary>
        public string ExpectedInternalName { get; set; }
    }
}
