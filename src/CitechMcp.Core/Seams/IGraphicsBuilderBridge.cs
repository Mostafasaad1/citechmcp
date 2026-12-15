using System.Collections.Generic;
using CitechMcp.Core.Graphics;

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

        /// <summary>
        /// Apply a fail-fast mutation batch to the named <b>Graphics
        /// Page</b> (ticket #15, ADR 0008): attach-verify the named
        /// **Project**, open the page, execute each operation
        /// sequentially on the STA queue, save once with <c>PageSave</c>,
        /// then verify by re-enumeration (placed/set **AN**s present,
        /// deleted **AN**s absent). Attach/mismatch and pre-batch modal
        /// failures propagate as plain <see cref="ToolException"/>s;
        /// failures after operations begin raise
        /// <see cref="GraphicsMutationBatchException"/> carrying the
        /// applied indexes so the caller can roll back to the pre-batch
        /// **Snapshot Backup**.
        /// </summary>
        GraphicsMutationBatchResult ApplyMutationBatch(string projectName, string pageName, IReadOnlyList<GraphicsPageMutation> mutations);

        /// <summary>Probe a <b>Genie</b>'s exact substitution parameters via a disposable scratch page.</summary>
        GenieSchema ProbeGenieSchema(string projectName, string genieName);

        /// <summary>
        /// Probe a <b>Genie</b>'s substitution parameters, optionally
        /// restricted to one library (stem). When
        /// <paramref name="libraryName"/> is null the whole **Include**
        /// chain is searched in chain order; the returned schema carries
        /// the resolved library/source **Project** when known. Mismatch
        /// and modal failures propagate with their frozen codes.
        /// </summary>
        GenieSchema ProbeGenieSchema(string projectName, string genieName, string libraryName);

        /// <summary>
        /// Read-only library-property probe in a SOURCE project's
        /// library context (ticket #17 Phase I): returns the schema
        /// for <paramref name="genieName"/> in
        /// <paramref name="libraryName"/> of
        /// <paramref name="sourceProjectName"/>, or null when not
        /// found. Unlike <see cref="ProbeGenieSchema(string, string, string)"/>
        /// this does **not** require the source project to be the
        /// selected/open one and never switches selection — it exists
        /// so cross-project placements (`library_project_name`) can
        /// validate substitutions against the source library while
        /// the target project stays selected. Enumeration evidence
        /// (Phase H hunt) proves Builder answers cross-project library
        /// reads without a selection change.
        /// </summary>
        GenieSchema ProbeGenieSchemaInSourceProject(string sourceProjectName, string libraryName, string genieName);

        /// <summary>
        /// Create a new **Graphics Page** in the named **Project** and
        /// save it under the page name, optionally based on a
        /// **Template**. The COM surface is
        /// <c>PageNew(Project, Style, Template, Resolution, Titlebar, Linked)</c>
        /// followed by <c>PageSaveAs(Project, Page)</c> (Extensibility
        /// help + <c>CtDraw32.TLB</c>, ticket #14): when
        /// <paramref name="templateStyle"/> is null a blank page is
        /// created; otherwise the page is based on
        /// <paramref name="templateName"/> inside the template style
        /// (<c>.ctt</c> stem) in <paramref name="templateProjectName"/>
        /// (defaulting to the target **Project**), and a null
        /// <paramref name="templateName"/> lets the bridge pick the
        /// style's default template. The created page is left active.
        /// Attach/mismatch and modal failures propagate.
        /// </summary>
        void CreateGraphicsPage(string projectName, string pageName, string templateProjectName, string templateStyle, string templateName);

        /// <summary>
        /// Copy a <b>Graphics Page</b> to a new identity in the same
        /// <b>Project</b> (ticket #26, spike-proven lane, ADR 0015
        /// Lane B): attach-verify the named <b>Project</b>, then
        /// <c>PageOpen(Project, SourcePage)</c> followed by
        /// <c>PageSaveAs(Project, TargetPage)</c>, which creates the
        /// target <c>.ctg</c>/<c>.ctF</c> pair plus one PAGES row
        /// (objects/<b>AN</b>s preserved). The target page is left
        /// active. No copy/clone COM member exists, so this narrow
        /// lane composes the two proven members; attach/mismatch and
        /// modal failures propagate.
        /// </summary>
        void CopyGraphicsPage(string projectName, string sourcePageName, string targetPageName);

        /// <summary>
        /// Close the named <b>Graphics Page</b> in the Builder session
        /// when it is the active page (ticket #26 delete fallback): the
        /// help-proven no-argument <c>PageClose</c> member closes the
        /// current page. When the named page is not active this is a
        /// no-op. Failures (modal, mismatch, COM) propagate so the
        /// caller can refuse file deletion under an open editor.
        /// </summary>
        void CloseGraphicsPage(string projectName, string pageName);

        /// <summary>
        /// Capture a visual preview image of the <b>Graphics Page</b>
        /// (ticket #16, view-only navigation: attach-verify the named
        /// **Project**, open/activate the page, then try the evidenced
        /// lanes in order — COM <c>PageGetThumbnail(Project, Page)</c>
        /// SAFEARRAY first, then <c>PageThumbnailToClipboard(Size)</c>
        /// clipboard thumbnail). <paramref name="mode"/> <c>"full"</c>
        /// (ticket #25, ADR 0015 Lane A) prepends the whole-client-area
        /// restore-first <c>PrintWindow</c> lane
        /// (<see cref="PreviewCaptureSources.FullWindow"/>): on ANY
        /// full-lane failure (no <c>ctDraw</c> window, stays iconic,
        /// 0-size client, blank/undecodable pixels, <c>PrintWindow</c>
        /// failure) it silently falls back to the thumbnail lanes
        /// above — never an error solely because the full lane failed.
        /// <c>"thumbnail"</c> (or null/absent) is the exact V1 lane
        /// order. Unknown modes fail <c>validation_failed</c>. Returns
        /// the decode-validated capture with lane provenance naming
        /// the lane that actually served; modal and project-mismatch
        /// failures propagate with their frozen codes in both modes,
        /// and <c>preview_failed</c> is thrown when no lane yields a
        /// non-blank decodable image.
        /// </summary>
        PreviewCapture CapturePreview(string projectName, string pageName, string mode);

        /// <summary>Run <c>ProjectCompile</c> and return the parsed <b>Compile Report</b>.</summary>
        CompileReport ProjectCompile(string projectName);

        /// <summary>
        /// Run <c>ProjectCompile</c> with the force-full flag
        /// (Issue #82, ADR-0025 Probe 2): when
        /// <paramref name="forceFull"/> is true the caller has
        /// already deleted the Project root <c>*.RDB</c> files under
        /// the write lock, and the bridge may click <b>Yes</b>
        /// (control ID 6) strictly on the <c>#32770</c>
        /// "Citect Compiler" / "Nothing to compile" modal signature
        /// as a fallback if it still appears — never No (ID 7). A
        /// clean full compile that leaves <c>Errlog.dbf</c>
        /// untouched (zero diagnostics) is not treated as stale.
        /// Implementations delegate the plain overload with false.
        /// </summary>
        CompileReport ProjectCompile(string projectName, bool forceFull);

        /// <summary>
        /// Explicitly select <paramref name="projectName"/> as the
        /// Builder's active <b>Project</b> (Issue #82, ADR-0025
        /// Probe 3; extends ADR-0009): attaches (or launches through
        /// the existing activation seam) WITHOUT the fail-closed
        /// mismatch guard, reads <c>ProjectSelected</c> before,
        /// invokes <c>ProjectSelect(projectName)</c> once when the
        /// current selection matches neither the registry name nor
        /// <paramref name="expectedInternalName"/> (the
        /// <c>PROJECT.CIT</c> internal name, when readable), then
        /// polls the readback and succeeds only on a case-insensitive
        /// match. The <c>ProjectSelect</c> return value is never
        /// trusted; a readback that does not move (Studio-embedded
        /// Builder) fails <c>builder_project_mismatch</c> with
        /// before/after evidence. All other bridge lanes keep the
        /// ADR-0009 fail-closed guard untouched.
        /// </summary>
        BuilderProjectSelectionResult SelectProject(string projectName, string expectedInternalName);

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

        /// <summary>
        /// Read the named <b>Graphics Page</b>'s appearance, metadata, and
        /// events for <c>inspect_graphics_page</c> (ticket #54, ADR-0021 §9):
        /// attach-verify the named <b>Project</b>, open the page, then read
        /// <c>PageAppearanceGetEx</c>, the <c>PageTitle</c>/<c>PageDescription</c>/
        /// <c>PageArea</c>/<c>PageScanTime</c>/<c>PageLogDevice</c>/<c>PagePrevious</c>/
        /// <c>PageNext</c>/<c>PageClusterName</c>/<c>PageClusterInherit</c> properties,
        /// and <c>PageEventsGetEx</c>. Returns null when the read-back is
        /// unavailable (non-RPC failure) so existing callers stay compact;
        /// RPC session loss propagates. Attach/mismatch and modal failures
        /// propagate with their frozen codes.
        /// </summary>
        PageAppearanceInfo ReadPageAppearance(string projectName, string pageName);

        /// <summary>The blocking modal dialog currently shown by Graphics Builder, or null when none is present.</summary>
        ModalDialogInfo DetectModalDialog();
    }
}
