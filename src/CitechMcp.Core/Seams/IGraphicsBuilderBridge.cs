using System.Collections.Generic;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Edge seam over <c>CtDraw32.exe</c> Graphics Builder COM automation:
    /// attach/verify, <b>Graphics Page</b> object enumeration and mutation
    /// by <b>AN</b>, <b>Genie</b> schema probing, preview capture,
    /// <c>ProjectCompile</c>/<b>Pack</b>, and modal-dialog detection.
    /// Tests substitute a deterministic in-memory fake (including
    /// simulated modal popups and <b>Compile Diagnostics</b>) so no real
    /// Builder instance is needed offline. No real COM logic lives behind
    /// this interface in the foundation skeleton; the COM spike and the
    /// Graphics Builder bridge ticket fill it in.
    /// </summary>
    public interface IGraphicsBuilderBridge
    {
        /// <summary>
        /// Attach to the running Graphics Builder instance when the target
        /// <b>Project</b> is the one open, or launch it visibly when none
        /// is running. Never terminates a user's Builder instance.
        /// </summary>
        void AttachOrLaunch(string projectName);

        /// <summary>True when the Builder has the named <b>Project</b> open (fails fast on project mismatch).</summary>
        bool VerifyActiveProject(string projectName);

        /// <summary>
        /// True when the Builder shows the named <b>Graphics Page</b>
        /// (page identity is the page <c>NAME</c>, matched case-insensitively)
        /// in the named <b>Project</b>.
        /// </summary>
        bool VerifyActivePage(string projectName, string pageName);

        /// <summary>All objects on the <b>Graphics Page</b>, addressed by <b>AN</b>.</summary>
        IReadOnlyList<GraphicsPageObject> EnumeratePageObjects(string projectName, string pageName);

        /// <summary>Apply one fail-fast mutation and return the affected object.</summary>
        GraphicsPageObject ApplyMutation(string projectName, string pageName, GraphicsPageMutation mutation);

        /// <summary>Probe a <b>Genie</b>'s exact substitution parameters via a disposable scratch page.</summary>
        GenieSchema ProbeGenieSchema(string projectName, string genieName);

        /// <summary>Capture a visual preview image of the <b>Graphics Page</b> as encoded bytes.</summary>
        byte[] CapturePreview(string projectName, string pageName);

        /// <summary>Run <c>ProjectCompile</c> and return the parsed <b>Compile Report</b>.</summary>
        CompileReport ProjectCompile(string projectName);

        /// <summary>Run <b>Pack</b>: remove logically deleted records and rebuild clean indexes.</summary>
        void PackProject(string projectName);

        /// <summary>
        /// Reload the named <b>Graphics Page</b> from disk into the Builder
        /// session (page identity is the page <c>NAME</c>, matched
        /// case-insensitively): attach-verify the named <b>Project</b>, then
        /// re-open the page so the in-memory page reflects the on-disk
        /// <c>.ctg</c> file. Used by page <b>Snapshot Backup</b> restore
        /// after the file swap; modal/project-mismatch failures propagate
        /// with their frozen <c>builder_*</c> codes.
        /// </summary>
        void ReloadGraphicsPage(string projectName, string pageName);

        /// <summary>The blocking modal dialog currently shown by Graphics Builder, or null when none is present.</summary>
        ModalDialogInfo DetectModalDialog();
    }
}
