using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using CitechMcp.Core.Build;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Projects;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Server.GraphicsBuilder
{
    /// <summary>
    /// Production <see cref="IGraphicsBuilderBridge"/> behind the Core
    /// seam: attaches to the single running Graphics Builder instance
    /// (COM activation is single-instance — proven by the spike), or
    /// launches it when none is running; verifies the active
    /// <b>Project</b>/<b>Graphics Page</b> before touching anything and
    /// fails fast with <c>builder_project_mismatch</c> on a mismatch.
    /// All COM work is marshaled onto one dedicated STA thread
    /// (<see cref="StaComQueue"/>) with per-operation timeouts; a
    /// timeout leaves Builder running and marks the session unverified
    /// so the next call re-verifies. Modal dialogs are detected on the
    /// separate <see cref="ModalDialogWatchdog"/> polling path.
    ///
    /// Implemented for real in this ticket (ADR 0007):
    /// <see cref="AttachOrLaunch"/>, <see cref="VerifyActiveProject"/>,
    /// <see cref="VerifyActivePage"/>, <see cref="EnumeratePageObjects"/>
    /// (by <b>AN</b>, plus the class-gated rich read-back of ticket #27 /
    /// ADR 0015 Lane C on inspection), <see cref="ProbeGenieSchema"/> (library property
    /// enumeration — live-proven read-only; the scratch-page placement
    /// proof is deferred, see ADR), <see cref="CreateGraphicsPage"/>
    /// (`PageNew` + `PageSaveAs`, ticket #14; live creation proof
    /// deferred while a user Builder session runs),
    /// <see cref="ProjectCompile"/>,
    /// <see cref="PackProject"/>, <see cref="ReloadGraphicsPage"/> (the
    /// page-restore reopen lane; live re-verification deferred to
    /// hardening), <see cref="ApplyMutationBatch"/> /
    /// <see cref="ApplyMutation"/> (placement/drawing/selection/
    /// property-puts on the evidenced member surface of ADR 0008;
    /// live placement proof deferred to hardening while a user Builder
    /// session runs), <see cref="CapturePreview"/> (ticket #16 lanes:
    /// <c>PageGetThumbnail</c> SAFEARRAY, then
    /// <c>PageThumbnailToClipboard</c> clipboard; ticket #25
    /// <c>mode:"full"</c> prepends the restore-first whole-client-area
    /// <c>PrintWindow</c> lane of ADR 0015 Lane A with silent thumbnail
    /// fallback — see the method remarks),
    /// <see cref="DetectModalDialog"/>.
    /// </summary>
    public sealed class GraphicsBuilderBridge : IGraphicsBuilderBridge, IDisposable
    {
        /// <summary>Timeout for attach/launch + project verification.</summary>
        public const int AttachTimeoutSeconds = 30;

        /// <summary>Timeout for page operations (open, enumerate).</summary>
        public const int PageOperationTimeoutSeconds = 30;

        /// <summary>Timeout for <b>Genie</b> schema probing.</summary>
        public const int ProbeTimeoutSeconds = 60;

        /// <summary>Timeout for compile/pack (long operations).</summary>
        public const int CompileTimeoutSeconds = 300;

        /// <summary>Timeout for preview capture (page open + thumbnail render/clipboard round-trip).</summary>
        public const int PreviewTimeoutSeconds = 60;

        /// <summary>Maximum time to wait for a freshly launched Builder instance to settle ProjectSelect.</summary>
        public const int ProjectSelectSettleTimeoutSeconds = 15;

        /// <summary>Requested pixel size for the <c>PageThumbnailToClipboard</c> lane (<c>nSize</c>, Extensibility help).</summary>
        private const short ClipboardThumbnailSizePixels = 512;

        private const string MemberProjectSelected = "ProjectSelected";
        private const string MemberProjectSelect = "ProjectSelect";
        private const string MemberProjectFirstInclude = "ProjectFirstInclude";
        private const string MemberProjectNextInclude = "ProjectNextInclude";
        private const string MemberPageName = "PageName";
        private const string MemberPageOpen = "PageOpen";
        // Phase K: enumeration uses the help-documented selection lane
        // (PageSelectFirstObjectEx/PageSelectNextObjectEx select each
        // top-level object so AttributeAN/AttributeClass read it).
        // The Phase A PageAllGetFirstAN lane returned DISP_E_EXCEPTION
        // from AttributeAN live (cursor never focused) — see ADR 0009.
        private const string MemberPageSelectFirstObjectEx = "PageSelectFirstObjectEx";
        private const string MemberPageSelectNextObjectEx = "PageSelectNextObjectEx";
        private const string MemberAttributeAN = "AttributeAN";
        private const string MemberAttributeClass = "AttributeClass";
        private const string MemberLibraryFirstPropertyEx = "LibraryObjectFirstPropertyEx";
        private const string MemberLibraryNextPropertyEx = "LibraryObjectNextPropertyEx";
        private const string MemberLibraryFirstObject = "LibraryFirstObject";
        private const string MemberLibraryNextObject = "LibraryNextObject";
        private const string MemberPageNew = "PageNew";
        private const string MemberPageSaveAs = "PageSaveAs";
        // Ticket #26: PageClose closes the current page (Extensibility
        // help PageClose.html: no arguments, returns 0 on success).
        private const string MemberPageClose = "PageClose";
        private const string MemberProjectCompile = "ProjectCompile";
        private const string MemberProjectPackDatabase = "ProjectPackDatabase";

        // Preview lane (ticket #16; TLB + Extensibility help evidence —
        // PageGetThumbnail(BSTR,BSTR)->SAFEARRAY, PageThumbnailToClipboard(I2)->VOID).
        private const string MemberPageGetThumbnail = "PageGetThumbnail";
        private const string MemberPageThumbnailToClipboard = "PageThumbnailToClipboard";

        // Mutation lane (ticket #15; member evidence in ADR 0008).
        private const string MemberLibraryObjectPlaceEx = "LibraryObjectPlaceEx";
        private const string MemberLibraryObjectPutProperty = "LibraryObjectPutProperty";
        private const string MemberDrawLine = "DrawLine";
        private const string MemberDrawRectangle = "DrawRectangle";
        private const string MemberDrawEllipse = "DrawEllipse";
        private const string MemberDrawText = "DrawText";
        private const string MemberDrawButton = "DrawButton";
        private const string MemberDrawNumber = "DrawNumber";
        private const string MemberDrawPipeStart = "DrawPipeStart";
        private const string MemberDrawPipeSection = "DrawPipeSection";
        private const string MemberDrawPipeEnd = "DrawPipeEnd";
        // Ticket #53 lane (ADR-0021 §6 Spike-locked contracts).
        private const string MemberDrawPolygonStart = "DrawPolygonStart";
        private const string MemberDrawPolygonLine = "DrawPolygonLine";
        private const string MemberDrawPolygonEnd = "DrawPolygonEnd";
        private const string MemberDrawTrend = "DrawTrend";
        private const string MemberPropertiesTrendPutEx = "PropertiesTrendPutEx";
        private const string MemberPropertiesTrendGetEx = "PropertiesTrendGetEx";
        private const string MemberPageImport = "PageImport";
        private const string MemberAttributeNodeCoordinatesFirst = "AttributeNodeCoordinatesFirst";
        private const string MemberAttributeNodeCoordinatesNext = "AttributeNodeCoordinatesNext";
        private const string MemberAttributePolygonOpen = "AttributePolygonOpen";
        private const string MemberPageSelectObject = "PageSelectObject";
        private const string MemberPageDeleteObject = "PageDeleteObject";
        private const string MemberPageSave = "PageSave";
        private const string MemberPositionAt = "PositionAt";
        private const string MemberAttributeX = "AttributeX";
        private const string MemberAttributeY = "AttributeY";
        // Rich inspection read-back (ticket #27, ADR 0015 Lane C).
        // AttributeXEx/YEx are deliberately not read: the spike proved
        // they return the same values as AttributeX/Y.
        private const string MemberAttributeExtentX = "AttributeExtentX";
        private const string MemberAttributeExtentY = "AttributeExtentY";
        private const string MemberAttributeFillOnColourEx = "AttributeFillOnColourEx";
        private const string MemberAttributeFillOffColourEx = "AttributeFillOffColourEx";
        // Static TrueColor lane (ticket #44, ADR-0020 §2): direct-RGB
        // I4 property-puts; Off == On means non-flashing.
        private const string MemberAttributeLineOnColourEx = "AttributeLineOnColourEx";
        private const string MemberAttributeLineOffColourEx = "AttributeLineOffColourEx";
        /// <summary>Fill gate for TrueColor fills: fresh shapes are unfilled, so Ex puts do not render until set (ADR-0020 §2).</summary>
        private const string MemberAttributeSetFill = "AttributeSetFill";
        private const string MemberAttributeTextFont = "AttributeTextFont";
        private const string MemberAttributeTextFontSize = "AttributeTextFontSize";
        private const string MemberAttributeTextOnColourEx = "AttributeTextOnColourEx";
        private const string MemberAttributeTextOffColourEx = "AttributeTextOffColourEx";
        // Ticket #52 visual design lane (ADR-0021 §§1–5, spike-locked names).
        private const string MemberAttributeTextStyle = "AttributeTextStyle";
        private const string MemberAttributeTextJustification = "AttributeTextJustification";
        private const string MemberPropertiesButtonPutEx = "PropertiesButtonPutEx";
        private const string MemberAttributeLineWidth = "AttributeLineWidth";
        private const string MemberAttributeLineStyle = "AttributeLineStyle";
        private const string MemberAttributeRectangleStyle = "AttributeRectangleStyle";
        private const string MemberAttributeCornerRadius = "AttributeCornerRadius";
        private const string MemberAttributeGradientMode = "AttributeGradientMode";
        private const string MemberAttributeGradientOnColour = "AttributeGradientOnColour";
        private const string MemberAttributeGradientOffColour = "AttributeGradientOffColour";
        private const string MemberAttribute3dEffects = "Attribute3dEffects";
        private const string MemberAttribute3dEffectDepth = "Attribute3dEffectDepth";
        private const string MemberAttributeShadowOnColourEx = "AttributeShadowOnColourEx";
        private const string MemberAttributeShadowOffColourEx = "AttributeShadowOffColourEx";
        private const string MemberAttributeHiLightOnColourEx = "AttributeHiLightOnColourEx";
        private const string MemberAttributeHiLightOffColourEx = "AttributeHiLightOffColourEx";
        private const string MemberAttributeLoLightOnColourEx = "AttributeLoLightOnColourEx";
        private const string MemberAttributeLoLightOffColourEx = "AttributeLoLightOffColourEx";
        private const string MemberAttributeEllipseStyle = "AttributeEllipseStyle";
        private const string MemberAttributeStartAngle = "AttributeStartAngle";
        private const string MemberAttributeEndAngle = "AttributeEndAngle";
        private const string MemberAlarmIndicatorSetFrameColor = "AlarmIndicatorSetFrameColor";
        private const string MemberAlarmIndicatorSetBorderWidth = "AlarmIndicatorSetBorderWidth";
        private const string MemberAlarmIndicatorSetBorderPadding = "AlarmIndicatorSetBorderPadding";
        private const string MemberAlarmIndicatorSetBorderIsInside = "AlarmIndicatorSetBorderIsInside";
        private const string MemberAlarmIndicatorSetFlagEnabled = "AlarmIndicatorSetFlagEnabled";
        private const string MemberAlarmIndicatorSetFlagLocation = "AlarmIndicatorSetFlagLocation";
        private const string MemberAlarmIndicatorSetEquipHierarchy = "AlarmIndicatorSetEquipHierarchy";
        private const string MemberAlarmIndicatorSetInclude = "AlarmIndicatorSetInclude";
        private const string MemberAlarmIndicatorGetEnabled = "AlarmIndicatorGetEnabled";
        private const string MemberAlarmIndicatorGetExpr = "AlarmIndicatorGetExpr";
        private const string MemberAlarmIndicatorGetFrameColor = "AlarmIndicatorGetFrameColor";
        private const string MemberAlarmIndicatorGetBorderWidth = "AlarmIndicatorGetBorderWidth";
        private const string MemberAlarmIndicatorGetBorderPadding = "AlarmIndicatorGetBorderPadding";
        private const string MemberAlarmIndicatorGetBorderIsInside = "AlarmIndicatorGetBorderIsInside";
        private const string MemberAlarmIndicatorGetFlagEnabled = "AlarmIndicatorGetFlagEnabled";
        private const string MemberAlarmIndicatorGetFlagLocation = "AlarmIndicatorGetFlagLocation";
        private const string MemberAlarmIndicatorGetEquipHierarchy = "AlarmIndicatorGetEquipHierarchy";
        private const string MemberAlarmIndicatorGetInclude = "AlarmIndicatorGetInclude";
        private const string MemberPropertiesDisplayValueGet = "PropertiesDisplayValueGet";
        // Ticket #46 animation lane (ADR-0020 TLB/Addendum §1/§5).
        private const string MemberPropertiesFillColourPut = "PropertiesFillColourPut";
        private const string MemberPropertiesFillColourColourPut = "PropertiesFillColourColourPut";
        private const string MemberPropertiesFillColourColourPutEx = "PropertiesFillColourColourPutEx";
        private const string MemberPropertiesFillColourGet = "PropertiesFillColourGet";
        private const string MemberPropertiesFillColourColourGetEx = "PropertiesFillColourColourGetEx";
        private const string MemberPropertiesFillLevelPut = "PropertiesFillLevelPut";
        private const string MemberPropertiesFillLevelPutEx = "PropertiesFillLevelPutEx";
        private const string MemberPropertiesFillLevelGetEx = "PropertiesFillLevelGetEx";
        private const string MemberPropertiesDisplayValueTextPut = "PropertiesDisplayValueTextPut";
        private const string MemberPropertiesDisplayValueTextGet = "PropertiesDisplayValueTextGet";
        private const string MemberPropertiesButtonGet = "PropertiesButtonGet";
        private const string MemberPropertiesButtonGetEx = "PropertiesButtonGetEx";
        private const string MemberPropertiesInputTouchGet = "PropertiesInputTouchGet";
        private const string MemberPropertiesAccessGeneralGet = "PropertiesAccessGeneralGet";
        // Ticket #47 animation lane (ADR-0020 §1/§5 locked shapes).
        // PropertiesTransCentreOffsetExpressPut is deliberately never
        // invoked: centres are authored only via TransformationPut.
        private const string MemberPropertiesTransformationPut = "PropertiesTransformationPut";
        private const string MemberPropertiesTransformationGet = "PropertiesTransformationGet";
        private const string MemberPropertiesAccessGeneralPut = "PropertiesAccessGeneralPut";
        private const string MemberPropertiesAccessGeneralPutEx = "PropertiesAccessGeneralPutEx";
        private const string MemberPropertiesAccessGeneralGetEx = "PropertiesAccessGeneralGetEx";
        private const string MemberPropertiesAccessDisablePut = "PropertiesAccessDisablePut";
        private const string MemberPropertiesAccessDisableGet = "PropertiesAccessDisableGet";
        private const string MemberLibraryObjectName = "LibraryObjectName";

        /// <summary>RPC_S_CALL_FAILED: Builder session lost mid-read (ADR 0015 Lane C crash hazard).</summary>
        private const int RpcCallFailedHResult = unchecked((int)0x800706BE);

        /// <summary>RPC_S_SERVER_UNAVAILABLE: Builder session lost mid-read (ADR 0015 Lane C).</summary>
        private const int RpcServerUnavailableHResult = unchecked((int)0x800706BA);

        /// <summary>RPC_E_CALL_REJECTED / RPC_E_SERVERCALL_RETRYLATER: Builder COM server still initializing on cold launch.</summary>
        private const int RpcCallRejectedHResult = unchecked((int)0x80010001);
        private const int RpcServerCallRetryLaterHResult = unchecked((int)0x8001010A);
        private const string MemberPropertiesButtonPut = "PropertiesButtonPut";
        private const string MemberPropertiesDisplayValuePut = "PropertiesDisplayValuePut";
        private const string MemberPropertiesInputTouchPut = "PropertiesInputTouchPut";
        // Symbol Set lane (ticket #45, ADR-0020 §1/§3/§5): DrawSymbolSet
        // places a "Set"-class object; PropertiesSymbolSetPut carries
        // nType + expressions A-E; SymbolPut/SymbolGetEx carry frames.
        private const string MemberDrawSymbolSet = "DrawSymbolSet";
        private const string MemberPropertiesSymbolSetPut = "PropertiesSymbolSetPut";
        private const string MemberPropertiesSymbolSetGet = "PropertiesSymbolSetGet";
        private const string MemberPropertiesSymbolSetSymbolPut = "PropertiesSymbolSetSymbolPut";
        private const string MemberPropertiesSymbolSetSymbolGetEx = "PropertiesSymbolSetSymbolGetEx";
        // Ticket #54 layout/grouping lane (ADR-0021 §7): Z-order/orientation
        // operate on the currently selected object; grouping selects via
        // PageSelectObjectAdd then PageGroupSelectedObjects.
        private const string MemberPageSelectObjectAdd = "PageSelectObjectAdd";
        private const string MemberPageGroupSelectedObjects = "PageGroupSelectedObjects";
        private const string MemberPageUngroupSelectedObject = "PageUngroupSelectedObject";
        private const string MemberPositionBringToFront = "PositionBringToFront";
        private const string MemberPositionSendToBack = "PositionSendToBack";
        private const string MemberPositionBringForwards = "PositionBringForwards";
        private const string MemberPositionSendBackwards = "PositionSendBackwards";
        private const string MemberPositionRotate = "PositionRotate";
        private const string MemberPositionMirrorHorizontal = "PositionMirrorHorizontal";
        private const string MemberPositionMirrorVertical = "PositionMirrorVertical";
        private const string MemberLockObject = "LockObject";
        // Ticket #54 affine lane (ADR-0021 §8): row-vector 6xR8 matrix.
        private const string MemberAttributeTransformationMatrixGet = "AttributeTransformationMatrixGet";
        private const string MemberAttributeTransformationMatrixPut = "AttributeTransformationMatrixPut";
        // Ticket #54 merge-safe page lane (ADR-0021 §9).
        private const string MemberPageAppearanceGetEx = "PageAppearanceGetEx";
        private const string MemberPageAppearanceSetEx = "PageAppearanceSetEx";
        private const string MemberPageEventsGetEx = "PageEventsGetEx";
        private const string MemberPageEventsPutEx = "PageEventsPutEx";
        private const string MemberPageTitle = "PageTitle";
        private const string MemberPageDescription = "PageDescription";
        private const string MemberPageArea = "PageArea";
        private const string MemberPageScanTime = "PageScanTime";
        private const string MemberPageLogDevice = "PageLogDevice";
        private const string MemberPagePrevious = "PagePrevious";
        private const string MemberPageNext = "PageNext";
        private const string MemberPageClusterName = "PageClusterName";
        private const string MemberPageClusterInherit = "PageClusterInherit";

        // Property-put members (TLB invkind 4; see ADR 0008).
        private const string MemberAttributeFillColour = "AttributeFillColour";
        private const string MemberAttributeLineColour = "AttributeLineColour";
        private const string MemberAttributeTextColour = "AttributeTextColour";
        private const string MemberAttributeText = "AttributeText";
        private const string MemberPropertyVisibility = "PropertyVisibility";
        private const string MemberAlarmIndicatorSetExpr = "AlarmIndicatorSetExpr";
        private const string MemberAlarmIndicatorSetEnabled = "AlarmIndicatorSetEnabled";
        private const string MemberOptionDisplayPropertiesOnNew = "OptionDisplayPropertiesOnNew";

        /// <summary>GenieOrSymbol codes for <c>LibraryObjectPlaceEx</c> (Place help, ADR 0008).</summary>
        private const short GenieOrSymbolGenie = 1;

        private const short GenieOrSymbolSymbol = 2;

        /// <summary>Touch action code for <c>PropertiesInputTouchPut</c>: Down (help).</summary>
        private const short TouchActionDown = 1;

        /// <summary>Repeat rate passed with a Down touch action (help range 1..32000).</summary>
        private const short TouchRepeatRateForDown = 1000;

        private readonly ICitectHostEnvironment _host;
        private readonly ICitechMcpLogger _logger;
        private readonly IComInvoker _invoker;
        private readonly StaComQueue _queue;
        private readonly ModalDialogWatchdog _watchdog;
        private readonly Func<ModalDialogInfo> _modalProbe;
        private readonly TimeSpan _attachTimeout;
        private readonly TimeSpan _pageTimeout;
        private readonly TimeSpan _probeTimeout;
        private readonly TimeSpan _compileTimeout;
        private readonly TimeSpan _previewTimeout;
        private readonly TimeSpan _projectSelectSettleTimeout;
        private readonly int _projectSelectPollIntervalMs;
        private readonly Func<byte[]> _clipboardReader;
        private readonly Func<byte[]> _fullWindowCapture;
        private readonly int _clipboardRetryAttempts;
        private readonly int _clipboardRetryIntervalMs;

        // STA-only context for the default (production) full-window
        // capture delegate: Func<byte[]> carries no arguments (the
        // clipboardReader pattern), so CapturePreview publishes the
        // project/page here on the STA thread immediately before
        // invoking the delegate; the default delegate reads them plus
        // the bound Builder PID to run the Win32 PrintWindow lane.
        private string _fullWindowCaptureProjectName;
        private string _fullWindowCapturePageName;

        /// <summary>
        /// PID of the CtDraw32 process this bridge bound/launched
        /// (0 when unknown — e.g. several Builder processes exist and
        /// the bound one cannot be told apart by process list alone).
        /// Written only on the STA thread (<see cref="EnsureBoundOnSta"/>);
        /// read by the default full-window capture delegate.
        /// </summary>
        private volatile int _boundBuilderProcessId;

        private readonly object _stateGate = new object();
        private readonly Dictionary<string, GenieSchema> _schemaCache =
            new Dictionary<string, GenieSchema>(StringComparer.OrdinalIgnoreCase);

        // COM application handle; only touched on the STA thread.
        private object _application;
        private bool _launchedByUs;
        private bool _launchSelectDone;
        private bool _propertyDialogsSuppressed;

        private volatile bool _sessionVerified;
        private string _verifiedProject;
        private string _verifiedPage;

        // Session epoch: incremented whenever the session is marked
        // unverified. STA work captures the epoch at enqueue time; a
        // timed-out item that completes late must not resurrect
        // verified state (MarkVerified checks the epoch).
        private long _unverifiedEpoch;
        private long _staEpoch;

        public GraphicsBuilderBridge(ICitectHostEnvironment host, ICitechMcpLogger logger)
            : this(host, logger, new RawComDispatchInvoker(), new StaComQueue(), null, null, null, null, null, null)
        {
        }

        internal GraphicsBuilderBridge(
            ICitectHostEnvironment host,
            ICitechMcpLogger logger,
            IComInvoker invoker,
            StaComQueue queue,
            ModalDialogWatchdog watchdog,
            Func<ModalDialogInfo> modalProbe,
            TimeSpan? attachTimeout,
            TimeSpan? pageTimeout,
            TimeSpan? probeTimeout,
            TimeSpan? compileTimeout,
            TimeSpan? previewTimeout = null,
            Func<byte[]> clipboardReader = null,
            TimeSpan? projectSelectSettleTimeout = null,
            int projectSelectPollIntervalMs = 250,
            Func<byte[]> fullWindowCapture = null,
            int clipboardRetryAttempts = 21,
            int clipboardRetryIntervalMs = 100)
        {
            _host = host ?? throw new ArgumentNullException("host");
            _logger = logger;
            _invoker = invoker ?? throw new ArgumentNullException("invoker");
            _queue = queue ?? new StaComQueue();
            _watchdog = watchdog ?? new ModalDialogWatchdog();
            _modalProbe = modalProbe;
            _attachTimeout = attachTimeout ?? TimeSpan.FromSeconds(AttachTimeoutSeconds);
            _pageTimeout = pageTimeout ?? TimeSpan.FromSeconds(PageOperationTimeoutSeconds);
            _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(ProbeTimeoutSeconds);
            _compileTimeout = compileTimeout ?? TimeSpan.FromSeconds(CompileTimeoutSeconds);
            _previewTimeout = previewTimeout ?? TimeSpan.FromSeconds(PreviewTimeoutSeconds);
            _projectSelectSettleTimeout = projectSelectSettleTimeout ?? TimeSpan.FromSeconds(ProjectSelectSettleTimeoutSeconds);
            _projectSelectPollIntervalMs = projectSelectPollIntervalMs > 0 ? projectSelectPollIntervalMs : 1;
            _clipboardReader = clipboardReader ?? delegate { return ClipboardImageReader.ReadDibAsBmp(); };
            // Ticket #60 (ADR-0022 Probe 1): clipboard poll/retry bounds
            // (default ~2 s at 100 ms intervals); tests pass 0 ms spacing
            // so retries run instantaneously with zero sleep.
            _clipboardRetryAttempts = clipboardRetryAttempts > 0 ? clipboardRetryAttempts : 1;
            _clipboardRetryIntervalMs = clipboardRetryIntervalMs > 0 ? clipboardRetryIntervalMs : 0;
            // Ticket #25: production default is the Win32 PrintWindow lane
            // (BuilderWindowCapture), which needs the project/page context
            // CapturePreview publishes on the STA thread just before
            // invoking this delegate (see field remarks).
            _fullWindowCapture = fullWindowCapture ?? delegate
            {
                return BuilderWindowCapture.CaptureFullWindowPng(
                    _fullWindowCaptureProjectName,
                    _fullWindowCapturePageName,
                    _boundBuilderProcessId);
            };
            _watchdog.EnsurePolling();
        }

        /// <summary>True when the last successful verification is still trusted (diagnostics/tests).</summary>
        public bool SessionVerified
        {
            get { return _sessionVerified; }
        }

        public void Dispose()
        {
            _queue.Dispose();
            _watchdog.Dispose();
        }

        // ------------------------------------------------------------------
        // Attach / verify
        // ------------------------------------------------------------------

        public void AttachOrLaunch(string projectName)
        {
            RequireProjectName(projectName);
            RunSta("AttachOrLaunch", _attachTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                return true;
            });
        }

        public bool VerifyActiveProject(string projectName)
        {
            if (string.IsNullOrWhiteSpace(projectName)) return false;

            // No stale _sessionVerified cache fast-path (matching
            // VerifyActivePage): a cached "true" after the Builder
            // process exited made callers trust a dead COM session.
            // Always re-read live through the bind-only lane below —
            // verification must NEVER launch CtDraw32.exe just to ask
            // whether a Project is selected.
            try
            {
                return RunSta<bool>("VerifyActiveProject", _pageTimeout, delegate
                {
                    string selected = ReadSelectedProjectBindOnlyOnSta();
                    bool match = SelectedMatchesProject(selected, projectName);
                    if (match) MarkVerified(projectName, null);
                    else MarkUnverified();
                    return match;
                });
            }
            catch (ToolException)
            {
                // Verification itself failed (Builder unreachable/timed out):
                // report "not verified" instead of failing the caller.
                MarkUnverified();
                return false;
            }
        }

        public bool VerifyActivePage(string projectName, string pageName)
        {
            if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(pageName)) return false;

            // Ticket #32 live evidence: a cached-verification fast path
            // here returned true after the Builder process had exited
            // (delete_graphics_page then refused on a dead COM session,
            // RPC 0x800706BA, instead of proceeding with its Core
            // fallback). Always re-read live; the catch below maps any
            // unreachable Builder to "not the active page" + unverified.
            try
            {
                return RunSta<bool>("VerifyActivePage", _pageTimeout, delegate
                {
                    // Bind-only: verification must NEVER launch
                    // CtDraw32.exe just to ask whether a page is open
                    // (e.g. delete_graphics_page on a closed machine).
                    string selected = ReadSelectedProjectBindOnlyOnSta();
                    if (!SelectedMatchesProject(selected, projectName))
                    {
                        MarkUnverified();
                        return false;
                    }

                    string active = SafeReadPageNameOnSta();
                    bool match = string.Equals(active, pageName, StringComparison.OrdinalIgnoreCase);
                    MarkVerified(projectName, match ? pageName : null);
                    return match;
                });
            }
            catch (ToolException)
            {
                MarkUnverified();
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Page objects by AN
        // ------------------------------------------------------------------

        public IReadOnlyList<GraphicsPageObject> EnumeratePageObjects(string projectName, string pageName)
        {
            RequireProjectName(projectName);
            RequirePageName(pageName);
            return RunSta<List<GraphicsPageObject>>("EnumeratePageObjects", _pageTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                EnsurePageOpenOnSta(projectName, pageName);
                return EnumerateOnSta(projectName, pageName, true);
            });
        }

        /// <summary>
        /// AN enumeration on the STA thread (page already open/verified
        /// by the caller). When <paramref name="includeRichReads"/> is
        /// set (inspection only, ticket #27), each selected object also
        /// gets its class-gated rich read-back (ADR 0015 Lane C). The
        /// mutation-verification lane passes false: it needs only ANs,
        /// and inspection reads must not change mutation behaviour.
        /// </summary>
        private List<GraphicsPageObject> EnumerateOnSta(string projectName, string pageName, bool includeRichReads)
        {
            var objects = new List<GraphicsPageObject>();
            bool hasObject;
            try
            {
                InvokeOnSta(MemberPageSelectFirstObjectEx);
                hasObject = true;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex))
                {
                    throw BuilderSessionLost(ex, projectName, pageName, null);
                }

                hasObject = false;
            }

            while (hasObject)
            {
                int? anForLoss = null;
                GraphicsPageObject obj;
                try
                {
                    int an = Convert.ToInt32(InvokeOnSta(MemberAttributeAN).ReturnValue);
                    anForLoss = an;
                    string objectClass = InvokeOnSta(MemberAttributeClass).ReturnValue as string;
                    obj = new GraphicsPageObject
                    {
                        ProjectName = projectName,
                        PageName = pageName,
                        AnimationNumber = an,
                        ObjectType = objectClass
                    };
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex))
                    {
                        throw BuilderSessionLost(ex, projectName, pageName, anForLoss);
                    }

                    throw;
                }

                if (includeRichReads)
                {
                    PopulateRichPropertiesOnSta(obj);
                }

                objects.Add(obj);

                try
                {
                    InvokeOnSta(MemberPageSelectNextObjectEx);
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex))
                    {
                        throw BuilderSessionLost(ex, projectName, pageName, obj.AnimationNumber);
                    }

                    hasObject = false;
                }
            }

            return objects;
        }

        /// <summary>
        /// Class-gated rich read-back for one selected object (ticket
        /// #27, ADR 0015 Lane C proven matrix). Every read is isolated:
        /// a non-RPC COM failure (for example DISP_E_EXCEPTION) omits
        /// only that field; an RPC failure (0x800706BE/0x800706BA)
        /// means the Builder session is lost and aborts the whole
        /// inspection. The text family is read only when the class
        /// string is exactly "Text" — AttributeText property-get
        /// crashes CtDraw32 on SquareV3/CircleV2/Button and returns
        /// garbage on Pipe, so it is never probed on other classes.
        /// </summary>
        private void PopulateRichPropertiesOnSta(GraphicsPageObject obj)
        {
            string objectClass = obj.ObjectType;
            bool isGenie = string.Equals(objectClass, "Genie", StringComparison.OrdinalIgnoreCase);
            bool isText = string.Equals(objectClass, "Text", StringComparison.Ordinal);
            bool isButton = string.Equals(objectClass, "Button", StringComparison.OrdinalIgnoreCase);
            // Symbol Set gate (ticket #45): strictly Set-class objects —
            // zero SymbolSet COM calls on every other class.
            bool isSet = string.Equals(
                GraphicsAnimationCompatibility.NormalizeClass(objectClass),
                GraphicsAnimationCompatibility.ClassSet,
                StringComparison.Ordinal);
            // Ticket #53 gates (ADR-0021 §6): node-coordinate reads only
            // on Pipe/PolyLineV2; trend read-back only on Trend.
            string normalizedObjectClass = GraphicsAnimationCompatibility.NormalizeClass(objectClass);
            bool isPipeOrPolyLine = string.Equals(normalizedObjectClass, GraphicsAnimationCompatibility.ClassPipe, StringComparison.Ordinal)
                || string.Equals(normalizedObjectClass, GraphicsAnimationCompatibility.ClassPolyLineV2, StringComparison.Ordinal);
            bool isPolyLine = string.Equals(normalizedObjectClass, GraphicsAnimationCompatibility.ClassPolyLineV2, StringComparison.Ordinal);
            bool isTrend = string.Equals(normalizedObjectClass, GraphicsAnimationCompatibility.ClassTrend, StringComparison.Ordinal);

            int? x = TryReadMethodIntOnSta(MemberAttributeX, obj);
            int? y = TryReadMethodIntOnSta(MemberAttributeY, obj);
            int? extentX = TryReadMethodIntOnSta(MemberAttributeExtentX, obj);
            int? extentY = TryReadMethodIntOnSta(MemberAttributeExtentY, obj);
            obj.X = x;
            obj.Y = y;
            if (x.HasValue && extentX.HasValue) obj.Width = extentX.Value - x.Value;
            if (y.HasValue && extentY.HasValue) obj.Height = extentY.Value - y.Value;

            obj.FillColor = TryReadPropertyIntOnSta(MemberAttributeFillColour, obj);
            obj.LineColor = TryReadPropertyIntOnSta(MemberAttributeLineColour, obj);

            if (!isGenie)
            {
                // ADR-0015 Lane C & ADR-0020 §2: FillOn/OffColourEx and
                // LineOn/OffColourEx are readable across all non-Genie
                // classes (including Line/Pipe TrueColor lines); non-RPC
                // COM errors degrade safely to null via TryReadPropertyIntOnSta.
                obj.FillOnColorEx = TryReadPropertyIntOnSta(MemberAttributeFillOnColourEx, obj);
                obj.FillOffColorEx = TryReadPropertyIntOnSta(MemberAttributeFillOffColourEx, obj);
                obj.LineOnColorEx = TryReadPropertyIntOnSta(MemberAttributeLineOnColourEx, obj);
                obj.LineOffColorEx = TryReadPropertyIntOnSta(MemberAttributeLineOffColourEx, obj);

                // Ticket #46 gated animation read-back (ADR-0020 §4 marks
                // Genie UNVERIFIED, so keep animation probes inside !isGenie):
                // fill-colour is omitted when un-animated; fill_level only on
                // compatible classes (never Text/Button/Line).
                obj.FillColorAnimation = TryReadFillColorAnimationOnSta(obj);
                if (GraphicsAnimationCompatibility.IsCompatible(objectClass, GraphicsAnimationCompatibility.CategoryFillLevel))
                {
                    obj.FillLevel = TryReadFillLevelOnSta(obj);
                }

                obj.Visibility = TryReadPropertyStringOnSta(MemberPropertyVisibility, obj);
                obj.AlarmIndicator = TryReadAlarmIndicatorOnSta(obj);
                PopulateTouchOnSta(obj);
                obj.AccessGeneral = TryReadAccessGeneralOnSta(obj);
                PopulateTransformationsOnSta(obj);
                obj.Access = TryReadAccessOnSta(obj);
                PopulateVisualDesignOnSta(obj);
            }

            // Structured static colours (ticket #44): decode the Ex pair
            // first (single Citect-internal storage, ADR-0020 §2), else
            // fall back to the legacy palette read. The -1 palette
            // sentinel and the 0xFF000000 unassigned sentinel decode to
            // null here, never to a bogus colour.
            obj.FillColorValue = StructuredColor(obj.FillOnColorEx, obj.FillOffColorEx, obj.FillColor);
            obj.LineColorValue = StructuredColor(obj.LineOnColorEx, obj.LineOffColorEx, obj.LineColor);

            if (isText)
            {
                obj.Text = TryReadPropertyStringOnSta(MemberAttributeText, obj);
                obj.TextColor = TryReadPropertyIntOnSta(MemberAttributeTextColour, obj);
                obj.TextFont = TryReadPropertyStringOnSta(MemberAttributeTextFont, obj);
                obj.TextFontSize = TryReadPropertyIntOnSta(MemberAttributeTextFontSize, obj);
                // Ticket #52 typography read-back (ADR-0021 §1): Text-only,
                // inside the existing exact-Text gate above.
                obj.TextStyle = TryReadPropertyIntOnSta(MemberAttributeTextStyle, obj);
                obj.TextJustification = TryReadPropertyIntOnSta(MemberAttributeTextJustification, obj);
                obj.TextOnColorEx = TryReadPropertyIntOnSta(MemberAttributeTextOnColourEx, obj);
                obj.TextOffColorEx = TryReadPropertyIntOnSta(MemberAttributeTextOffColourEx, obj);
                obj.TextColorValue = StructuredColor(obj.TextOnColorEx, obj.TextOffColorEx, obj.TextColor);
                obj.DisplayValue = TryReadDisplayValueOnSta(obj);
                obj.DisplayStates = TryReadDisplayStatesOnSta(obj, obj.DisplayValue);
                // Numeric display format (ADR-0020 §3: slot 0 holds the
                // format string under numeric type) — gated on type 3 so
                // plain/on_off texts never probe TextGet here (ticket #52).
                if (obj.DisplayValue != null && obj.DisplayValue.Type.HasValue && obj.DisplayValue.Type.Value == 3)
                {
                    obj.DisplayFormat = TryReadDisplayFormatOnSta(obj);
                }
            }

            if (isButton)
            {
                obj.Button = TryReadButtonOnSta(obj);
            }

            if (isGenie)
            {
                PopulateGenieIdentityOnSta(obj);
            }

            if (isSet)
            {
                obj.SymbolSet = TryReadSymbolSetOnSta(obj);
            }

            if (isPipeOrPolyLine)
            {
                obj.Points = TryReadPointsOnSta(obj);
            }

            if (isPolyLine)
            {
                int? polygonOpen = TryReadPropertyIntOnSta(MemberAttributePolygonOpen, obj);
                if (polygonOpen.HasValue)
                {
                    obj.Closed = polygonOpen.Value == 0;
                }
            }

            if (isTrend)
            {
                obj.Trend = TryReadTrendOnSta(obj);
            }
        }

        /// <summary>
        /// Node-coordinate read-back (ticket #53, ADR-0021 §6): called
        /// only on <c>Pipe</c>/<c>PolyLineV2</c> objects. The first vertex
        /// comes from <c>AttributeNodeCoordinatesFirst</c> (2×I2 outs);
        /// <c>AttributeNodeCoordinatesNext</c> repeats until a non-RPC
        /// COM failure ends the node list (<c>Next</c> past the last node
        /// fails 0x80020009 live). RPC session loss aborts inspection.
        /// A hard cap guards against a misbehaving server looping forever.
        /// </summary>
        private List<PidPoint> TryReadPointsOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult first;
            try
            {
                first = InvokeOnSta(
                    MemberAttributeNodeCoordinatesFirst,
                    ComOut.Int16(), ComOut.Int16());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            var points = new List<PidPoint>();
            int? firstX = first != null ? first.OutInt16(0) : null;
            int? firstY = first != null ? first.OutInt16(1) : null;
            if (!firstX.HasValue || !firstY.HasValue) return null;
            points.Add(new PidPoint(firstX.Value, firstY.Value));

            const int maxNodes = 10000;
            while (points.Count < maxNodes)
            {
                ComInvocationResult next;
                try
                {
                    next = InvokeOnSta(
                        MemberAttributeNodeCoordinatesNext,
                        ComOut.Int16(), ComOut.Int16());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                    break; // past the last node: end of the vertex list (ADR-0021 §6)
                }

                int? nextX = next != null ? next.OutInt16(0) : null;
                int? nextY = next != null ? next.OutInt16(1) : null;
                if (!nextX.HasValue || !nextY.HasValue) break;
                points.Add(new PidPoint(nextX.Value, nextY.Value));
            }

            return points.Count > 0 ? points : null;
        }

        /// <summary>
        /// Trend read-back (ticket #53, ADR-0021 §6): called only on
        /// <c>Trend</c>-class objects. Reads the 26-out
        /// <c>PropertiesTrendGetEx</c> (samples, pixels-per-sample, then
        /// (expression, on, off) x 8), decoding pen colours via
        /// <see cref="GraphicsColorValue.DecodeOnOff"/> and keeping only
        /// pens with non-empty expressions. RPC loss aborts inspection.
        /// </summary>
        private TrendProperties TryReadTrendOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(MemberPropertiesTrendGetEx, TrendGetExArgs());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            return DecodeTrendResult(result);
        }

        /// <summary>
        /// Fail-safe trend read for <c>set_properties.trend</c> partial
        /// updates / clears (ticket #53): preserves existing
        /// samples/pixels/pens. Non-RPC failures degrade to null (the
        /// caller falls back to defaults); RPC session loss rethrows so
        /// the dead session is reset by the STA lane, never swallowed.
        /// </summary>
        private TrendProperties TryReadTrendRawOnSta()
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(MemberPropertiesTrendGetEx, TrendGetExArgs());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                return null;
            }

            return DecodeTrendResult(result);
        }

        private static object[] TrendGetExArgs()
        {
            var args = new List<object> { ComOut.Int16(), ComOut.Int16() };
            for (int i = 0; i < 8; i++)
            {
                args.Add(ComOut.Str());
                args.Add(ComOut.Int32());
                args.Add(ComOut.Int32());
            }

            return args.ToArray();
        }

        private static TrendProperties DecodeTrendResult(ComInvocationResult result)
        {
            if (result == null) return null;
            int? samples = ToInt32OrNull(result.Out(0));
            int? pixelsPerSample = ToInt32OrNull(result.Out(1));

            var pens = new List<TrendPen>();
            for (int i = 0; i < 8; i++)
            {
                string expression = ToStringOrNull(result.Out(2 + i * 3));
                if (string.IsNullOrEmpty(expression)) continue;
                pens.Add(new TrendPen
                {
                    Index = i,
                    Expression = expression,
                    Color = GraphicsColorValue.DecodeOnOff(result.OutInt32(3 + i * 3), result.OutInt32(4 + i * 3))
                });
            }

            if (!samples.HasValue && !pixelsPerSample.HasValue && pens.Count == 0) return null;
            return new TrendProperties
            {
                Samples = samples,
                PixelsPerSample = pixelsPerSample,
                Pens = pens
            };
        }

        /// <summary>
        /// Ticket #52 shape/effect read-back (ADR-0021 §§2–3), called
        /// only inside the !isGenie lane: line width/style and fill are
        /// read on every non-Genie class (property-gets degrade to null
        /// on DISP_E via the TryRead helpers; RPC aborts inspection),
        /// rectangle style + corner radius are SquareV3-only (put+get
        /// fail live on Circle/Text/Button), gradient is
        /// SquareV3/CircleV2, and ellipse arcs are CircleV2-only (get
        /// fails on SquareV3). Defaults are carried verbatim on the DTO;
        /// the inspect mapping omits them.
        /// </summary>
        private void PopulateVisualDesignOnSta(GraphicsPageObject obj)
        {
            string normalized = GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType);
            bool isSquare = string.Equals(normalized, GraphicsAnimationCompatibility.ClassSquareV3, StringComparison.Ordinal);
            bool isCircle = string.Equals(normalized, GraphicsAnimationCompatibility.ClassCircleV2, StringComparison.Ordinal);

            obj.LineWidth = TryReadPropertyIntOnSta(MemberAttributeLineWidth, obj);
            obj.LineStyleCode = TryReadPropertyIntOnSta(MemberAttributeLineStyle, obj);
            int? setFill = TryReadPropertyIntOnSta(MemberAttributeSetFill, obj);
            obj.Filled = setFill.HasValue ? (bool?)(setFill.Value != 0) : null;

            if (isSquare)
            {
                obj.RectangleStyleCode = TryReadPropertyIntOnSta(MemberAttributeRectangleStyle, obj);
                obj.CornerRadius = TryReadPropertyIntOnSta(MemberAttributeCornerRadius, obj);
            }

            if (isSquare || isCircle)
            {
                int? gradientMode = TryReadPropertyIntOnSta(MemberAttributeGradientMode, obj);
                if (gradientMode.HasValue && gradientMode.Value != 0)
                {
                    int? on = TryReadPropertyIntOnSta(MemberAttributeGradientOnColour, obj);
                    int? off = TryReadPropertyIntOnSta(MemberAttributeGradientOffColour, obj);
                    obj.Gradient = new GradientStyleSpec
                    {
                        ModeCode = gradientMode.Value,
                        Color = GraphicsColorValue.DecodeOnOff(on, off)
                    };
                }
            }

            int? effectStyle = TryReadPropertyIntOnSta(MemberAttribute3dEffects, obj);
            if (effectStyle.HasValue && effectStyle.Value != 0)
            {
                var effect = new Effect3dSpec
                {
                    StyleCode = effectStyle.Value,
                    Depth = TryReadPropertyIntOnSta(MemberAttribute3dEffectDepth, obj),
                    ShadowColor = GraphicsColorValue.DecodeOnOff(
                        TryReadPropertyIntOnSta(MemberAttributeShadowOnColourEx, obj),
                        TryReadPropertyIntOnSta(MemberAttributeShadowOffColourEx, obj)),
                    HighlightColor = GraphicsColorValue.DecodeOnOff(
                        TryReadPropertyIntOnSta(MemberAttributeHiLightOnColourEx, obj),
                        TryReadPropertyIntOnSta(MemberAttributeHiLightOffColourEx, obj)),
                    LowlightColor = GraphicsColorValue.DecodeOnOff(
                        TryReadPropertyIntOnSta(MemberAttributeLoLightOnColourEx, obj),
                        TryReadPropertyIntOnSta(MemberAttributeLoLightOffColourEx, obj))
                };
                obj.Effect3d = effect;
            }

            if (isCircle)
            {
                obj.EllipseStyleCode = TryReadPropertyIntOnSta(MemberAttributeEllipseStyle, obj);
                obj.StartAngle = TryReadPropertyIntOnSta(MemberAttributeStartAngle, obj);
                obj.EndAngle = TryReadPropertyIntOnSta(MemberAttributeEndAngle, obj);
            }
        }

        private string TryReadDisplayFormatOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(
                    MemberPropertiesDisplayValueTextGet,
                    (short)0, ComOut.Str());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            string format = result != null ? ToStringOrNull(result.Out(1)) : null;
            return string.IsNullOrEmpty(format) ? null : format;
        }

        private AlarmIndicatorProperties TryReadAlarmIndicatorOnSta(GraphicsPageObject obj)
        {
            var alarm = new AlarmIndicatorProperties
            {
                Enabled = TryReadPropertyBoolOnSta(MemberAlarmIndicatorGetEnabled, obj),
                Expr = TryReadPropertyStringOnSta(MemberAlarmIndicatorGetExpr, obj),
                FrameColor = TryReadPropertyIntOnSta(MemberAlarmIndicatorGetFrameColor, obj),
                BorderWidth = TryReadPropertyIntOnSta(MemberAlarmIndicatorGetBorderWidth, obj),
                BorderPadding = TryReadPropertyIntOnSta(MemberAlarmIndicatorGetBorderPadding, obj),
                BorderIsInside = TryReadPropertyBoolOnSta(MemberAlarmIndicatorGetBorderIsInside, obj),
                FlagEnabled = TryReadPropertyBoolOnSta(MemberAlarmIndicatorGetFlagEnabled, obj),
                FlagLocation = TryReadPropertyIntOnSta(MemberAlarmIndicatorGetFlagLocation, obj),
                EquipHierarchy = TryReadPropertyIntOnSta(MemberAlarmIndicatorGetEquipHierarchy, obj),
                Include = TryReadPropertyBoolOnSta(MemberAlarmIndicatorGetInclude, obj)
            };

            bool anyRead = alarm.Enabled.HasValue || alarm.Expr != null || alarm.FrameColor.HasValue
                || alarm.BorderWidth.HasValue || alarm.BorderPadding.HasValue || alarm.BorderIsInside.HasValue
                || alarm.FlagEnabled.HasValue || alarm.FlagLocation.HasValue || alarm.EquipHierarchy.HasValue
                || alarm.Include.HasValue;
            return anyRead ? alarm : null;
        }

        private DisplayValueProperties TryReadDisplayValueOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(
                    MemberPropertiesDisplayValueGet,
                    ComOut.Int16(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            return new DisplayValueProperties
            {
                Type = ToInt32OrNull(result.Out(0)),
                Values = new List<string>
                {
                    ToStringOrNull(result.Out(1)),
                    ToStringOrNull(result.Out(2)),
                    ToStringOrNull(result.Out(3)),
                    ToStringOrNull(result.Out(4)),
                    ToStringOrNull(result.Out(5))
                }
            };
        }

        /// <summary>
        /// Symbol Set read-back (ticket #45, ADR-0020 §1/§3): called only
        /// on <c>Set</c>-class objects. Reads mode + expressions A-E via
        /// <c>PropertiesSymbolSetGet</c>, then probes
        /// <c>PropertiesSymbolSetSymbolGetEx</c> across the mode's slot
        /// range (on_off 0..1, multistate 0..31, array/animated 0..255);
        /// a COM failure or empty element on a slot means "no frame",
        /// never an error. RPC session loss aborts inspection like the
        /// other rich reads.
        /// </summary>
        private SymbolSetProperties TryReadSymbolSetOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(
                    MemberPropertiesSymbolSetGet,
                    ComOut.Int16(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            int? type = ToInt32OrNull(result.Out(0));
            string mode = type.HasValue ? SymbolSetAnimation.ModeForTypeCode(type.Value) : null;
            int maxIndex = type.HasValue ? SymbolSetAnimation.MaxStateIndexForTypeCode(type.Value) : -1;
            if (maxIndex < 0) maxIndex = 31;

            var frames = new List<SymbolSetFrame>();
            for (int index = 0; index <= maxIndex; index++)
            {
                ComInvocationResult frameResult;
                try
                {
                    frameResult = InvokeOnSta(
                        MemberPropertiesSymbolSetSymbolGetEx,
                        (short)index, ComOut.Str(), ComOut.Str(), ComOut.Str());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                    continue; // unassigned slot: "no frame", not an error (ADR-0020 §3)
                }

                string element = ToStringOrNull(frameResult.Out(3));
                if (string.IsNullOrWhiteSpace(element)) continue;
                frames.Add(new SymbolSetFrame
                {
                    StateIndex = index,
                    ProjectName = ToStringOrNull(frameResult.Out(1)),
                    LibraryName = ToStringOrNull(frameResult.Out(2)),
                    SymbolName = element
                });
            }

            return new SymbolSetProperties
            {
                Type = type,
                Mode = mode,
                Expressions = new List<string>
                {
                    ToStringOrNull(result.Out(1)),
                    ToStringOrNull(result.Out(2)),
                    ToStringOrNull(result.Out(3)),
                    ToStringOrNull(result.Out(4)),
                    ToStringOrNull(result.Out(5))
                },
                Symbols = frames
            };
        }

        /// <summary>
        /// Fill-colour animation read-back (#46, ADR-0020 §6): omitted
        /// when every expression is empty (un-animated); otherwise states
        /// are read via <c>GetEx</c> across the mode range, treating a
        /// COM failure (notably the index-0 post-reopen persistence
        /// quirk) or an unassigned 0xFF000000 slot as unassigned, never
        /// as an error. RPC session loss still aborts inspection.
        /// </summary>
        private FillColorAnimationProperties TryReadFillColorAnimationOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(
                    MemberPropertiesFillColourGet,
                    ComOut.Int16(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(),
                    ComOut.Bool(), ComOut.Double(), ComOut.Double());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            if (result == null) return null;
            int? type = ToInt32OrNull(result.Out(0));
            if (!type.HasValue) return null;
            string mode = FillAndDisplayAnimationParser.FillColorCodeToMode(type.Value);
            if (mode == null) return null;

            var rawExpressions = new List<string>
            {
                ToStringOrNull(result.Out(1)) ?? string.Empty,
                ToStringOrNull(result.Out(2)) ?? string.Empty,
                ToStringOrNull(result.Out(3)) ?? string.Empty,
                ToStringOrNull(result.Out(4)) ?? string.Empty,
                ToStringOrNull(result.Out(5)) ?? string.Empty
            };
            List<string> expressions = FillAndDisplayAnimationParser.TrimTrailingEmptyExpressions(rawExpressions);
            if (expressions.Count == 0) return null;

            var dto = new FillColorAnimationProperties
            {
                ModeCode = type.Value,
                Expressions = expressions,
                RangeEnabled = result.OutBool(6) ?? false,
                RangeMin = result.OutDouble(7) ?? 0.0,
                RangeMax = result.OutDouble(8) ?? 0.0,
                States = new List<FillColorAnimationState>()
            };

            int maxIndex = FillAndDisplayAnimationParser.FillColorMaxIndex(type.Value);
            var states = new List<FillColorAnimationState>();
            for (int idx = 0; idx <= maxIndex; idx++)
            {
                ComInvocationResult stateResult;
                try
                {
                    stateResult = InvokeOnSta(
                        MemberPropertiesFillColourColourGetEx,
                        (short)idx, ComOut.Int32(), ComOut.Int32(), ComOut.Int16(), ComOut.Int16());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                    continue;
                }

                if (stateResult == null) continue;
                GraphicsColorValue color = GraphicsColorValue.DecodeOnOff(
                    stateResult.OutInt32(1), stateResult.OutInt32(2));
                if (color == null) continue;

                var state = new FillColorAnimationState { Index = idx, Color = color };
                if (type.Value == 3)
                {
                    state.Limit = stateResult.OutInt16(3) ?? 0;
                    state.OperatorCode = stateResult.OutInt16(4) ?? 0;
                }

                states.Add(state);
            }

            dto.States = states;
            return dto;
        }

        /// <summary>
        /// Fill-level read-back (#46): omitted when the expression is
        /// empty; background colour decoded via
        /// <see cref="GraphicsColorValue.DecodeOnOff"/> (the unassigned
        /// 0xFF000000 sentinel decodes to null, never a colour).
        /// Caller gates by <c>fill_level</c> compatibility.
        /// </summary>
        private FillLevelProperties TryReadFillLevelOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(
                    MemberPropertiesFillLevelGetEx,
                    ComOut.Str(), ComOut.Bool(), ComOut.Double(), ComOut.Double(),
                    ComOut.Int16(), ComOut.Int16(), ComOut.Int16(), ComOut.Int32(), ComOut.Int32());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            if (result == null) return null;
            string expression = ToStringOrNull(result.Out(0));
            if (string.IsNullOrEmpty(expression)) return null;

            return new FillLevelProperties
            {
                Expression = expression,
                RangeEnabled = result.OutBool(1) ?? false,
                RangeMin = result.OutDouble(2) ?? 0.0,
                RangeMax = result.OutDouble(3) ?? 0.0,
                OffsetMin = ToInt32OrNull(result.Out(4)) ?? 0,
                OffsetMax = ToInt32OrNull(result.Out(5)) ?? 0,
                DirectionCode = ToInt32OrNull(result.Out(6)) ?? 0,
                BackgroundColor = GraphicsColorValue.DecodeOnOff(result.OutInt32(7), result.OutInt32(8))
            };
        }

        /// <summary>
        /// Display-states read-back (#46): derived from the already-read
        /// <c>PropertiesDisplayValueGet</c> outs (<see cref="DisplayValueProperties"/>)
        /// so plain static Text objects (default type 0, expression "")
        /// never emit a spurious block and never probe TextGet. Only
        /// type 0 (on_off) / 1 (multistate) with a non-empty expression
        /// populates; non-empty text slots are included.
        /// </summary>
        private DisplayStatesProperties TryReadDisplayStatesOnSta(GraphicsPageObject obj, DisplayValueProperties displayValue)
        {
            if (displayValue == null || !displayValue.Type.HasValue) return null;
            int type = displayValue.Type.Value;
            if (type != 0 && type != 1) return null;

            List<string> expressions = FillAndDisplayAnimationParser.TrimTrailingEmptyExpressions(
                displayValue.Values ?? new List<string>());
            if (expressions.Count == 0) return null;

            int maxIndex = type == 0 ? 1 : 31;
            var states = new List<DisplayStateEntry>();
            for (int idx = 0; idx <= maxIndex; idx++)
            {
                ComInvocationResult result;
                try
                {
                    result = InvokeOnSta(
                        MemberPropertiesDisplayValueTextGet,
                        (short)idx, ComOut.Str());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                    continue;
                }

                if (result == null) continue;
                string text = ToStringOrNull(result.Out(1));
                if (!string.IsNullOrEmpty(text))
                {
                    states.Add(new DisplayStateEntry { Index = idx, Text = text });
                }
            }

            return new DisplayStatesProperties
            {
                ModeCode = type,
                Expressions = expressions,
                States = states
            };
        }

        private ButtonProperties TryReadButtonOnSta(GraphicsPageObject obj)
        {
            ButtonProperties button = null;

            try
            {
                ComInvocationResult result = InvokeOnSta(
                    MemberPropertiesButtonGet,
                    ComOut.Int16(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
                button = new ButtonProperties
                {
                    Type = ToInt32OrNull(result.Out(0)),
                    Text = ToStringOrNull(result.Out(1)),
                    TextFont = ToStringOrNull(result.Out(2)),
                    Library = ToStringOrNull(result.Out(3)),
                    SymbolName = ToStringOrNull(result.Out(4))
                };
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
            }

            try
            {
                // IG2 shape: name-based IDispatch resolves the 6-param
                // member (5 outs + Bool custom-fill), proven live in
                // ADR 0015 Lane C; the IG1 7-param shape is unreachable.
                ComInvocationResult result = InvokeOnSta(
                    MemberPropertiesButtonGetEx,
                    ComOut.Int16(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Bool());
                if (button == null) button = new ButtonProperties();
                int? type = ToInt32OrNull(result.Out(0));
                if (type.HasValue) button.Type = type;
                string text = ToStringOrNull(result.Out(1));
                if (text != null) button.Text = text;
                string textFont = ToStringOrNull(result.Out(2));
                if (textFont != null) button.TextFont = textFont;
                string library = ToStringOrNull(result.Out(3));
                if (library != null) button.Library = library;
                string symbolName = ToStringOrNull(result.Out(4));
                if (symbolName != null) button.SymbolName = symbolName;
                bool? customFill = ToBooleanOrNull(result.Out(5));
                if (customFill.HasValue) button.CustomFillColor = customFill;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
            }

            if (button == null) return null;
            bool anyRead = button.Type.HasValue || button.Text != null || button.TextFont != null
                || button.Library != null || button.SymbolName != null || button.CustomFillColor.HasValue;
            return anyRead ? button : null;
        }

        /// <summary>
        /// Multi-action touch read-back (ticket #47): probe Up=0, Down=1,
        /// Repeat=2 failing-safe per action (RPC loss still aborts). The
        /// legacy <see cref="GraphicsPageObject.Touch"/> keeps the exact
        /// V1–V3 Down-action shape; <see cref="GraphicsPageObject.TouchActions"/>
        /// is set only when at least one action has a non-empty expression.
        /// <c>nRepeatRate</c> always reads back 0 in Citect (ADR-0020 §1)
        /// and is carried verbatim here; inspect mapping omits 0.
        /// </summary>
        private void PopulateTouchOnSta(GraphicsPageObject obj)
        {
            TouchProperties downRead = null;
            var actions = new MultiTouchSpec();
            foreach (short action in new short[] { TouchActions.Up, TouchActions.Down, TouchActions.Repeat })
            {
                ComInvocationResult result;
                try
                {
                    result = InvokeOnSta(
                        MemberPropertiesInputTouchGet,
                        action, ComOut.Str(), ComOut.Str(), ComOut.Int16());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                    continue;
                }

                var read = new TouchProperties
                {
                    Action = action,
                    Expression = ToStringOrNull(result.Out(1)),
                    LogMessage = ToStringOrNull(result.Out(2)),
                    RepeatRate = ToInt32OrNull(result.Out(3))
                };
                if (action == TouchActions.Down)
                {
                    downRead = read;
                }

                if (!string.IsNullOrEmpty(read.Expression))
                {
                    var spec = new TouchActionSpec
                    {
                        Expression = read.Expression,
                        LogMessage = read.LogMessage,
                        RepeatRate = read.RepeatRate
                    };
                    if (action == TouchActions.Up) actions.Up = spec;
                    else if (action == TouchActions.Down) actions.Down = spec;
                    else actions.Repeat = spec;
                }
            }

            obj.Touch = downRead;
            obj.TouchActions = actions.HasAnyExpression ? actions : null;
        }

        /// <summary>
        /// Transformation/slider read-back (ticket #47): probe actions
        /// 0..7 failing-safe per action; an axis is surfaced only when its
        /// expression is non-empty (empty expression is the disable signal,
        /// ADR-0020 §5), keeping un-animated objects compact. Centre values
        /// are only meaningful on scaling/rotation/slider-rotational axes
        /// (ADR-0020 §1 storage quirks), so they are read there only.
        /// </summary>
        private void PopulateTransformationsOnSta(GraphicsPageObject obj)
        {
            var movement = new MovementAnimationSpec();
            var scaling = new ScalingAnimationSpec();
            var slider = new SliderAnimationSpec();
            TransformationAxisSpec rotation = null;

            for (short action = 0; action <= 7; action++)
            {
                ComInvocationResult result;
                try
                {
                    result = InvokeOnSta(
                        MemberPropertiesTransformationGet,
                        action, ComOut.Str(), ComOut.Bool(), ComOut.Double(), ComOut.Double(),
                        ComOut.Int16(), ComOut.Int16(), ComOut.Bool(), ComOut.Int16(), ComOut.Int16());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                    continue;
                }

                string expression = ToStringOrNull(result.Out(1));
                if (string.IsNullOrEmpty(expression))
                {
                    continue;
                }

                bool isSlider = action >= TransformationActions.SliderHorizontal;
                bool centreCapable = action == TransformationActions.MovementRotational
                    || action == TransformationActions.ScalingHorizontal
                    || action == TransformationActions.ScalingVertical
                    || action == TransformationActions.SliderRotational;
                var axis = new TransformationAxisSpec
                {
                    Expression = expression,
                    RangeMin = ToDoubleOrNull(result.Out(3)),
                    RangeMax = ToDoubleOrNull(result.Out(4)),
                    OffsetMin = ToInt32OrNull(result.Out(5)),
                    OffsetMax = ToInt32OrNull(result.Out(6))
                };
                bool? rangeOrUpdate = ToBooleanOrNull(result.Out(2));
                if (isSlider) axis.ContinuousUpdate = rangeOrUpdate;
                else axis.RangeEnabled = rangeOrUpdate;
                if (centreCapable)
                {
                    axis.CustomCentre = ToBooleanOrNull(result.Out(7));
                    axis.CentreOffsetRight = ToInt32OrNull(result.Out(8));
                    axis.CentreOffsetDown = ToInt32OrNull(result.Out(9));
                }

                switch (action)
                {
                    case TransformationActions.MovementHorizontal: movement.Horizontal = axis; break;
                    case TransformationActions.MovementVertical: movement.Vertical = axis; break;
                    case TransformationActions.MovementRotational: rotation = axis; break;
                    case TransformationActions.ScalingHorizontal: scaling.Horizontal = axis; break;
                    case TransformationActions.ScalingVertical: scaling.Vertical = axis; break;
                    case TransformationActions.SliderHorizontal: slider.Horizontal = axis; break;
                    case TransformationActions.SliderVertical: slider.Vertical = axis; break;
                    default: slider.Rotational = axis; break;
                }
            }

            if (movement.Horizontal != null || movement.Vertical != null) obj.Movement = movement;
            if (scaling.Horizontal != null || scaling.Vertical != null) obj.Scaling = scaling;
            if (rotation != null) obj.Rotation = rotation;
            if (slider.Horizontal != null || slider.Vertical != null || slider.Rotational != null) obj.Slider = slider;
        }

        /// <summary>
        /// Access read-back (ticket #47) via the Ex general getter (six
        /// BSTR outs) plus <c>PropertiesAccessDisableGet</c>, failing-safe
        /// per lane. Returns null when every general field is empty
        /// (area/privilege <c>""</c>/<c>"0"</c> count as default-empty) and
        /// the disable expression is empty with insufficient-privilege off.
        /// </summary>
        private AccessSpec TryReadAccessOnSta(GraphicsPageObject obj)
        {
            var access = new AccessSpec();
            bool anyGeneralRead = false;
            try
            {
                ComInvocationResult result = InvokeOnSta(
                    MemberPropertiesAccessGeneralGetEx,
                    ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
                access.Name = ToStringOrNull(result.Out(0));
                access.Description = ToStringOrNull(result.Out(1));
                access.Tooltip = ToStringOrNull(result.Out(2));
                access.Area = ToStringOrNull(result.Out(3));
                access.Privilege = ToStringOrNull(result.Out(4));
                access.LogDevice = ToStringOrNull(result.Out(5));
                anyGeneralRead = true;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
            }

            bool anyDisableRead = false;
            try
            {
                ComInvocationResult result = InvokeOnSta(
                    MemberPropertiesAccessDisableGet,
                    ComOut.Str(), ComOut.Bool(), ComOut.Int16());
                int? styleCode = ToInt32OrNull(result.Out(2));
                access.Disable = new AccessDisableSpec
                {
                    Expression = ToStringOrNull(result.Out(0)),
                    InsufficientPrivilege = ToBooleanOrNull(result.Out(1)),
                    Style = styleCode.HasValue ? AccessDisableStyles.StyleName(styleCode.Value) : null
                };
                anyDisableRead = true;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
            }

            if (!anyGeneralRead && !anyDisableRead) return null;
            if (IsAccessEmpty(access)) return null;
            return access;
        }

        private static bool IsAccessEmpty(AccessSpec access)
        {
            if (access == null) return true;
            bool generalEmpty = string.IsNullOrEmpty(access.Name)
                && string.IsNullOrEmpty(access.Description)
                && string.IsNullOrEmpty(access.Tooltip)
                && IsDefaultEmptyAreaPrivilege(access.Area)
                && IsDefaultEmptyAreaPrivilege(access.Privilege)
                && string.IsNullOrEmpty(access.LogDevice);
            bool disableEmpty = access.Disable == null
                || (string.IsNullOrEmpty(access.Disable.Expression)
                    && access.Disable.InsufficientPrivilege != true);
            return generalEmpty && disableEmpty;
        }

        private static bool IsDefaultEmptyAreaPrivilege(string value)
        {
            return string.IsNullOrEmpty(value) || string.Equals(value.Trim(), "0", StringComparison.Ordinal);
        }

        private static double? ToDoubleOrNull(object value)
        {
            if (value == null) return null;
            try
            {
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private AccessGeneralProperties TryReadAccessGeneralOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(
                    MemberPropertiesAccessGeneralGet,
                    ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Int16(), ComOut.Int16(), ComOut.Str());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }

            return new AccessGeneralProperties
            {
                Name = ToStringOrNull(result.Out(0)),
                Description = ToStringOrNull(result.Out(1)),
                Tooltip = ToStringOrNull(result.Out(2)),
                Area = ToInt32OrNull(result.Out(3)),
                Privilege = ToInt32OrNull(result.Out(4)),
                LogDevice = ToStringOrNull(result.Out(5))
            };
        }

        private void PopulateGenieIdentityOnSta(GraphicsPageObject obj)
        {
            ComInvocationResult result;
            try
            {
                // (BSTR in project, BSTR out library, BSTR out name,
                // I2 out kind) - live-proven on Genie objects only
                // (ADR 0015 Lane C: [BOILER, Smoke, 1]).
                result = InvokeOnSta(
                    MemberLibraryObjectName,
                    obj.ProjectName, ComOut.Str(), ComOut.Str(), ComOut.Int16());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return;
            }

            obj.GenieLibrary = ToStringOrNull(result.Out(1));
            obj.GenieName = ToStringOrNull(result.Out(2));
            obj.GenieKind = ToInt32OrNull(result.Out(3));
        }

        private int? TryReadMethodIntOnSta(string member, GraphicsPageObject obj)
        {
            try
            {
                return ToInt32OrNull(InvokeOnSta(member).ReturnValue);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }
        }

        private int? TryReadPropertyIntOnSta(string member, GraphicsPageObject obj)
        {
            return ToInt32OrNull(TryReadPropertyValueOnSta(member, obj));
        }

        private string TryReadPropertyStringOnSta(string member, GraphicsPageObject obj)
        {
            return ToStringOrNull(TryReadPropertyValueOnSta(member, obj));
        }

        private bool? TryReadPropertyBoolOnSta(string member, GraphicsPageObject obj)
        {
            return ToBooleanOrNull(TryReadPropertyValueOnSta(member, obj));
        }

        private object TryReadPropertyValueOnSta(string member, GraphicsPageObject obj)
        {
            try
            {
                ComInvocationResult result = _invoker.InvokePropertyGet(_application, member);
                return result != null ? result.ReturnValue : null;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw BuilderSessionLost(ex, obj.ProjectName, obj.PageName, obj.AnimationNumber);
                return null;
            }
        }

        private static bool IsRpcSessionLoss(ComInvocationException ex)
        {
            return ex != null && (ex.HResultCode == RpcCallFailedHResult || ex.HResultCode == RpcServerUnavailableHResult);
        }

        /// <summary>
        /// Session-loss handling for rich inspection (ticket #27):
        /// mark the session unverified so the next attach re-verifies,
        /// and fail the whole inspection with internal_error naming
        /// the RPC failure — never return empty/partial objects as
        /// success after the Builder died mid-read.
        /// </summary>
        private ToolException BuilderSessionLost(ComInvocationException ex, string projectName, string pageName, int? an)
        {
            // Runs on the STA thread (all rich-inspection reads do):
            // clear the dead RCW so the next call re-binds instead of
            // forever invoking the corpse of the exited Builder.
            ResetComSessionOnSta();
            string hresult = "0x" + ex.HResultCode.ToString("X8");
            var details = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "page_name", pageName },
                { "reason", "builder_session_lost" },
                { "member", ex.Member },
                { "hresult", hresult }
            };
            if (an.HasValue) details["an"] = an.Value;

            string message = "Graphics Builder COM session was lost during Graphics Page inspection (RPC failure "
                + hresult + " on '" + (ex.Member ?? "?") + "') for Page '" + (pageName ?? "(unknown)")
                + "' in Project '" + (projectName ?? "(unknown)")
                + "'; the session was marked unverified and the next call re-verifies. Partial inspection results were not returned.";
            if (!string.IsNullOrEmpty(ex.Description))
            {
                message += " Server reported: " + ex.Description;
            }

            return new ToolException(ToolErrorCode.InternalError, message, details);
        }

        private static int? ToInt32OrNull(object value)
        {
            if (value == null) return null;
            try
            {
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool? ToBooleanOrNull(object value)
        {
            if (value == null) return null;
            try
            {
                return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ToStringOrNull(object value)
        {
            if (value == null) return null;
            string text = value as string;
            if (text != null) return text;
            try
            {
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Genie schema probing (library property enumeration; read-only,
        // opens no page and persists nothing — see ADR 0007)
        // ------------------------------------------------------------------

        public GenieSchema ProbeGenieSchema(string projectName, string genieName)
        {
            return ProbeGenieSchema(projectName, genieName, null);
        }

        public GenieSchema ProbeGenieSchema(string projectName, string genieName, string libraryName)
        {
            RequireProjectName(projectName);
            if (string.IsNullOrWhiteSpace(genieName)) throw new ArgumentException("A Genie name is required.", "genieName");
            string libraryFilter = string.IsNullOrWhiteSpace(libraryName) ? null : libraryName.Trim();

            string cacheKey = projectName + "|" + genieName + "|" + (libraryFilter ?? string.Empty);
            lock (_stateGate)
            {
                GenieSchema cached;
                if (_schemaCache.TryGetValue(cacheKey, out cached)) return cached;
            }

            GenieSchema schema = RunSta<GenieSchema>("ProbeGenieSchema", _probeTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                foreach (string chainProject in IncludeChainOnSta(projectName))
                {
                    string directory = _host.ResolveProjectDirectory(chainProject);
                    if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) continue;

                    IEnumerable<string> libraries = libraryFilter != null
                        ? (IEnumerable<string>)new[] { libraryFilter }
                        : LibraryStems(directory);
                    foreach (string library in libraries)
                    {
                        List<GenieParameter> properties = TryReadGeniePropertiesOnSta(chainProject, library, genieName);
                        if (properties != null && properties.Count > 0)
                        {
                            var names = new List<string>();
                            foreach (GenieParameter parameter in properties)
                            {
                                names.Add(parameter.Name);
                            }

                            return new GenieSchema
                            {
                                GenieName = genieName,
                                SubstitutionParameters = names,
                                Parameters = properties,
                                LibraryName = library,
                                SourceProject = chainProject
                            };
                        }
                    }
                }

                return null;
            });

            if (schema == null)
            {
                var details = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "genie_name", genieName }
                };
                if (libraryFilter != null)
                {
                    details["library_name"] = libraryFilter;
                }

                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Genie '" + genieName + "' was not found in Project '" + projectName + "' or its Include chain"
                        + (libraryFilter != null ? " library '" + libraryFilter + "'" : string.Empty) + ".",
                    details);
            }

            lock (_stateGate)
            {
                _schemaCache[cacheKey] = schema;
            }

            return schema;
        }

        /// <summary>
        /// Cross-project read-only probe (Phase I): binds the running
        /// instance (launching when none is running, without selecting
        /// any project) and reads the named library object's
        /// properties in the source project's context. No attach
        /// verification and no `ProjectSelect` — selection is neither
        /// required nor changed; this lane exists solely so mutation
        /// validation can probe an explicit `library_project_name`
        /// source while the target project stays selected (the
        /// placement itself still runs under the normal same-project
        /// attach rule for the target).
        /// </summary>
        public GenieSchema ProbeGenieSchemaInSourceProject(string sourceProjectName, string libraryName, string genieName)
        {
            RequireProjectName(sourceProjectName);
            if (string.IsNullOrWhiteSpace(libraryName)) throw new ArgumentException("A library name is required.", "libraryName");
            if (string.IsNullOrWhiteSpace(genieName)) throw new ArgumentException("A Genie name is required.", "genieName");
            string library = libraryName.Trim();
            string genie = genieName.Trim();

            return RunSta<GenieSchema>("ProbeGenieSchemaInSourceProject", _probeTimeout, delegate
            {
                EnsureBoundOnSta();
                List<GenieParameter> properties = TryReadGeniePropertiesOnSta(sourceProjectName, library, genie);
                if (properties == null || properties.Count == 0)
                {
                    return null;
                }

                var names = new List<string>();
                foreach (GenieParameter parameter in properties)
                {
                    names.Add(parameter.Name);
                }

                return new GenieSchema
                {
                    GenieName = genie,
                    SubstitutionParameters = names,
                    Parameters = properties,
                    LibraryName = library,
                    SourceProject = sourceProjectName
                };
            });
        }

        /// <summary>
        /// Create and save a **Graphics Page** through the proven
        /// Extensibility surface (ticket #14 research: `CtDraw32.TLB`
        /// members + `Bin\Help\Citect SCADA\Content\PageNew.html` /
        /// `PageSaveAs.html`): `PageNew(Project, Style, Template,
        /// Resolution, Titlebar, Linked)` creates the page — for a blank
        /// page (no style) via the live-proven help-example shape
        /// `PageNew("Include", "Standard", "blank", 2, true, true)`
        /// (Phase P: empty-args shapes throw DISP_E_EXCEPTION live) —
        /// and `PageSaveAs(Project, Page)` persists it under its name
        /// (writing the `.ctg` file and PAGES row). Resolution 0 =
        /// Default; Titlebar/Linked are set for template-based pages so
        /// the page stays linked to its **Template**. The new page is
        /// left active (and verified) for follow-on editing; the caller
        /// owns existence guards and backups. Live proof is deferred
        /// to the hardening ticket while a user Builder session runs.
        /// </summary>
        public void CreateGraphicsPage(string projectName, string pageName, string templateProjectName, string templateStyle, string templateName)
        {
            RequireProjectName(projectName);
            RequirePageName(pageName);
            string style = string.IsNullOrWhiteSpace(templateStyle) ? null : templateStyle.Trim();
            string template = string.IsNullOrWhiteSpace(templateName) ? null : templateName.Trim();
            string templateProject = string.IsNullOrWhiteSpace(templateProjectName) ? projectName : templateProjectName.Trim();
            ThrowIfModalDialog();
            RunSta<bool>("CreateGraphicsPage", _pageTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                if (style == null)
                {
                    // Live Phase P (ticket #17): the empty-args blank
                    // shape PageNew(project, "", "", 0, false, false)
                    // throws DISP_E_EXCEPTION (0x80020009) in the
                    // embedded Builder, as does ("", "blank", 2, true,
                    // true). The installed PageNew help-example shape
                    // PageNew("Include", "Standard", "blank", 2, true,
                    // true) persists the .ctg in the same live session;
                    // PageSaveAs below still saves into projectName.
                    InvokeOnSta(MemberPageNew, "Include", "Standard", "blank", (short)2, true, true);
                }
                else
                {
                    string chosenTemplate = template ?? PickDefaultTemplateOnSta(templateProject, style);
                    // Resolution=2 (SVGA) per the PageNew help example;
                    // live-proven ticket #17 Phase J (Resolution=0
                    // template/blank forms threw DISP_E_EXCEPTION in
                    // the embedded Builder).
                    InvokeOnSta(MemberPageNew, templateProject, style, chosenTemplate, (short)2, true, true);
                }

                InvokeOnSta(MemberPageSaveAs, projectName, pageName);
                string active = SafeReadPageNameOnSta();
                if (!string.Equals(active, pageName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Builder did not activate Page '" + pageName + "' in Project '" + projectName + "' after PageSaveAs (active page: '" + (active ?? "(none)") + "').",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "page_name", pageName },
                            { "active_page", active }
                        });
                }

                MarkVerified(projectName, pageName);
                return true;
            });
        }

        /// <summary>
        /// Copy a **Graphics Page** to a new identity in the same
        /// **Project** through the spike-proven lane (ADR 0015 Lane B,
        /// ticket #26): `PageOpen(Project, Source)` + `PageSaveAs(
        /// Project, Target)` creates the target `.ctg`/`.ctF` pair and
        /// one PAGES row with objects/ANs preserved. The target is
        /// left active (and verified); the caller owns existence
        /// guards, backups, and post-copy verification.
        /// </summary>
        public void CopyGraphicsPage(string projectName, string sourcePageName, string targetPageName)
        {
            RequireProjectName(projectName);
            RequirePageName(sourcePageName);
            RequirePageName(targetPageName);
            ThrowIfModalDialog();
            RunSta<bool>("CopyGraphicsPage", _pageTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                InvokeOnSta(MemberPageOpen, projectName, sourcePageName);
                InvokeOnSta(MemberPageSaveAs, projectName, targetPageName);
                string active = SafeReadPageNameOnSta();
                if (!string.Equals(active, targetPageName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Builder did not activate Page '" + targetPageName + "' in Project '" + projectName + "' after PageSaveAs copy from '" + sourcePageName + "' (active page: '" + (active ?? "(none)") + "').",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "source_page_name", sourcePageName },
                            { "page_name", targetPageName },
                            { "target_page_name", targetPageName },
                            { "active_page", active }
                        });
                }

                MarkVerified(projectName, targetPageName);
                return true;
            });
        }

        /// <summary>
        /// Close the named page when it is active, via the help-proven
        /// no-argument `PageClose` member (ticket #26 delete fallback;
        /// `PageDelete` is live-dead per ADR 0015 Lane B and is never
        /// invoked). A page that is not active is a no-op. After a
        /// close the active page is re-read and must no longer be the
        /// named page, otherwise the close is reported as unverified.
        /// </summary>
        public void CloseGraphicsPage(string projectName, string pageName)
        {
            RequireProjectName(projectName);
            RequirePageName(pageName);
            ThrowIfModalDialog();
            RunSta<bool>("CloseGraphicsPage", _pageTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                string active = SafeReadPageNameOnSta();
                if (!string.Equals(active, pageName, StringComparison.OrdinalIgnoreCase))
                {
                    // Not the active page: nothing to close (the page
                    // identity includes its Project, already verified).
                    MarkVerified(projectName, active);
                    return true;
                }

                ComInvocationResult result = InvokeOnSta(MemberPageClose);
                object returnValue = result != null ? result.ReturnValue : null;
                long code = 0;
                bool hasCode = false;
                if (returnValue is int) { code = (int)returnValue; hasCode = true; }
                else if (returnValue is long) { code = (long)returnValue; hasCode = true; }
                else if (returnValue is short) { code = (short)returnValue; hasCode = true; }

                if (hasCode && code != 0)
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Builder PageClose returned " + code + " while closing Page '" + pageName + "' in Project '" + projectName + "'.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "page_name", pageName },
                            { "member", MemberPageClose },
                            { "return_value", code }
                        });
                }

                string after = SafeReadPageNameOnSta();
                if (string.Equals(after, pageName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Builder still reports Page '" + pageName + "' active in Project '" + projectName + "' after PageClose (close unverified).",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "page_name", pageName },
                            { "active_page", after }
                        });
                }

                MarkVerified(projectName, after);
                return true;
            });
        }

        // ------------------------------------------------------------------
        // Compile / Pack
        // ------------------------------------------------------------------

        public CompileReport ProjectCompile(string projectName)
        {
            return ProjectCompile(projectName, false);
        }

        public CompileReport ProjectCompile(string projectName, bool forceFull)
        {
            RequireProjectName(projectName);
            ThrowIfModalDialog();

            // Issue #83: capture compilersummary.xml age before dispatch
            // so a hollow force_full dispatch (CtCmp32 spawned but the
            // standalone-shape compile emitted nothing and advanced no
            // summary — live evidence) can fall back to direct CtCmp32.
            string summaryPath = null;
            DateTime? summaryMtimeBefore = null;
            try
            {
                string dir = _host.ResolveProjectDirectory(projectName);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    summaryPath = Path.Combine(dir, "compilersummary.xml");
                    if (File.Exists(summaryPath))
                    {
                        summaryMtimeBefore = File.GetLastWriteTimeUtc(summaryPath);
                    }
                }
            }
            catch (Exception)
            {
                summaryPath = null;
                summaryMtimeBefore = null;
            }

            string failureText = null;
            RunSta<bool>("ProjectCompile", _compileTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                try
                {
                    InvokeOnSta(MemberProjectCompile);
                    return true;
                }
                catch (ComInvocationException ex)
                {
                    failureText = ex.Description ?? ex.Message;
                    return false;
                }
            });

            bool passed = failureText == null;
            if (passed)
            {
                Action compilerModalTick = delegate
                {
                    ThrowIfModalDialog();
                    // Issue #82 (Probe 2): on force_full the
                    // "Nothing to compile" compiler modal gets the
                    // strict Yes (ctrl 6) fallback click first;
                    // any other compiler modal still fails fast.
                    if (forceFull && _watchdog.TryDismissNothingToCompileDialog())
                    {
                        return;
                    }

                    ModalDialogInfo compilerModal = _watchdog.ProbeCompilerModalNow();
                    if (compilerModal != null)
                    {
                        throw new ToolException(
                            ToolErrorCode.BuilderModalDialog,
                            "CtCmp32 is showing a blocking dialog while compiling Project '" + projectName + "'.",
                            new Dictionary<string, object>
                            {
                                { "process", ModalDialogWatchdog.CompilerProcessName },
                                { "title", compilerModal.Title },
                                { "text", compilerModal.Text }
                            });
                    }
                };
                bool sawCompiler = false;
                Func<bool> compilerProbe = delegate
                {
                    bool running = CompilerProcessRunning();
                    if (running) sawCompiler = true;
                    return running;
                };
                bool compilerCompleted = WaitForCompilerExit(
                    _compileTimeout,
                    compilerProbe,
                    delegate { return DateTime.UtcNow; },
                    delegate { Thread.Sleep(250); },
                    compilerModalTick);
                if (!compilerCompleted)
                {
                    // Never report a compile result from a possibly-incomplete
                    // Errlog.dbf: CtCmp32 outlived the wait budget (live Phase O
                    // evidence). Surface an honest timeout instead of a
                    // false success read from stale/empty diagnostics.
                    bool studioRunning = StudioProcessRunning();
                    string message = "Timed out waiting for CtCmp32 to finish compiling Project '" + projectName
                        + "'; compile may still be running in Graphics Builder. Errlog.dbf was not read.";
                    if (studioRunning)
                    {
                        message += " Citect Studio was open during compile; closing Studio and retrying may allow the compiler to finish.";
                    }

                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        message,
                        new Dictionary<string, object>
                        {
                            { "operation", "ProjectCompile" },
                            { "reason", "compiler_wait_timeout" },
                            { "timeout_seconds", (int)_compileTimeout.TotalSeconds },
                            { "studio_running", studioRunning },
                            {
                                "visible_windows",
                                _watchdog.SnapshotVisibleWindows(
                                    ModalDialogWatchdog.BuilderProcessName,
                                    ModalDialogWatchdog.CompilerProcessName).Cast<object>().ToList()
                            }
                        });
                }

                bool summaryAdvanced = false;
                try
                {
                    if (summaryPath != null && File.Exists(summaryPath))
                    {
                        DateTime after = File.GetLastWriteTimeUtc(summaryPath);
                        summaryAdvanced = !summaryMtimeBefore.HasValue || after > summaryMtimeBefore.Value;
                    }
                }
                catch (Exception)
                {
                    summaryAdvanced = false;
                }

                if (!summaryAdvanced && (!sawCompiler || forceFull))
                {
                    // Issue #83 live-gate hardening: in the standalone
                    // Builder shape (CtDraw32 /I<ini> /e without a
                    // Studio-first Project Editor host) the
                    // ProjectCompile COM dispatch can return S_OK as a
                    // hollow Passed report — CtCmp32 spawned but exited
                    // without emitting binaries or advancing
                    // compilersummary.xml (live evidence: ~4s attempts,
                    // raw_text empty, zero .RDB, summary unchanged).
                    // Only fall back when compilersummary.xml did not
                    // advance (so a fast incremental compile that already
                    // succeeded is never re-invoked).
                    int? fallbackExitCode = TryDirectCtCmp32Fallback(projectName, compilerModalTick);
                    if (fallbackExitCode.HasValue && fallbackExitCode.Value != 0)
                    {
                        passed = false;
                        string exitMsg = "Direct CtCmp32 fallback exited with code "
                            + fallbackExitCode.Value.ToString(CultureInfo.InvariantCulture) + ".";
                        failureText = CombineRawText(failureText, exitMsg);
                    }
                }
            }

            string raw;
            if (passed)
            {
                raw = _watchdog.ReadCompileWindowText() ?? string.Empty;
            }
            else
            {
                // ADR 0007 raw-text sources: EXCEPINFO on failure (kept
                // above) plus the Compile Errors window text, which carries
                // the per-message fields when EXCEPINFO is generic. Merge
                // both (deduplicated) so no captured text is lost.
                raw = CombineRawText(failureText, _watchdog.ReadCompileWindowText());
            }

            return new CompileReport
            {
                ProjectName = projectName,
                Passed = passed,
                Diagnostics = ParseDiagnostics(raw),
                RawOutput = raw
            };
        }

        /// <summary>
        /// Direct CtCmp32 fallback for hollow ProjectCompile dispatches
        /// (Issue #83; ADR-0024 spike form): launches
        /// `CtCmp32.exe /I"&lt;resolver ini&gt;" &lt;Project&gt;` with cwd =
        /// the Project directory, then waits under the same compiler
        /// modal tick (strict Yes fallback on force_full lives in the
        /// tick). Skips cleanly when the exe, ini, or Project directory
        /// cannot be resolved on disk — offline fakes and hosts without
        /// a vendor install keep the historical no-op behaviour. A
        /// fallback launch failure is logged, never thrown: the
        /// caller's Errlog/RDB verdict remains the judge.
        /// </summary>
        private int? TryDirectCtCmp32Fallback(string projectName, Action compilerModalTick)
        {
            Process launched = null;
            try
            {
                string home = null;
                try
                {
                    ResolvedPath homePath = _host.ResolveCitectHomePath();
                    home = homePath != null ? homePath.Path : null;
                }
                catch (Exception)
                {
                    home = null;
                }

                string exe = string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, "Bin", "CtCmp32.exe");
                string iniPath = CitectIniPathResolver.ResolveDefaultIniPath(_host);
                string projectDirectory = null;
                try
                {
                    projectDirectory = _host.ResolveProjectDirectory(projectName);
                }
                catch (Exception)
                {
                    projectDirectory = null;
                }

                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)
                    || string.IsNullOrWhiteSpace(iniPath) || !File.Exists(iniPath)
                    || string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
                {
                    LogInfo(
                        "Direct CtCmp32 fallback skipped for Project '" + projectName
                        + "' (exe='" + (exe ?? "(null)") + "', ini='" + (iniPath ?? "(null)")
                        + "', projectDir='" + (projectDirectory ?? "(null)") + "').");
                    return null;
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "/I\"" + iniPath + "\" \"" + projectName + "\"",
                    WorkingDirectory = projectDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                launched = Process.Start(startInfo);
                LogInfo(
                    "ProjectCompile dispatch produced no CtCmp32 process; launched direct CtCmp32 fallback (PID "
                    + (launched != null ? launched.Id.ToString() : "(unknown)") + ") for Project '" + projectName + "'.");

                bool sawCompiler = false;
                Func<bool> compilerProbe = delegate
                {
                    bool running = CompilerProcessRunning();
                    if (running) sawCompiler = true;
                    return running;
                };
                bool completed = WaitForCompilerExit(
                    _compileTimeout,
                    compilerProbe,
                    delegate { return DateTime.UtcNow; },
                    delegate { Thread.Sleep(250); },
                    compilerModalTick);
                if (!completed)
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Timed out waiting for direct CtCmp32 fallback to finish compiling Project '" + projectName
                        + "'; compile may still be running. Errlog.dbf was not read.",
                        new Dictionary<string, object>
                        {
                            { "operation", "ProjectCompileDirectFallback" },
                            { "reason", "compiler_wait_timeout" },
                            { "timeout_seconds", (int)_compileTimeout.TotalSeconds },
                            { "studio_running", StudioProcessRunning() }
                        });
                }

                if (!sawCompiler)
                {
                    LogWarning(
                        "Direct CtCmp32 fallback for Project '" + projectName
                        + "' exited without an observed compiler window; the Errlog/.RDB verdict upstream decides success.");
                }

                if (launched != null)
                {
                    try
                    {
                        if (!launched.HasExited)
                        {
                            launched.WaitForExit(2000);
                        }

                        if (launched.HasExited)
                        {
                            return launched.ExitCode;
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore exit-code inspection errors on already-disposed handles.
                    }
                }

                return null;
            }
            catch (ToolException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogWarning(
                    "Direct CtCmp32 fallback for Project '" + projectName + "' failed: "
                    + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
            finally
            {
                if (launched != null)
                {
                    launched.Dispose();
                }
            }
        }

        /// <summary>
        /// Explicit project switch (Issue #82, ADR-0025 Probe 3):
        /// attach/launch through the existing activation seam
        /// (<see cref="ReadSelectedProjectOnSta"/> /
        /// <see cref="EnsureBoundOnSta"/>) WITHOUT the fail-closed
        /// mismatch throw, capture <c>ProjectSelected</c> before,
        /// invoke <c>ProjectSelect</c> once only when the current
        /// selection matches neither the registry name nor
        /// <paramref name="expectedInternalName"/>, then poll the
        /// readback within the injectable settle budget. The
        /// <c>ProjectSelect</c> return value (S_OK / VT_EMPTY even
        /// for bogus names, Probe 3) is discarded — readback is the
        /// only signal. No move after the poll →
        /// <c>builder_project_mismatch</c> explaining the
        /// Studio-embedded lock.
        /// </summary>
        public BuilderProjectSelectionResult SelectProject(string projectName, string expectedInternalName)
        {
            RequireProjectName(projectName);
            ThrowIfModalDialog();
            return RunSta<BuilderProjectSelectionResult>("SelectProject", _attachTimeout, delegate
            {
                string previous = ReadSelectedProjectOnSta();
                if (SelectedMatchesSelection(previous, projectName, expectedInternalName))
                {
                    if (_launchedByUs)
                    {
                        _launchSelectDone = true;
                    }

                    TrySuppressPropertyDialogsOnSta();
                    MarkVerified(projectName, _verifiedPage);
                    return new BuilderProjectSelectionResult
                    {
                        SelectedProject = projectName,
                        PreviousProject = previous,
                        Switched = false,
                        ProjectSelectedReadback = previous,
                        ExpectedInternalName = expectedInternalName
                    };
                }

                // Exactly one select attempt; its return value proves nothing.
                InvokeOnSta(MemberProjectSelect, projectName);
                string after = ReadSelectedProjectOnSta();

                if (_projectSelectSettleTimeout > TimeSpan.Zero)
                {
                    DateTime deadline = DateTime.UtcNow.Add(_projectSelectSettleTimeout);
                    while (!SelectedMatchesSelection(after, projectName, expectedInternalName)
                        && DateTime.UtcNow < deadline)
                    {
                        Thread.Sleep(_projectSelectPollIntervalMs);
                        after = ReadSelectedProjectOnSta();
                    }
                }

                if (!SelectedMatchesSelection(after, projectName, expectedInternalName))
                {
                    MarkUnverified();
                    throw new ToolException(
                        ToolErrorCode.BuilderProjectMismatch,
                        "Graphics Builder did not switch to Project '" + projectName + "': ProjectSelected still reports '"
                            + (after ?? "(none)") + "' after ProjectSelect. In Studio-embedded (/e) Graphics Builder, "
                            + "project selection is locked to Citect Studio and ProjectSelect silently does nothing; "
                            + "close Citect Studio and use a standalone Graphics Builder, then retry select_builder_project. "
                            + "Builder was left on Project '" + (after ?? "(none)") + "'.",
                        new Dictionary<string, object>
                        {
                            { "expected_project", projectName },
                            { "expected_internal_name", expectedInternalName },
                            { "actual_project_before", previous },
                            { "actual_project_after", after },
                            { "actual_project", after }
                        });
                }

                _launchSelectDone = true;
                TrySuppressPropertyDialogsOnSta();
                MarkVerified(projectName, null);
                return new BuilderProjectSelectionResult
                {
                    SelectedProject = projectName,
                    PreviousProject = previous,
                    Switched = true,
                    ProjectSelectedReadback = after,
                    ExpectedInternalName = expectedInternalName
                };
            });
        }

        private bool SelectedMatchesSelection(string selected, string projectName, string expectedInternalName)
        {
            if (!string.IsNullOrEmpty(selected)
                && (string.Equals(selected, projectName, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(expectedInternalName)
                        && string.Equals(selected, expectedInternalName, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }

            // Fall back to the ADR-0009 host-resolved PROJECT.CIT
            // tolerance when the caller could not supply the name.
            return SelectedMatchesProject(selected, projectName);
        }

        private static bool StudioProcessRunning()
        {
            Process[] studios = null;
            try
            {
                studios = Process.GetProcessesByName("CitectIDE");
                return studios.Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (studios != null)
                {
                    foreach (Process p in studios)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        private static bool CompilerProcessRunning()
        {
            Process[] compilers = null;
            try
            {
                compilers = Process.GetProcessesByName("CtCmp32");
                return compilers.Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (compilers != null)
                {
                    foreach (Process p in compilers)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        /// <summary>
        /// Waits for the asynchronous CtCmp32 compiler process to exit,
        /// granting a short appearance grace window (it spawns after
        /// ProjectCompile dispatch). Returns false only when a seen compiler
        /// is still running at the deadline — callers must not read
        /// Errlog.dbf in that case. Internal/static for unit testing with
        /// injected clock/probe delegates.
        /// </summary>
        internal static bool WaitForCompilerExit(
            TimeSpan timeout,
            Func<bool> compilerRunning,
            Func<DateTime> utcNow,
            Action sleepBriefly,
            Action checkModal)
        {
            DateTime started = utcNow();
            DateTime deadline = started.Add(timeout);
            bool seenCompiler = false;
            while (utcNow() < deadline)
            {
                if (!compilerRunning())
                {
                    if (seenCompiler || utcNow().Subtract(started) > TimeSpan.FromSeconds(2))
                    {
                        return true;
                    }
                }
                else
                {
                    seenCompiler = true;
                }

                if (checkModal != null)
                {
                    checkModal();
                }

                sleepBriefly();
            }

            return !seenCompiler;
        }

        public void PackProject(string projectName)
        {
            RequireProjectName(projectName);
            ThrowIfModalDialog();
            RunSta<bool>("PackProject", _compileTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                InvokeOnSta(MemberProjectPackDatabase);
                return true;
            });
        }

        /// <summary>
        /// Reload a <b>Graphics Page</b> from disk after its <c>.ctg</c> file
        /// was swapped by backup restore. No <c>PageClose</c> member was
        /// proven by the ADR 0007 spike, so the close/reopen is expressed
        /// through the proven surface only: modal fail-fast, same-Project
        /// attach verification, then a fresh <c>PageOpen(project, page)</c>
        /// (re-issued even when the page is already active, so Builder
        /// re-reads the restored file) and an active-page re-verification.
        /// Live re-verification of the reopen-after-swap behavior is
        /// deferred to the hardening suite.
        /// </summary>
        public void ReloadGraphicsPage(string projectName, string pageName)
        {
            RequireProjectName(projectName);
            RequirePageName(pageName);
            // Phase K: rollback-reload path dismisses allow-listed
            // property-sheet modals (e.g. Rectangle Properties opened
            // by a drawing primitive in embedded mode) via Cancel
            // BEFORE the modal fail-fast below, so rollback can
            // proceed. Mid-batch detection is unchanged (the batch
            // still fails with builder_modal_dialog first); dismissal
            // never touches Pack/Compile/Progress dialogs.
            _watchdog.TryDismissAllowListedDialogs();
            ThrowIfModalDialog();
            RunSta<bool>("ReloadGraphicsPage", _pageTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                InvokeOnSta(MemberPageOpen, projectName, pageName);
                string active = SafeReadPageNameOnSta();
                if (!string.Equals(active, pageName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Graphics Builder did not activate Page '" + pageName + "' in Project '" + projectName + "' after PageOpen reload (active page: '" + (active ?? "(none)") + "').",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "page_name", pageName },
                            { "active_page", active }
                        });
                }

                MarkVerified(projectName, pageName);
                return true;
            });
        }

        public ModalDialogInfo DetectModalDialog()
        {
            if (_modalProbe != null) return _modalProbe();
            ModalDialogInfo polled = _watchdog.LastDialog;
            return polled ?? _watchdog.ProbeNow();
        }

        // ------------------------------------------------------------------
        // Not yet proven lanes (later graphics tickets)
        // ------------------------------------------------------------------

        /// <summary>
        /// Apply one mutation as a batch of one (shared save/verify
        /// path). Batch failures surface as their underlying frozen
        /// <see cref="ToolException"/> code (the caller of this legacy
        /// single-op lane owns no rollback snapshot).
        /// </summary>
        public GraphicsPageObject ApplyMutation(string projectName, string pageName, GraphicsPageMutation mutation)
        {
            if (mutation == null) throw new ArgumentNullException("mutation");
            GraphicsMutationBatchResult result;
            try
            {
                result = ApplyMutationBatch(projectName, pageName, new[] { mutation });
            }
            catch (GraphicsMutationBatchException bex)
            {
                throw new ToolException(bex.FailureCode, bex.FailureMessage, bex.FailureDetails);
            }

            GraphicsMutationResult first = result.Results.Count > 0 ? result.Results[0] : null;
            return new GraphicsPageObject
            {
                ProjectName = projectName,
                PageName = pageName,
                AnimationNumber = first != null && first.AnimationNumber.HasValue ? first.AnimationNumber.Value : 0,
                ObjectType = first != null && first.ObjectType != null ? first.ObjectType : mutation.Operation
            };
        }

        /// <summary>
        /// Execute a fail-fast mutation batch (ADR 0008): attach/open
        /// first (mismatch/modal propagate plainly), then one STA item
        /// per operation, a single <c>PageSave</c>, and re-enumeration
        /// verification. Any failure after operations begin raises
        /// <see cref="GraphicsMutationBatchException"/> with the applied
        /// indexes for caller rollback.
        /// </summary>
        public GraphicsMutationBatchResult ApplyMutationBatch(string projectName, string pageName, IReadOnlyList<GraphicsPageMutation> mutations)
        {
            RequireProjectName(projectName);
            RequirePageName(pageName);
            if (mutations == null || mutations.Count == 0)
            {
                throw new ArgumentException("At least one mutation operation is required.", "mutations");
            }

            ThrowIfModalDialog();
            RunSta<bool>("ApplyMutationBatchAttach", _pageTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                EnsurePageOpenOnSta(projectName, pageName);
                return true;
            });

            var results = new List<GraphicsMutationResult>();
            var applied = new List<int>();
            // Ticket #51: per-batch ref -> AN map, mutated on the STA
            // thread by placements and read by later operations.
            var resolvedRefs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < mutations.Count; i++)
            {
                int index = i;
                GraphicsPageMutation mutation = mutations[i];
                if (mutation == null)
                {
                    throw new GraphicsMutationBatchException(
                        new List<int>(applied), index, "operations",
                        ToolErrorCode.ValidationFailed,
                        "Mutation operation at index " + index + " is null.",
                        new Dictionary<string, object> { { "operation_index", index } });
                }

                try
                {
                    ThrowIfModalDialog();
                    GraphicsMutationResult result = RunSta<GraphicsMutationResult>("ApplyMutation", _pageTimeout, delegate
                    {
                        return ExecuteMutationOnSta(projectName, pageName, mutation, index, resolvedRefs);
                    });
                    results.Add(result);
                    applied.Add(index);
                }
                catch (ToolException tex)
                {
                    throw new GraphicsMutationBatchException(
                        new List<int>(applied), index, "operations", tex.Code, tex.Message, tex.Details);
                }
            }

            try
            {
                RunSta<bool>("PageSave", _pageTimeout, delegate
                {
                    InvokeOnSta(MemberPageSave);
                    return true;
                });
            }
            catch (ToolException tex)
            {
                throw new GraphicsMutationBatchException(
                    new List<int>(applied), null, "save", tex.Code, tex.Message, tex.Details);
            }

            try
            {
                RunSta<bool>("ApplyMutationVerify", _pageTimeout, delegate
                {
                    var present = new HashSet<int>(
                        EnumerateOnSta(projectName, pageName, false).Select(o => o.AnimationNumber));
                    // Ticket #55 live evidence: grouping consumes the
                    // child objects into the new Group — after PageSave
                    // the re-enumeration lists the Group AN but NOT the
                    // grouped child ANs (they are nested/absorbed on
                    // save), so a same-batch placed child's AN legitimately
                    // disappears. The group result AN itself is presence-
                    // checked below, so child ANs consumed by a
                    // group_objects op in this batch are exempt (same
                    // precedent as the lock exemption).
                    var groupedChildAns = new HashSet<int>();
                    var lockedAns = new HashSet<int>();
                    for (int mutationIndex = 0; mutationIndex < mutations.Count; mutationIndex++)
                    {
                        if (string.Equals(mutations[mutationIndex].Operation, "group_objects", StringComparison.Ordinal))
                        {
                            foreach (int groupedAn in ResolveDeleteTargetsOnSta(mutations[mutationIndex], mutationIndex, resolvedRefs))
                            {
                                groupedChildAns.Add(groupedAn);
                            }
                        }
                        else if (string.Equals(mutations[mutationIndex].Operation, "arrange_objects", StringComparison.Ordinal)
                            && ArrangeLocksObject(mutations[mutationIndex]))
                        {
                            foreach (int lockedAn in ResolveDeleteTargetsOnSta(mutations[mutationIndex], mutationIndex, resolvedRefs))
                            {
                                lockedAns.Add(lockedAn);
                            }
                        }
                    }

                    // V3.2 review fix: if a batch creates/groups an object and
                    // later deletes or ungroups that same AN in the same batch,
                    // the earlier result's expectedPresent check must not trigger
                    // a false rollback; the later delete/ungroup still asserts
                    // !present.Contains(an).
                    var deletedOrUngroupedAns = new HashSet<int>();
                    foreach (GraphicsMutationResult result in results)
                    {
                        if (string.Equals(result.Operation, "delete_objects", StringComparison.Ordinal)
                            || string.Equals(result.Operation, "ungroup_object", StringComparison.Ordinal))
                        {
                            foreach (int removedAn in result.AnimationNumbers)
                            {
                                deletedOrUngroupedAns.Add(removedAn);
                            }
                        }
                    }

                    foreach (GraphicsMutationResult result in results)
                    {
                        bool isDelete = string.Equals(result.Operation, "delete_objects", StringComparison.Ordinal)
                            || string.Equals(result.Operation, "ungroup_object", StringComparison.Ordinal);
                        // Ticket #54: a locked object disappears from
                        // enumeration and PageSelectObject reads hollow
                        // (ADR-0021 §7), so lock targets are exempt from
                        // the post-save presence check.
                        bool skipPresenceCheck = string.Equals(result.Operation, "arrange_objects", StringComparison.Ordinal)
                            && result.OperationIndex >= 0 && result.OperationIndex < mutations.Count
                            && ArrangeLocksObject(mutations[result.OperationIndex]);
                        if (skipPresenceCheck) continue;
                        foreach (int an in result.AnimationNumbers)
                        {
                            bool expectedPresent = !isDelete;
                            if (expectedPresent
                                && (groupedChildAns.Contains(an)
                                    || deletedOrUngroupedAns.Contains(an)
                                    || lockedAns.Contains(an)))
                            {
                                continue;
                            }

                            if (expectedPresent && !present.Contains(an))
                            {
                                throw VerificationFailure(projectName, pageName, result, an, expectedPresent);
                            }

                            if (!expectedPresent && present.Contains(an))
                            {
                                throw VerificationFailure(projectName, pageName, result, an, expectedPresent);
                            }
                        }
                    }

                    return true;
                });
            }
            catch (ToolException tex)
            {
                throw new GraphicsMutationBatchException(
                    new List<int>(applied), null, "verify", tex.Code, tex.Message, tex.Details);
            }

            return new GraphicsMutationBatchResult
            {
                Results = results,
                Saved = true,
                ResolvedRefs = new Dictionary<string, int>(resolvedRefs, StringComparer.OrdinalIgnoreCase)
            };
        }

        private static ToolException VerificationFailure(string projectName, string pageName, GraphicsMutationResult result, int an, bool expectedPresent)
        {
            return new ToolException(
                ToolErrorCode.InternalError,
                "Post-save verification failed on Graphics Page '" + pageName + "' in Project '" + projectName
                + "': AN " + an + " from operation " + result.OperationIndex + " (" + result.Operation
                + ") is " + (expectedPresent ? "missing" : "still present") + " after PageSave re-enumeration.",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "page_name", pageName },
                    { "operation_index", result.OperationIndex },
                    { "operation", result.Operation },
                    { "an", an },
                    { "expected_present", expectedPresent }
                });
        }

        // ------------------------------------------------------------------
        // Per-operation execution (all COM access inside STA delegates;
        // member evidence in ADR 0008)
        // ------------------------------------------------------------------

        private GraphicsMutationResult ExecuteMutationOnSta(
            string projectName, string pageName, GraphicsPageMutation mutation, int operationIndex,
            Dictionary<string, int> resolvedRefs)
        {
            string operation = mutation.Operation ?? string.Empty;
            switch (operation)
            {
                case "place_genie":
                    InvokeOnSta(
                        MemberLibraryObjectPlaceEx,
                        mutation.LibraryProjectName ?? projectName,
                        mutation.LibraryName ?? string.Empty,
                        mutation.ItemName ?? string.Empty,
                        GenieOrSymbolGenie,
                        true,
                        (short)(mutation.X ?? 0),
                        (short)(mutation.Y ?? 0));
                    if (mutation.Substitutions != null)
                    {
                        foreach (string key in mutation.Substitutions.Keys.OrderBy(k => k, StringComparer.Ordinal))
                        {
                            InvokeOnSta(MemberLibraryObjectPutProperty, key, mutation.Substitutions[key] ?? string.Empty);
                        }
                    }

                    int genieAn = ReadAnimationNumberOnSta();
                    string genieClass = ReadClassOnSta();
                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, genieAn);
                    RegisterResolvedRef(resolvedRefs, mutation, genieAn);
                    return PlacementResult(operationIndex, operation, genieAn, genieClass, TryReadBoundsOnSta());

                case "place_symbol":
                    InvokeOnSta(
                        MemberLibraryObjectPlaceEx,
                        mutation.LibraryProjectName ?? projectName,
                        mutation.LibraryName ?? string.Empty,
                        mutation.ItemName ?? string.Empty,
                        GenieOrSymbolSymbol,
                        true,
                        (short)(mutation.X ?? 0),
                        (short)(mutation.Y ?? 0));
                    int symbolAn = ReadAnimationNumberOnSta();
                    string symbolClass = ReadClassOnSta();
                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, symbolAn);
                    // Ticket #65 (ADR-0023 Probe 3): LibraryObjectPlaceEx
                    // already places a Symbol top-left at (x, y); the
                    // explicit bottom_left anchor shifts up AFTER inline
                    // properties (including scale_y) so the rendered bottom
                    // lands on reqY using the post-scale height.
                    if (AnchorIsBottomLeft(mutation))
                    {
                        GraphicsObjectBounds rendered = TryReadBoundsOnSta();
                        if (rendered != null)
                        {
                            TryPositionAtOnSta(
                                mutation.X ?? rendered.X,
                                (mutation.Y ?? rendered.Y) - rendered.Height);
                        }
                    }

                    RegisterResolvedRef(resolvedRefs, mutation, symbolAn);
                    return PlacementResult(operationIndex, operation, symbolAn, symbolClass, TryReadBoundsOnSta());

                case "place_symbol_set":
                    // Ticket #45 (ADR-0020 §4/§5): DrawSymbolSet places
                    // and selects a "Set" object; verify the class, then
                    // Put mode/expressions and every frame (each frame
                    // GetEx-verified — Put silently succeeds on invalid
                    // elements, ADR-0020 §3).
                    SymbolSetBinding placeBinding = ResolveSymbolSetBinding(mutation);
                    if (placeBinding == null)
                    {
                        throw new ToolException(
                            ToolErrorCode.ValidationFailed,
                            "Operation 'place_symbol_set' at index " + operationIndex + " requires a Symbol Set binding (mode, expressions, symbols).",
                            new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", operation } });
                    }

                    InvokeOnSta(MemberDrawSymbolSet, (short)(mutation.X ?? 0), (short)(mutation.Y ?? 0));
                    int placedAn = ReadAnimationNumberOnSta();
                    string placedClass = ReadClassOnSta();
                    GraphicsAnimationCompatibility.ThrowIfIncompatible(placedAn, placedClass, GraphicsAnimationCompatibility.CategorySymbolSet);
                    ApplySymbolSetBindingOnSta(placeBinding, placedAn);
                    // Ticket #65 (ADR-0023 Probe 3): DrawSymbolSet centers a
                    // placeholder and binding lands bottom-anchored
                    // (ExtY ~ reqY + 6, X ~ reqX - 5). Calling PositionAt(reqX, reqY)
                    // already moves a bound Set's top to reqY (with X ~ reqX - 5),
                    // so we first PositionAt(reqX, reqY), read back the actual
                    // post-move top-left, and apply a single delta correction only
                    // if either axis still differs (e.g. +5px X padding). Passing
                    // reqY + (reqY - preMoveY) directly would double-shift Y by
                    // +61px. bottom_left preserves legacy placement; unreadable
                    // positions in minimal fakes skip gracefully.
                    if (!AnchorIsBottomLeft(mutation) && mutation.X.HasValue && mutation.Y.HasValue)
                    {
                        int? readX = TryReadCoordinateOnSta(MemberAttributeX);
                        int? readY = TryReadCoordinateOnSta(MemberAttributeY);
                        if (readX.HasValue && readY.HasValue)
                        {
                            int reqX = mutation.X.Value;
                            int reqY = mutation.Y.Value;
                            TryPositionAtOnSta(reqX, reqY);
                            int? postX = TryReadCoordinateOnSta(MemberAttributeX);
                            int? postY = TryReadCoordinateOnSta(MemberAttributeY);
                            if (postX.HasValue && postY.HasValue
                                && (postX.Value != reqX || postY.Value != reqY))
                            {
                                TryPositionAtOnSta(
                                    reqX + (reqX - postX.Value),
                                    reqY + (reqY - postY.Value));
                            }
                        }
                    }

                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, placedAn);
                    RegisterResolvedRef(resolvedRefs, mutation, placedAn);
                    return PlacementResult(operationIndex, operation, placedAn, placedClass, TryReadBoundsOnSta());

                case "place_primitive":
                    ExecutePrimitiveOnSta(mutation);
                    int primitiveAn = ReadAnimationNumberOnSta();
                    string primitiveClass = ReadClassOnSta();
                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, primitiveAn);
                    // Ticket #65 (ADR-0023 Probe 1): single-line DrawText is
                    // always left-anchored at AttributeX, so center/right
                    // alignment (and the font-size Y-drift fix) finish with
                    // a PositionAt AFTER all typography puts.
                    ApplyTextPlacementAlignmentOnSta(mutation);
                    RegisterResolvedRef(resolvedRefs, mutation, primitiveAn);
                    return PlacementResult(operationIndex, operation, primitiveAn, primitiveClass, TryReadBoundsOnSta());

                case "place_pipe":
                    ExecutePlacePipeOnSta(mutation, operationIndex);
                    int pipeAn = ReadAnimationNumberOnSta();
                    string pipeClass = ReadClassOnSta();
                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, pipeAn);
                    RegisterResolvedRef(resolvedRefs, mutation, pipeAn);
                    return PlacementResult(operationIndex, operation, pipeAn, pipeClass, TryReadBoundsOnSta());

                case "place_polygon":
                    ExecutePlacePolygonOnSta(mutation, operationIndex);
                    int polygonAn = ReadAnimationNumberOnSta();
                    string polygonClass = ReadClassOnSta();
                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, polygonAn);
                    RegisterResolvedRef(resolvedRefs, mutation, polygonAn);
                    return PlacementResult(operationIndex, operation, polygonAn, polygonClass, TryReadBoundsOnSta());

                case "place_trend":
                    ExecutePlaceTrendOnSta(mutation, operationIndex);
                    int trendAn = ReadAnimationNumberOnSta();
                    string trendClass = ReadClassOnSta();
                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, trendAn);
                    RegisterResolvedRef(resolvedRefs, mutation, trendAn);
                    return PlacementResult(operationIndex, operation, trendAn, trendClass, TryReadBoundsOnSta());

                case "import_image":
                    int importedAn = ExecuteImportImageOnSta(mutation, operationIndex);
                    string importedClass = ReadClassOnSta();
                    ApplyInlinePropertiesAfterPlacementOnSta(mutation, importedAn);
                    RegisterResolvedRef(resolvedRefs, mutation, importedAn);
                    return PlacementResult(operationIndex, operation, importedAn, importedClass, TryReadBoundsOnSta());

                case "set_properties":
                    int targetAn = ResolveSetPropertiesTargetOnSta(mutation, operationIndex, resolvedRefs);
                    InvokeOnSta(MemberPageSelectObject, (short)targetAn);
                    ApplyPropertiesOnSta(mutation);
                    return new GraphicsMutationResult
                    {
                        OperationIndex = operationIndex,
                        Operation = operation,
                        AnimationNumbers = new List<int> { targetAn },
                        ObjectType = ReadClassOnSta()
                    };

                case "delete_objects":
                    IReadOnlyList<int> targets = ResolveDeleteTargetsOnSta(mutation, operationIndex, resolvedRefs);

                    var deleted = new List<int>();
                    if (targets != null)
                    {
                        foreach (int an in targets)
                        {
                            InvokeOnSta(MemberPageSelectObject, (short)an);
                            InvokeOnSta(MemberPageDeleteObject);
                            deleted.Add(an);
                        }
                    }

                    return new GraphicsMutationResult
                    {
                        OperationIndex = operationIndex,
                        Operation = operation,
                        AnimationNumbers = deleted,
                        ObjectType = null
                    };

                case "arrange_objects":
                    {
                        ArrangeObjectsSpec arrange = ResolveArrangeSpec(mutation, operationIndex);
                        List<int> arrangeTargets = ResolveArrangeTargetsOnSta(mutation, operationIndex, resolvedRefs);
                        if (arrangeTargets.Count == 0)
                        {
                            throw new ToolException(
                                ToolErrorCode.ValidationFailed,
                                "Operation 'arrange_objects' at index " + operationIndex + " requires a target AN ('an' or non-empty 'ans').",
                                new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", operation } });
                        }

                        foreach (int arrangeTargetAn in arrangeTargets)
                        {
                            InvokeOnSta(MemberPageSelectObject, (short)arrangeTargetAn);
                            if (arrange.ZOrder != null)
                            {
                                InvokeOnSta(ZOrderMember(arrange.ZOrder));
                            }

                            if (arrange.Rotate90.HasValue)
                            {
                                for (int rotation = 0; rotation < arrange.Rotate90.Value; rotation++)
                                {
                                    InvokeOnSta(MemberPositionRotate);
                                }
                            }

                            if (arrange.MirrorHorizontal == true)
                            {
                                InvokeOnSta(MemberPositionMirrorHorizontal);
                            }

                            if (arrange.MirrorVertical == true)
                            {
                                InvokeOnSta(MemberPositionMirrorVertical);
                            }

                            if (arrange.Lock == true)
                            {
                                InvokeOnSta(MemberLockObject);
                            }
                        }

                        var arrangeWarnings = new List<string>();
                        if (arrange.Lock == true) arrangeWarnings.Add(LayoutWarningMessages.LockObjectOneWay);
                        return new GraphicsMutationResult
                        {
                            OperationIndex = operationIndex,
                            Operation = operation,
                            AnimationNumbers = arrangeTargets,
                            ObjectType = null,
                            Warnings = arrangeWarnings
                        };
                    }

                case "group_objects":
                    {
                        List<int> groupTargets = ResolveDeleteTargetsOnSta(mutation, operationIndex, resolvedRefs);
                        if (groupTargets.Count < 2 || new HashSet<int>(groupTargets).Count != groupTargets.Count)
                        {
                            throw new ToolException(
                                ToolErrorCode.ValidationFailed,
                                "Operation 'group_objects' at index " + operationIndex + " requires at least 2 distinct target ANs.",
                                new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", operation } });
                        }

                        InvokeOnSta(MemberPageSelectObject, (short)groupTargets[0]);
                        for (int targetIndex = 1; targetIndex < groupTargets.Count; targetIndex++)
                        {
                            InvokeOnSta(MemberPageSelectObjectAdd, (short)groupTargets[targetIndex]);
                        }

                        InvokeOnSta(MemberPageGroupSelectedObjects);
                        int groupAn = ReadAnimationNumberOnSta();
                        ApplyInlinePropertiesAfterPlacementOnSta(mutation, groupAn);
                        RegisterResolvedRef(resolvedRefs, mutation, groupAn);
                        return PlacementResult(operationIndex, operation, groupAn, "Group");
                    }

                case "ungroup_object":
                    {
                        int groupTarget = ResolveSingleTargetOnSta(mutation, operationIndex, resolvedRefs);
                        InvokeOnSta(MemberPageSelectObject, (short)groupTarget);
                        string groupClass = ReadClassOnSta();
                        if (!string.Equals((groupClass ?? string.Empty).Trim(), "Group", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ToolException(
                                ToolErrorCode.ValidationFailed,
                                "Operation 'ungroup_object' at index " + operationIndex + " targets AN " + groupTarget
                                + ", which is not a Group (AttributeClass '" + (groupClass ?? "(unknown)") + "'); ungroup refused.",
                                new Dictionary<string, object>
                                {
                                    { "operation_index", operationIndex },
                                    { "operation", operation },
                                    { "an", groupTarget },
                                    { "object_class", groupClass },
                                    { "reason", "not_a_group" }
                                });
                        }

                        InvokeOnSta(MemberPageUngroupSelectedObject);
                        return new GraphicsMutationResult
                        {
                            OperationIndex = operationIndex,
                            Operation = operation,
                            AnimationNumbers = new List<int> { groupTarget },
                            ObjectType = "Group"
                        };
                    }

                case "set_page_properties":
                    {
                        PagePropertiesSpec pageSpec = ResolvePagePropertiesSpec(mutation, operationIndex);
                        ApplyPagePropertiesOnSta(pageSpec);
                        return new GraphicsMutationResult
                        {
                            OperationIndex = operationIndex,
                            Operation = operation,
                            AnimationNumbers = new List<int>(),
                            ObjectType = null
                        };
                    }

                default:
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Unsupported graphics mutation operation '" + operation + "' at index " + operationIndex + ".",
                        new Dictionary<string, object>
                        {
                            { "operation_index", operationIndex },
                            { "operation", operation }
                        });
            }
        }

        private static GraphicsMutationResult PlacementResult(int operationIndex, string operation, int an, string objectClass, GraphicsObjectBounds bounds = null)
        {
            return new GraphicsMutationResult
            {
                OperationIndex = operationIndex,
                Operation = operation,
                AnimationNumbers = new List<int> { an },
                ObjectType = objectClass,
                Bounds = bounds
            };
        }

        /// <summary>
        /// Read one Int16 coordinate on STA (ticket #65): non-RPC COM
        /// misses degrade to null (minimal scripted fakes skip the shift);
        /// RPC session loss always rethrows.
        /// </summary>
        private int? TryReadCoordinateOnSta(string member)
        {
            try
            {
                ComInvocationResult result = InvokeOnSta(member);
                return ToInt32OrNull(result != null ? result.ReturnValue : null);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                return null;
            }
        }

        /// <summary>
        /// Rendered bounds of the currently selected object (ticket #65):
        /// (AttributeX, AttributeY, AttributeExtentX, AttributeExtentY)
        /// when all four are readable; null on any non-RPC miss. RPC
        /// session loss always rethrows.
        /// </summary>
        private GraphicsObjectBounds TryReadBoundsOnSta()
        {
            int? x = TryReadCoordinateOnSta(MemberAttributeX);
            int? y = TryReadCoordinateOnSta(MemberAttributeY);
            int? extentX = TryReadCoordinateOnSta(MemberAttributeExtentX);
            int? extentY = TryReadCoordinateOnSta(MemberAttributeExtentY);
            if (!x.HasValue || !y.HasValue || !extentX.HasValue || !extentY.HasValue) return null;
            return new GraphicsObjectBounds
            {
                X = x.Value,
                Y = y.Value,
                Width = extentX.Value - x.Value,
                Height = extentY.Value - y.Value
            };
        }

        /// <summary>
        /// Best-effort <c>PositionAt</c> for #65 alignment/anchor shifts:
        /// non-RPC failures skip the shift (unscripted minimal fakes);
        /// RPC session loss always rethrows.
        /// </summary>
        private void TryPositionAtOnSta(int x, int y)
        {
            try
            {
                InvokeOnSta(MemberPositionAt, (short)ClampInt16(x), (short)ClampInt16(y));
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
            }
        }

        private static int ClampInt16(int value)
        {
            if (value < short.MinValue) return short.MinValue;
            return value > short.MaxValue ? short.MaxValue : value;
        }

        /// <summary>True when the mutation anchor is explicitly "bottom_left" (ticket #65; null/unknown defaults to top_left, service rejects unknown values).</summary>
        private static bool AnchorIsBottomLeft(GraphicsPageMutation mutation)
        {
            return mutation != null
                && string.Equals((mutation.Anchor ?? string.Empty).Trim(), "bottom_left", StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------
        // Ticket #53 placement execution (ADR-0021 §6)
        // ------------------------------------------------------------------

        private void ExecutePlacePipeOnSta(GraphicsPageMutation mutation, int operationIndex)
        {
            IReadOnlyList<PidPoint> points = ResolvePointsOrThrow(mutation, operationIndex, minimumCount: 2);
            InvokeOnSta(MemberDrawPipeStart, (short)points[0].X, (short)points[0].Y);
            for (int i = 1; i < points.Count; i++)
            {
                InvokeOnSta(MemberDrawPipeSection, (short)points[i].X, (short)points[i].Y);
            }

            InvokeOnSta(MemberDrawPipeEnd);
        }

        private void ExecutePlacePolygonOnSta(GraphicsPageMutation mutation, int operationIndex)
        {
            bool closed = mutation.Closed;
            IReadOnlyList<PidPoint> points = ResolvePointsOrThrow(mutation, operationIndex, minimumCount: closed ? 3 : 2);
            InvokeOnSta(MemberDrawPolygonStart, (short)points[0].X, (short)points[0].Y);
            for (int i = 1; i < points.Count; i++)
            {
                InvokeOnSta(MemberDrawPolygonLine, (short)points[i].X, (short)points[i].Y);
            }

            InvokeOnSta(MemberDrawPolygonEnd);
            // ADR-0021 §6: AttributePolygonOpen is I2, 0=closed, 1=open.
            PropertyPutOnSta(MemberAttributePolygonOpen, (short)(closed ? 0 : 1));
        }

        private void ExecutePlaceTrendOnSta(GraphicsPageMutation mutation, int operationIndex)
        {
            int x = mutation.X ?? 0;
            int y = mutation.Y ?? 0;
            int width = mutation.Width ?? 300;
            int height = mutation.Height ?? 150;
            if (x + width < short.MinValue || x + width > short.MaxValue
                || y + height < short.MinValue || y + height > short.MaxValue)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'place_trend' at index " + operationIndex + " places the trend object outside the Int16 coordinate range.",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "place_trend" } });
            }

            // Validate the trend block BEFORE any COM draw: the
            // pixels-per-sample guard must never reach the wire
            // (0 crashes Graphics Builder, ADR-0021 §6).
            TrendProperties trend = ResolveTrend(mutation);
            if (trend != null)
            {
                ValidateTrendForCom(trend);
            }

            InvokeOnSta(
                MemberDrawTrend,
                (short)x, (short)y, (short)(x + width), (short)(y + height));

            if (trend != null)
            {
                // Placement lane: no class gate (the Trend object was
                // just created by DrawTrend); omitted samples/pixels
                // default to width/1 exactly as the service parser does.
                // Ticket #65 (ADR-0023; ADR-0022 Probe 3): fit_width
                // derives the missing sizing so samples * pixels fills the
                // requested box; PutEx then resizes anchored at the fixed
                // right edge, so a drifted left edge is repositioned cleanly.
                TrendProperties effectiveTrend = trend;
                if (mutation.FitWidth == true)
                {
                    int fittedSamples;
                    int fittedPps;
                    PidGeometryAndTrendParser.ComputeAutoFitTrendSizing(
                        width, trend.Samples, trend.PixelsPerSample, out fittedSamples, out fittedPps);
                    effectiveTrend = new TrendProperties
                    {
                        Samples = fittedSamples,
                        PixelsPerSample = fittedPps,
                        Pens = trend.Pens
                    };
                    ValidateTrendForCom(effectiveTrend);
                }

                ApplyTrendPutExOnSta(effectiveTrend, defaultWidth: width);

                int? readX = TryReadCoordinateOnSta(MemberAttributeX);
                if (readX.HasValue && readX.Value != x)
                {
                    TryPositionAtOnSta(x, y);
                }
            }
        }

        /// <summary>
        /// Safe image import (ticket #53, ADR-0021 §6): snapshot the
        /// currently selected AN fail-safe, <c>PageImport</c>, then verify
        /// the AN changed AND the class is <c>Bitmap</c> — a failed import
        /// leaves the previous object selected and must never be mistaken
        /// for success (the validation failure rolls back via the
        /// caller's Snapshot Backup). Returns the imported AN.
        /// Path/extension/size guards live in the Core service parser;
        /// the bridge deliberately does not re-check the filesystem.
        /// </summary>
        private int ExecuteImportImageOnSta(GraphicsPageMutation mutation, int operationIndex)
        {
            string filePath = ResolveImportFilePath(mutation);
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'import_image' at index " + operationIndex + " requires a 'file_path'.",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "import_image" } });
            }

            int? snapshotAn = null;
            try
            {
                snapshotAn = ReadAnimationNumberOnSta();
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                // Fail-safe: no readable prior selection; the Bitmap
                // class check below still guards success.
            }

            InvokeOnSta(MemberPageImport, filePath);

            int importedAn = ReadAnimationNumberOnSta();
            string importedClass = ReadClassOnSta();
            bool staleSelection = snapshotAn.HasValue && importedAn == snapshotAn.Value;
            bool isBitmap = string.Equals(importedClass, GraphicsAnimationCompatibility.ClassBitmap, StringComparison.Ordinal);
            if (staleSelection || !isBitmap)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Image import failed for '" + filePath + "': PageImport left AN "
                    + importedAn + " selected with class '" + (importedClass ?? "(unknown)")
                    + "' (expected a new Bitmap object; ADR-0021 §6 — a failed import leaves the "
                    + "previously selected object selected and must not be mistaken for success).",
                    new Dictionary<string, object>
                    {
                        { "operation_index", operationIndex },
                        { "operation", "import_image" },
                        { "file_path", filePath },
                        { "an", importedAn },
                        { "object_class", importedClass },
                        { "previous_an", snapshotAn.HasValue ? (object)snapshotAn.Value : null },
                        { "reason", "image_import_failed" }
                    });
            }

            if (mutation.X.HasValue || mutation.Y.HasValue)
            {
                int newX = mutation.X ?? ReadCoordinateOrDefaultOnSta(MemberAttributeX);
                int newY = mutation.Y ?? ReadCoordinateOrDefaultOnSta(MemberAttributeY);
                InvokeOnSta(MemberPositionAt, (short)newX, (short)newY);
            }

            return importedAn;
        }

        private int ReadCoordinateOrDefaultOnSta(string member)
        {
            try
            {
                return Convert.ToInt32(InvokeOnSta(member).ReturnValue, CultureInfo.InvariantCulture);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                return 0;
            }
        }

        private static string ResolveImportFilePath(GraphicsPageMutation mutation)
        {
            if (mutation == null) return null;
            if (!string.IsNullOrWhiteSpace(mutation.FilePath)) return mutation.FilePath;
            if (mutation.Properties != null)
            {
                object value;
                if (mutation.Properties.TryGetValue("file_path", out value) && value != null)
                {
                    return Convert.ToString(value, CultureInfo.InvariantCulture);
                }
            }

            return null;
        }

        private static IReadOnlyList<PidPoint> ResolvePointsOrThrow(
            GraphicsPageMutation mutation, int operationIndex, int minimumCount)
        {
            IReadOnlyList<PidPoint> points = null;
            if (mutation != null && mutation.Points != null && mutation.Points.Count > 0)
            {
                points = mutation.Points;
            }
            else if (mutation != null && mutation.Properties != null)
            {
                object bagValue;
                if (mutation.Properties.TryGetValue("points", out bagValue) && bagValue != null)
                {
                    List<PidPoint> parsed;
                    string error;
                    if (!PidGeometryAndTrendParser.TryParsePoints(bagValue, "points", minimumCount, out parsed, out error))
                    {
                        throw new ToolException(
                            ToolErrorCode.ValidationFailed,
                            "Operation '" + mutation.Operation + "' at index " + operationIndex + " failed points validation: " + error,
                            new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", mutation.Operation }, { "property", "points" } });
                    }

                    points = parsed;
                }
            }

            string validateError = "'points' is required.";
            if (points == null || !PidGeometryAndTrendParser.ValidatePoints(points, minimumCount, "points", out validateError))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation '" + (mutation != null ? mutation.Operation : "?") + "' at index " + operationIndex
                    + " requires valid points: " + validateError,
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", mutation != null ? mutation.Operation : null }, { "property", "points" } });
            }

            return points;
        }

        /// <summary>
        /// Resolve the trend block for a mutation: typed DTO field wins,
        /// then a <c>trend</c> bag mirror, then loose
        /// samples/pixels_per_sample/pens bag keys (direct-DTO callers).
        /// Returns null when the operation carries no trend block.
        /// </summary>
        private static TrendProperties ResolveTrend(GraphicsPageMutation mutation)
        {
            if (mutation == null) return null;
            if (mutation.Trend != null) return mutation.Trend;
            if (mutation.Properties == null) return null;

            object bagValue;
            if (mutation.Properties.TryGetValue("trend", out bagValue) && bagValue != null)
            {
                var typed = bagValue as TrendProperties;
                if (typed != null) return typed;
                TrendProperties parsed;
                string error;
                if (!PidGeometryAndTrendParser.TryParseTrendBlock(bagValue, out parsed, out error))
                {
                    throw AnimationValidationFailed(GraphicsAnimationCompatibility.CategoryTrend, error);
                }

                return parsed;
            }

            object samplesValue;
            object pxValue;
            object pensValue;
            bool hasSamples = mutation.Properties.TryGetValue("samples", out samplesValue) && samplesValue != null;
            bool hasPx = mutation.Properties.TryGetValue("pixels_per_sample", out pxValue) && pxValue != null;
            bool hasPens = mutation.Properties.TryGetValue("pens", out pensValue) && pensValue != null;
            if (!hasSamples && !hasPx && !hasPens) return null;

            var block = new Dictionary<string, object>();
            if (hasSamples) block["samples"] = samplesValue;
            if (hasPx) block["pixels_per_sample"] = pxValue;
            if (hasPens) block["pens"] = pensValue;
            TrendProperties loose;
            string looseError;
            if (!PidGeometryAndTrendParser.TryParseTrendBlock(block, out loose, out looseError))
            {
                throw AnimationValidationFailed(GraphicsAnimationCompatibility.CategoryTrend, looseError);
            }

            return loose;
        }

        private static void ValidateTrendForCom(TrendProperties trend)
        {
            TrendProperties validated;
            string error;
            if (!PidGeometryAndTrendParser.ValidateTrend(trend, out validated, out error))
            {
                throw AnimationValidationFailed(GraphicsAnimationCompatibility.CategoryTrend, error);
            }
        }

        /// <summary>
        /// The 26-arg <c>PropertiesTrendPutEx</c> write (ticket #53,
        /// ADR-0021 §6): samples + pixels-per-sample, then
        /// (expression, onColour, offColour) x 8 with unused pens padded
        /// as <c>"", 0, 0</c>. Omitted samples/pixels default via
        /// <paramref name="defaultWidth"/> (placement) clamped to the
        /// guarded ranges; omitted pen colours use the default vivid
        /// palette. Caller validates supplied values first (samples
        /// 1..32767, pixels 1..32 — 0 crashes Builder and never reaches
        /// this method).
        /// </summary>
        private void ApplyTrendPutExOnSta(TrendProperties trend, int? defaultWidth)
        {
            int samples = trend.Samples.HasValue
                ? trend.Samples.Value
                : PidGeometryAndTrendParser.ResolveDefaultSamples(defaultWidth ?? 300);
            int pixelsPerSample = trend.PixelsPerSample.HasValue ? trend.PixelsPerSample.Value : 1;
            // Defensive clamps for values derived from preserve-reads or
            // defaults (caller-supplied values were validated already and
            // are never clamped into validity).
            if (!trend.Samples.HasValue)
            {
                samples = Math.Max(1, Math.Min(PidGeometryAndTrendParser.MaxTrendSamples, samples));
            }

            if (!trend.PixelsPerSample.HasValue)
            {
                pixelsPerSample = Math.Max(1, Math.Min(PidGeometryAndTrendParser.MaxPixelsPerSample, pixelsPerSample));
            }

            // Last-line offline guards (ADR-0021 §6): never send samples
            // 0/-1 (silent COM remap) or pixels-per-sample 0 (Builder crash).
            if (samples < 1 || samples > PidGeometryAndTrendParser.MaxTrendSamples)
            {
                throw AnimationValidationFailed(
                    GraphicsAnimationCompatibility.CategoryTrend,
                    "'trend.samples' must be between 1 and 32767; got " + samples + ".");
            }

            if (pixelsPerSample < 1 || pixelsPerSample > PidGeometryAndTrendParser.MaxPixelsPerSample)
            {
                throw AnimationValidationFailed(
                    GraphicsAnimationCompatibility.CategoryTrend,
                    "'trend.pixels_per_sample' must be between 1 and 32; got " + pixelsPerSample + ".");
            }

            var slots = new TrendPen[PidGeometryAndTrendParser.MaxTrendPens];
            if (trend.Pens != null)
            {
                bool useExplicitSlots = false;
                for (int p = 0; p < trend.Pens.Count; p++)
                {
                    TrendPen candidate = trend.Pens[p];
                    if (candidate != null && (candidate.HasExplicitIndex || candidate.Index != 0))
                    {
                        useExplicitSlots = true;
                        break;
                    }
                }

                for (int p = 0; p < trend.Pens.Count; p++)
                {
                    TrendPen pen = trend.Pens[p];
                    if (pen == null) continue;
                    int slot = useExplicitSlots ? pen.Index : p;
                    if (slot < 0 || slot >= PidGeometryAndTrendParser.MaxTrendPens)
                    {
                        throw AnimationValidationFailed(
                            GraphicsAnimationCompatibility.CategoryTrend,
                            "'trend.pens[" + p + "].index' must be between 0 and "
                            + (PidGeometryAndTrendParser.MaxTrendPens - 1) + "; got " + slot + ".");
                    }

                    if (slots[slot] != null)
                    {
                        throw AnimationValidationFailed(
                            GraphicsAnimationCompatibility.CategoryTrend,
                            "'trend.pens' specifies duplicate pen slot index " + slot + ".");
                    }

                    slots[slot] = pen;
                }
            }

            var args = new List<object> { (short)samples, (short)pixelsPerSample };
            for (int i = 0; i < PidGeometryAndTrendParser.MaxTrendPens; i++)
            {
                TrendPen pen = slots[i];
                string expression = pen != null ? (pen.Expression ?? string.Empty) : string.Empty;
                int onRgb = 0;
                int offRgb = 0;
                if (pen != null)
                {
                    GraphicsColorValue color = pen.Color ?? PidGeometryAndTrendParser.DefaultPenColor(i);
                    if (color.IsPalette)
                    {
                        throw AnimationValidationFailed(
                            GraphicsAnimationCompatibility.CategoryTrend,
                            "'trend.pens[" + i + "].color' must be a TrueColor \"#RRGGBB\" value; "
                            + "legacy palette integers are not supported for trend pens.");
                    }

                    onRgb = color.OnRgb;
                    offRgb = color.OffRgb;
                }

                args.Add(expression);
                args.Add(onRgb);
                args.Add(offRgb);
            }

            InvokeOnSta(MemberPropertiesTrendPutEx, args.ToArray());
        }

        /// <summary>
        /// <c>set_properties.trend</c> / inline trend apply (ticket #53):
        /// strictly gated to <c>Trend</c>-class objects. Partial blocks
        /// (omitted samples/pixels/pens) preserve the existing values via
        /// a fail-safe <c>PropertiesTrendGetEx</c> read; explicit clears
        /// write empty pen expressions while preserving samples/pixels.
        /// </summary>
        private void ApplyTrendOnSta(GraphicsPageMutation mutation)
        {
            bool clearsTrend = mutation.ClearedProperties != null
                && ContainsClear(mutation.ClearedProperties, GraphicsAnimationCompatibility.CategoryTrend);
            TrendProperties trend = ResolveTrend(mutation);
            if (!clearsTrend && trend == null) return;

            int an = TargetAnimationNumber(mutation);
            string objectClass = SafeReadClassOnSta();
            GraphicsAnimationCompatibility.ThrowIfIncompatible(
                an, objectClass, GraphicsAnimationCompatibility.CategoryTrend);

            if (trend != null)
            {
                ValidateTrendForCom(trend);
            }

            TrendProperties current = null;
            bool needsPreserveRead = clearsTrend
                || trend == null
                || !trend.Samples.HasValue
                || !trend.PixelsPerSample.HasValue
                || trend.Pens == null;
            if (needsPreserveRead)
            {
                current = TryReadTrendRawOnSta();
            }

            // Sanitise preserve-read values: anything outside the
            // guarded ranges falls back to the PutEx defaults instead of
            // ever reaching COM (samples 0 remaps, pixels 0 crashes).
            if (current != null)
            {
                if (current.Samples.HasValue
                    && (current.Samples.Value < 1 || current.Samples.Value > PidGeometryAndTrendParser.MaxTrendSamples))
                {
                    current.Samples = null;
                }

                if (current.PixelsPerSample.HasValue
                    && (current.PixelsPerSample.Value < 1 || current.PixelsPerSample.Value > PidGeometryAndTrendParser.MaxPixelsPerSample))
                {
                    current.PixelsPerSample = null;
                }
            }

            if (clearsTrend)
            {
                var clearTrend = new TrendProperties
                {
                    Samples = current != null ? current.Samples : (int?)null,
                    PixelsPerSample = current != null ? current.PixelsPerSample : (int?)null,
                    Pens = new List<TrendPen>()
                };
                ApplyTrendPutExOnSta(clearTrend, defaultWidth: null);
                return;
            }

            var effective = new TrendProperties
            {
                Samples = trend.Samples ?? (current != null ? current.Samples : (int?)null),
                PixelsPerSample = trend.PixelsPerSample ?? (current != null ? current.PixelsPerSample : (int?)null),
                Pens = trend.Pens ?? (current != null ? current.Pens : new List<TrendPen>())
            };
            ApplyTrendPutExOnSta(effective, defaultWidth: null);
        }

        // ------------------------------------------------------------------
        // Ticket #51: intra-batch $ref resolution + inline properties
        // ------------------------------------------------------------------

        private static void RegisterResolvedRef(
            Dictionary<string, int> resolvedRefs, GraphicsPageMutation mutation, int placedAn)
        {
            if (resolvedRefs == null || mutation == null) return;
            if (!string.IsNullOrWhiteSpace(mutation.Ref))
            {
                resolvedRefs[mutation.Ref.Trim()] = placedAn;
            }
        }

        private static string NormalizeRefName(string refName)
        {
            string name = (refName ?? string.Empty).Trim();
            return name.StartsWith("$", StringComparison.Ordinal) ? name.Substring(1) : name;
        }

        private static int ResolveRefOnSta(
            Dictionary<string, int> resolvedRefs, string refName, int operationIndex)
        {
            string name = NormalizeRefName(refName);
            int an;
            if (resolvedRefs == null || !resolvedRefs.TryGetValue(name, out an))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation at index " + operationIndex + " references '$" + name
                    + "', which no earlier operation in this batch defined with 'ref' (forward, self, and unknown $ref targets are rejected).",
                    new Dictionary<string, object>
                    {
                        { "operation_index", operationIndex },
                        { "ref", name },
                        { "reason", "unknown_ref" }
                    });
            }

            return an;
        }

        private static int ResolveSetPropertiesTargetOnSta(
            GraphicsPageMutation mutation, int operationIndex, Dictionary<string, int> resolvedRefs)
        {
            if (!string.IsNullOrWhiteSpace(mutation.TargetRef))
            {
                int resolved = ResolveRefOnSta(resolvedRefs, mutation.TargetRef, operationIndex);
                mutation.AnimationNumber = resolved;
                return resolved;
            }

            return mutation.AnimationNumber ?? BagInt(mutation.Properties, "an", 0);
        }

        private static List<int> ResolveDeleteTargetsOnSta(
            GraphicsPageMutation mutation, int operationIndex, Dictionary<string, int> resolvedRefs)
        {
            var targets = new List<int>();
            if (mutation.TargetRefs != null && mutation.TargetRefs.Count > 0)
            {
                foreach (object entry in mutation.TargetRefs)
                {
                    string refName = entry as string;
                    if (refName != null)
                    {
                        targets.Add(ResolveRefOnSta(resolvedRefs, refName, operationIndex));
                    }
                    else if (entry != null)
                    {
                        targets.Add(Convert.ToInt32(entry, CultureInfo.InvariantCulture));
                    }
                }

                return targets;
            }

            IReadOnlyList<int> numeric = mutation.TargetAnimationNumbers;
            if ((numeric == null || numeric.Count == 0) && mutation.Properties != null)
            {
                object bagTargets;
                if (mutation.Properties.TryGetValue("ans", out bagTargets) && bagTargets != null)
                {
                    var bagList = bagTargets as IReadOnlyList<int>;
                    if (bagList != null)
                    {
                        numeric = bagList;
                    }
                    else
                    {
                        foreach (object entry in (System.Collections.IEnumerable)bagTargets)
                        {
                            string refName = entry as string;
                            targets.Add(refName != null
                                ? ResolveRefOnSta(resolvedRefs, refName, operationIndex)
                                : Convert.ToInt32(entry, CultureInfo.InvariantCulture));
                        }

                        return targets;
                    }
                }
            }

            if (numeric != null) targets.AddRange(numeric);
            return targets;
        }

        // ------------------------------------------------------------------
        // Ticket #54: arrange / group / ungroup / page-properties helpers
        // ------------------------------------------------------------------

        private static void ValidateArrangeSpec(ArrangeObjectsSpec spec, int operationIndex)
        {
            if (spec == null || !spec.HasAnyAction)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'arrange_objects' at index " + operationIndex + " requires at least one action field (z_order, rotate_90, mirror_horizontal, mirror_vertical, lock).",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "arrange_objects" } });
            }

            string normalizedZOrder;
            if (spec.ZOrder != null)
            {
                if (!ArrangeObjectsSpec.TryNormalizeZOrder(spec.ZOrder, out normalizedZOrder))
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Operation 'arrange_objects' at index " + operationIndex + ".z_order must be one of: front, back, forward, backward.",
                        new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "arrange_objects" }, { "property", "z_order" } });
                }

                spec.ZOrder = normalizedZOrder;
            }

            if (spec.Rotate90.HasValue && (spec.Rotate90.Value < 1 || spec.Rotate90.Value > 3))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'arrange_objects' at index " + operationIndex + ".rotate_90 must be an integer between 1 and 3.",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "arrange_objects" }, { "property", "rotate_90" } });
            }

            if (spec.Lock == false)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'arrange_objects' at index " + operationIndex + ": " + LayoutWarningMessages.LockFalseUnsupported,
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "arrange_objects" }, { "property", "lock" }, { "reason", "unlock_unsupported" } });
            }
        }

        private static ArrangeObjectsSpec ResolveArrangeSpec(GraphicsPageMutation mutation, int operationIndex)
        {
            if (mutation.Arrange != null)
            {
                ValidateArrangeSpec(mutation.Arrange, operationIndex);
                return mutation.Arrange;
            }

            ArrangeObjectsSpec parsed;
            string error;
            if (PagePropertiesParser.TryParseArrangeBag(mutation.Properties, out parsed, out error))
            {
                return parsed;
            }

            throw new ToolException(
                ToolErrorCode.ValidationFailed,
                "Operation 'arrange_objects' at index " + operationIndex + " failed validation: " + error,
                new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "arrange_objects" } });
        }

        private static string ZOrderMember(string zOrder)
        {
            switch ((zOrder ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "front": return MemberPositionBringToFront;
                case "back": return MemberPositionSendToBack;
                case "forward": return MemberPositionBringForwards;
                case "backward": return MemberPositionSendBackwards;
                default: return MemberPositionBringToFront;
            }
        }

        private static bool ArrangeLocksObject(GraphicsPageMutation mutation)
        {
            if (mutation == null) return false;
            if (mutation.Arrange != null && mutation.Arrange.Lock == true) return true;
            object value;
            bool locked;
            return mutation.Properties != null
                && mutation.Properties.TryGetValue("lock", out value)
                && PagePropertiesParser.TryParseBoolValue(value, out locked)
                && locked;
        }

        private static List<int> ResolveArrangeTargetsOnSta(
            GraphicsPageMutation mutation, int operationIndex, Dictionary<string, int> resolvedRefs)
        {
            List<int> targets = ResolveDeleteTargetsOnSta(mutation, operationIndex, resolvedRefs);
            if (targets.Count > 0)
            {
                if (!mutation.AnimationNumber.HasValue) mutation.AnimationNumber = targets[0];
                return targets;
            }

            if (!string.IsNullOrWhiteSpace(mutation.TargetRef))
            {
                int resolved = ResolveRefOnSta(resolvedRefs, mutation.TargetRef, operationIndex);
                mutation.AnimationNumber = resolved;
                return new List<int> { resolved };
            }

            if (mutation.AnimationNumber.HasValue)
            {
                return new List<int> { mutation.AnimationNumber.Value };
            }

            object bagAn;
            if (mutation.Properties != null && mutation.Properties.TryGetValue("an", out bagAn) && bagAn != null)
            {
                string refName = bagAn as string;
                if (refName != null && refName.Trim().StartsWith("$", StringComparison.Ordinal))
                {
                    int resolved = ResolveRefOnSta(resolvedRefs, refName, operationIndex);
                    mutation.AnimationNumber = resolved;
                    return new List<int> { resolved };
                }

                int numeric = Convert.ToInt32(bagAn, CultureInfo.InvariantCulture);
                mutation.AnimationNumber = numeric;
                return new List<int> { numeric };
            }

            return targets;
        }

        private static int ResolveSingleTargetOnSta(
            GraphicsPageMutation mutation, int operationIndex, Dictionary<string, int> resolvedRefs)
        {
            if (!string.IsNullOrWhiteSpace(mutation.TargetRef))
            {
                int resolved = ResolveRefOnSta(resolvedRefs, mutation.TargetRef, operationIndex);
                mutation.AnimationNumber = resolved;
                return resolved;
            }

            if (mutation.AnimationNumber.HasValue) return mutation.AnimationNumber.Value;

            object bagAn;
            if (mutation.Properties != null && mutation.Properties.TryGetValue("an", out bagAn) && bagAn != null)
            {
                string refName = bagAn as string;
                if (refName != null && refName.Trim().StartsWith("$", StringComparison.Ordinal))
                {
                    int resolved = ResolveRefOnSta(resolvedRefs, refName, operationIndex);
                    mutation.AnimationNumber = resolved;
                    return resolved;
                }

                int numeric = Convert.ToInt32(bagAn, CultureInfo.InvariantCulture);
                mutation.AnimationNumber = numeric;
                return numeric;
            }

            throw new ToolException(
                ToolErrorCode.ValidationFailed,
                "Operation at index " + operationIndex + " requires a target AN ('an').",
                new Dictionary<string, object> { { "operation_index", operationIndex }, { "reason", "missing_target" } });
        }

        private static void ValidatePagePropertiesSpec(PagePropertiesSpec spec, int operationIndex)
        {
            if (spec == null || !spec.HasAny)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'set_page_properties' at index " + operationIndex + " requires at least one field.",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "set_page_properties" } });
            }

            if (spec.BackgroundColor != null && spec.BackgroundColor.IsPalette)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'set_page_properties' at index " + operationIndex + ".background_color legacy palette colours are not accepted: PageAppearanceSetEx takes direct RGB (0x00RRGGBB), so pass a TrueColor \"#RRGGBB\" string.",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "property", "background_color" } });
            }

            if ((spec.Width.HasValue && (spec.Width.Value < 1 || spec.Width.Value > 32767))
                || (spec.Height.HasValue && (spec.Height.Value < 1 || spec.Height.Value > 32767)))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'set_page_properties' at index " + operationIndex + " width/height must be integers between 1 and 32767.",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "set_page_properties" } });
            }

            if (spec.Resolution.HasValue && (spec.Resolution.Value < 0 || spec.Resolution.Value > 7))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'set_page_properties' at index " + operationIndex + ".resolution must be an integer between 0 and 7.",
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "property", "resolution" } });
            }

            string normalized;
            string error;
            if (spec.HasArea && !PagePropertiesParser.TryParseBoundedDecimalOrEmpty(spec.Area, 255, out normalized, out error))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'set_page_properties' at index " + operationIndex + ".area " + error,
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "property", "area" } });
            }

            if (spec.HasScanTime && !PagePropertiesParser.TryParseBoundedDecimalOrEmpty(spec.ScanTime, 60000, out normalized, out error))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation 'set_page_properties' at index " + operationIndex + ".scan_time " + error,
                    new Dictionary<string, object> { { "operation_index", operationIndex }, { "property", "scan_time" } });
            }
        }

        private static PagePropertiesSpec ResolvePagePropertiesSpec(GraphicsPageMutation mutation, int operationIndex)
        {
            if (mutation.PageProperties != null)
            {
                ValidatePagePropertiesSpec(mutation.PageProperties, operationIndex);
                return mutation.PageProperties;
            }

            PagePropertiesSpec parsed;
            string error;
            if (PagePropertiesParser.TryParseBag(mutation.Properties, out parsed, out error))
            {
                return parsed;
            }

            throw new ToolException(
                ToolErrorCode.ValidationFailed,
                "Operation 'set_page_properties' at index " + operationIndex + " failed validation: " + error,
                new Dictionary<string, object> { { "operation_index", operationIndex }, { "operation", "set_page_properties" } });
        }

        private static PageAppearanceInfo PageAppearanceFromGetEx(ComInvocationResult result)
        {
            if (result == null) return new PageAppearanceInfo();
            var info = new PageAppearanceInfo
            {
                ProjectName = result.OutString(0),
                Style = result.OutString(1),
                Template = result.OutString(2),
                Resolution = result.OutInt16(3),
                Titlebar = result.OutBool(4),
                Width = result.OutInt16(5),
                Height = result.OutInt16(6),
                BackOn = result.OutInt32(7),
                BackOff = result.OutInt32(8)
            };
            info.BackgroundColor = GraphicsColorValue.DecodeOnOff(info.BackOn, info.BackOff);
            return info;
        }

        private static PageEventsProperties EventsFromGetEx(ComInvocationResult result)
        {
            if (result == null) return new PageEventsProperties();
            return new PageEventsProperties
            {
                OnEntry = result.OutString(0) ?? string.Empty,
                OnExit = result.OutString(1) ?? string.Empty,
                WhileShown = result.OutString(2) ?? string.Empty,
                OnShown = result.OutString(3) ?? string.Empty,
                OnActivate = result.OutString(4) ?? string.Empty,
                OnDeactivate = result.OutString(5) ?? string.Empty
            };
        }

        private static ToolException PageComFailure(string member, ComInvocationException ex)
        {
            return new ToolException(
                ToolErrorCode.InternalError,
                "Graphics Builder COM call '" + member + "' failed with HRESULT 0x" + ex.HResultCode.ToString("X8")
                + (string.IsNullOrEmpty(ex.Description) ? "." : ". Server reported: " + ex.Description),
                new Dictionary<string, object>
                {
                    { "member", member },
                    { "hresult", "0x" + ex.HResultCode.ToString("X8") }
                });
        }

        /// <summary>
        /// Merge-safe page update (ADR-0021 §9): appearance merges through
        /// GetEx → SetEx preserving linked style/template, only supplied
        /// metadata properties are written, and page events merge through
        /// GetEx → PutEx (explicit null clears that event).
        /// </summary>
        private void ApplyPagePropertiesOnSta(PagePropertiesSpec spec)
        {
            if (spec.HasAnyAppearance)
            {
                ComInvocationResult appearanceResult;
                try
                {
                    appearanceResult = InvokeOnSta(
                        MemberPageAppearanceGetEx,
                        ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Int16(), ComOut.Bool(),
                        ComOut.Int16(), ComOut.Int16(), ComOut.Int32(), ComOut.Int32());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    throw PageComFailure(MemberPageAppearanceGetEx, ex);
                }

                PageAppearanceInfo merged = PageAppearanceMerger.MergeAppearance(
                    PageAppearanceFromGetEx(appearanceResult), spec);
                try
                {
                    InvokeOnSta(
                        MemberPageAppearanceSetEx,
                        merged.Style ?? string.Empty,
                        merged.Template ?? string.Empty,
                        (short)(merged.Resolution ?? 0),
                        merged.Titlebar ?? false,
                        (short)(merged.Width ?? 0),
                        (short)(merged.Height ?? 0),
                        merged.BackOn ?? 0,
                        merged.BackOff ?? (merged.BackOn ?? 0));
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    throw PageComFailure(MemberPageAppearanceSetEx, ex);
                }
            }

            if (spec.HasTitle) PropertyPutOnSta(MemberPageTitle, spec.Title ?? string.Empty);
            if (spec.HasDescription) PropertyPutOnSta(MemberPageDescription, spec.Description ?? string.Empty);
            if (spec.HasArea) PropertyPutOnSta(MemberPageArea, spec.Area ?? string.Empty);
            if (spec.HasScanTime) PropertyPutOnSta(MemberPageScanTime, spec.ScanTime ?? string.Empty);
            if (spec.HasLogDevice) PropertyPutOnSta(MemberPageLogDevice, spec.LogDevice ?? string.Empty);
            if (spec.HasPreviousPage) PropertyPutOnSta(MemberPagePrevious, spec.PreviousPage ?? string.Empty);
            if (spec.HasNextPage) PropertyPutOnSta(MemberPageNext, spec.NextPage ?? string.Empty);
            if (spec.HasCluster) PropertyPutOnSta(MemberPageClusterName, spec.Cluster ?? string.Empty);
            if (spec.ClusterInherit.HasValue) PropertyPutOnSta(MemberPageClusterInherit, spec.ClusterInherit.Value);

            if (spec.PageEvents != null)
            {
                ComInvocationResult eventsResult;
                try
                {
                    eventsResult = InvokeOnSta(
                        MemberPageEventsGetEx,
                        ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    throw PageComFailure(MemberPageEventsGetEx, ex);
                }

                PageEventsProperties mergedEvents = PageAppearanceMerger.MergeEvents(
                    EventsFromGetEx(eventsResult), spec.PageEvents);
                string[] values = mergedEvents.OrderedValues();
                try
                {
                    InvokeOnSta(MemberPageEventsPutEx, values[0], values[1], values[2], values[3], values[4], values[5]);
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    throw PageComFailure(MemberPageEventsPutEx, ex);
                }
            }
        }

        /// <summary>
        /// Read page appearance/metadata/events for inspect (#54, ADR-0021 §9).
        /// A non-RPC <c>PageAppearanceGetEx</c> failure returns null
        /// (unavailable); RPC session loss rethrows so the session is reset.
        /// </summary>
        public PageAppearanceInfo ReadPageAppearance(string projectName, string pageName)
        {
            RequireProjectName(projectName);
            RequirePageName(pageName);
            ThrowIfModalDialog();
            return RunSta<PageAppearanceInfo>("ReadPageAppearance", _pageTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                EnsurePageOpenOnSta(projectName, pageName);
                try
                {
                    ComInvocationResult appearanceResult = InvokeOnSta(
                        MemberPageAppearanceGetEx,
                        ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Int16(), ComOut.Bool(),
                        ComOut.Int16(), ComOut.Int16(), ComOut.Int32(), ComOut.Int32());
                    PageAppearanceInfo info = PageAppearanceFromGetEx(appearanceResult);
                    info.Title = TryReadPagePropertyStringOnSta(MemberPageTitle);
                    info.Description = TryReadPagePropertyStringOnSta(MemberPageDescription);
                    info.Area = TryReadPagePropertyStringOnSta(MemberPageArea);
                    info.ScanTime = TryReadPagePropertyStringOnSta(MemberPageScanTime);
                    info.LogDevice = TryReadPagePropertyStringOnSta(MemberPageLogDevice);
                    info.PreviousPage = TryReadPagePropertyStringOnSta(MemberPagePrevious);
                    info.NextPage = TryReadPagePropertyStringOnSta(MemberPageNext);
                    info.Cluster = TryReadPagePropertyStringOnSta(MemberPageClusterName);
                    info.ClusterInherit = TryReadPagePropertyBoolOnSta(MemberPageClusterInherit);
                    try
                    {
                        ComInvocationResult eventsResult = InvokeOnSta(
                            MemberPageEventsGetEx,
                            ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
                        info.PageEvents = EventsFromGetEx(eventsResult);
                    }
                    catch (ComInvocationException ex)
                    {
                        if (IsRpcSessionLoss(ex)) throw;
                    }

                    return info;
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    return null;
                }
            });
        }

        private string TryReadPagePropertyStringOnSta(string member)
        {
            try
            {
                ComInvocationResult result = _invoker.InvokePropertyGet(_application, member);
                return ToStringOrNull(result != null ? result.ReturnValue : null);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                return null;
            }
        }

        private bool? TryReadPagePropertyBoolOnSta(string member)
        {
            try
            {
                ComInvocationResult result = _invoker.InvokePropertyGet(_application, member);
                return ToBooleanOrNull(result != null ? result.ReturnValue : null);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                return null;
            }
        }

        private static readonly string[] InlinePropertyBagKeys =
        {
            "fill_color", "line_color", "text_color", "visibility",
            "display_value", "display_value_type", "touch_cicode",
            "alarm_indicator", "alarm_indicator_enabled",
            "symbol_set", "fill_color_animation", "fill_level", "display_states",
            "movement", "scaling", "rotation", "slider", "touch", "access", "trend",
            "scale_x", "scale_y", "rotate_deg",
            // Ticket #52 visual styling keys (inline == set_properties).
            "font", "font_size", "text_style", "text_align", "display_format",
            "button", "line_width", "line_style", "rectangle_style", "borderless",
            "filled", "corner_radius", "gradient", "effect_3d",
            "ellipse_style", "start_angle", "end_angle", "alarm_indicator_style"
        };

        private static bool MutationHasInlineProperties(GraphicsPageMutation mutation)
        {
            if (mutation == null) return false;
            if (mutation.HasInlineProperties) return true;
            if (mutation.InlineProperties != null && mutation.InlineProperties.Count > 0) return true;
            if (mutation.InlineClearedProperties != null && mutation.InlineClearedProperties.Count > 0) return true;

            // Direct-DTO fallback (legacy/test construction without the
            // inline bags): a placement carrying set_properties-shaped
            // typed/bag state or clears is requesting inline application.
            bool isSymbolSetPlacement = string.Equals(
                mutation.Operation, "place_symbol_set", StringComparison.Ordinal);
            // Ticket #53: Trend is the place_trend PLACEMENT block, so it
            // only counts as inline state on other placement kinds.
            bool isTrendPlacement = string.Equals(
                mutation.Operation, "place_trend", StringComparison.Ordinal);
            if (mutation.ClearedProperties != null && mutation.ClearedProperties.Count > 0) return true;
            if (mutation.FillColorValue != null || mutation.LineColorValue != null
                || mutation.TextColorValue != null || mutation.FillColorAnimation != null
                || mutation.FillLevel != null || mutation.DisplayStates != null
                || mutation.Movement != null || mutation.Scaling != null
                || mutation.Rotation != null || mutation.Slider != null
                || mutation.Touch != null || mutation.Access != null || mutation.AffineScale != null) return true;
            if (!isTrendPlacement && mutation.Trend != null) return true;
            if (mutation.Font != null || mutation.FontSize.HasValue || mutation.TextStyle.HasValue
                || mutation.TextAlignCode.HasValue || mutation.DisplayFormat != null
                || mutation.Button != null || mutation.LineWidth.HasValue || mutation.LineStyleCode.HasValue
                || mutation.RectangleStyleCode.HasValue || mutation.Borderless.HasValue
                || mutation.Filled.HasValue || mutation.CornerRadius.HasValue
                || mutation.Gradient != null || mutation.Effect3d != null
                || mutation.EllipseStyleCode.HasValue || mutation.StartAngle.HasValue
                || mutation.EndAngle.HasValue || mutation.AlarmIndicatorStyle != null) return true;
            if (!isSymbolSetPlacement && mutation.SymbolSet != null) return true;
            if (mutation.Properties != null)
            {
                foreach (string key in InlinePropertyBagKeys)
                {
                    if (isSymbolSetPlacement && string.Equals(key, "symbol_set", StringComparison.Ordinal)) continue;
                    if (isTrendPlacement && string.Equals(key, "trend", StringComparison.Ordinal)) continue;
                    object value;
                    if (mutation.Properties.TryGetValue(key, out value) && value != null) return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Apply inline placement properties (ticket #51) immediately
        /// after placement: select the newly placed object and run the
        /// exact <see cref="ApplyPropertiesOnSta"/> path with
        /// <c>AnimationNumber</c> set to the placed AN, so compatibility
        /// failures report the placed AN and fail the batch (the caller
        /// rolls back to the .ctg Snapshot Backup). The synthetic
        /// mutation carries only the inline bags — placement mirrors
        /// (x/y/text/library fields) and, for place_symbol_set, the
        /// placement Symbol Set binding are never re-applied.
        /// </summary>
        private void ApplyInlinePropertiesAfterPlacementOnSta(GraphicsPageMutation mutation, int placedAn)
        {
            if (!MutationHasInlineProperties(mutation)) return;

            bool useInlineBags = mutation.InlineProperties != null && mutation.InlineProperties.Count > 0
                || mutation.InlineClearedProperties != null && mutation.InlineClearedProperties.Count > 0
                || mutation.HasInlineProperties;
            var inlineProperties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (useInlineBags && mutation.InlineProperties != null)
            {
                foreach (KeyValuePair<string, object> pair in mutation.InlineProperties)
                {
                    inlineProperties[pair.Key] = pair.Value;
                }
            }
            else if (mutation.Properties != null)
            {
                bool isSymbolSetPlacement = string.Equals(mutation.Operation, "place_symbol_set", StringComparison.Ordinal);
                bool isTrendPlacementBag = string.Equals(mutation.Operation, "place_trend", StringComparison.Ordinal);
                foreach (string key in InlinePropertyBagKeys)
                {
                    if (isSymbolSetPlacement && string.Equals(key, "symbol_set", StringComparison.Ordinal)) continue;
                    if (isTrendPlacementBag && string.Equals(key, "trend", StringComparison.Ordinal)) continue;
                    object value;
                    if (mutation.Properties.TryGetValue(key, out value) && value != null)
                    {
                        inlineProperties[key] = value;
                    }
                }
            }

            IReadOnlyCollection<string> inlineCleared = useInlineBags
                ? (mutation.InlineClearedProperties ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase))
                : (mutation.ClearedProperties ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            bool isPlaceSymbolSet = string.Equals(mutation.Operation, "place_symbol_set", StringComparison.Ordinal);
            bool inlineHasSymbolSet = inlineProperties.ContainsKey("symbol_set");
            // Ticket #53: on place_trend the Trend block is the placement
            // payload (already written by PropertiesTrendPutEx during
            // placement), so the synthetic inline mutation must not
            // re-apply it unless inline properties explicitly carried a
            // trend block (bag key present).
            bool isPlaceTrendInline = string.Equals(mutation.Operation, "place_trend", StringComparison.Ordinal);
            bool inlineHasTrend = inlineProperties.ContainsKey("trend");
            var synthetic = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = placedAn,
                Properties = inlineProperties,
                ClearedProperties = inlineCleared,
                FillColorValue = mutation.FillColorValue,
                LineColorValue = mutation.LineColorValue,
                TextColorValue = mutation.TextColorValue,
                SymbolSet = isPlaceSymbolSet && !inlineHasSymbolSet ? null : mutation.SymbolSet,
                FillColorAnimation = mutation.FillColorAnimation,
                FillLevel = mutation.FillLevel,
                DisplayStates = mutation.DisplayStates,
                Movement = mutation.Movement,
                Scaling = mutation.Scaling,
                Rotation = mutation.Rotation,
                Slider = mutation.Slider,
                Touch = mutation.Touch,
                Access = mutation.Access,
                Trend = isPlaceTrendInline && !inlineHasTrend ? null : mutation.Trend,
                Anchor = mutation.Anchor,
                FitWidth = mutation.FitWidth,
                AffineScale = mutation.AffineScale,
                Font = mutation.Font,
                FontSize = mutation.FontSize,
                TextStyle = mutation.TextStyle,
                TextAlignCode = mutation.TextAlignCode,
                DisplayFormat = mutation.DisplayFormat,
                Button = mutation.Button,
                LineWidth = mutation.LineWidth,
                LineStyleCode = mutation.LineStyleCode,
                RectangleStyleCode = mutation.RectangleStyleCode,
                Borderless = mutation.Borderless,
                Filled = mutation.Filled,
                CornerRadius = mutation.CornerRadius,
                Gradient = mutation.Gradient,
                Effect3d = mutation.Effect3d,
                EllipseStyleCode = mutation.EllipseStyleCode,
                StartAngle = mutation.StartAngle,
                EndAngle = mutation.EndAngle,
                AlarmIndicatorStyle = mutation.AlarmIndicatorStyle
            };

            mutation.AnimationNumber = placedAn;
            InvokeOnSta(MemberPageSelectObject, (short)placedAn);
            ApplyPropertiesOnSta(synthetic);
        }

        private void ExecutePrimitiveOnSta(GraphicsPageMutation mutation)
        {
            short x = (short)(mutation.X ?? 0);
            short y = (short)(mutation.Y ?? 0);
            short width = (short)(mutation.Width ?? 0);
            short height = (short)(mutation.Height ?? 0);
            short toX = (short)(x + width);
            short toY = (short)(y + height);
            switch (mutation.PrimitiveType ?? string.Empty)
            {
                case "line_pipe":
                    InvokeOnSta(MemberDrawPipeStart, x, y);
                    InvokeOnSta(MemberDrawPipeSection, toX, toY);
                    InvokeOnSta(MemberDrawPipeEnd);
                    break;

                case "rectangle":
                    InvokeOnSta(MemberDrawRectangle, x, y, toX, toY);
                    break;

                case "ellipse":
                    InvokeOnSta(MemberDrawEllipse, x, y, toX, toY);
                    break;

                case "text":
                    InvokeOnSta(MemberDrawText, mutation.Text ?? string.Empty, x, y);
                    break;

                case "button":
                    InvokeOnSta(MemberDrawButton, x, y, toX, toY);
                    if (mutation.Text != null)
                    {
                        InvokeOnSta(MemberPropertiesButtonPut, (short)0, mutation.Text, string.Empty, string.Empty, string.Empty);
                    }

                    break;

                case "number_display":
                    InvokeOnSta(MemberDrawNumber, x, y);
                    if (mutation.Text != null)
                    {
                        InvokeOnSta(MemberPropertiesDisplayValuePut, (short)3, mutation.Text, string.Empty, string.Empty, string.Empty, string.Empty);
                    }

                    break;

                default:
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Unsupported primitive type '" + (mutation.PrimitiveType ?? string.Empty) + "'.",
                        new Dictionary<string, object> { { "primitive_type", mutation.PrimitiveType } });
            }
        }

        /// <summary>
        /// Spike-locked text placement finish (ticket #65, ADR-0023
        /// Probe 1): single-line <c>DrawText</c> is always left-anchored at
        /// <c>AttributeX</c> (<c>AttributeTextJustification</c> only
        /// justifies multiline lines within the widest line), and a
        /// font-size put after <c>DrawText(x, y)</c> shifts Y by −8px.
        /// After all typography puts, center/right alignment with an
        /// explicit box width shifts by the read-back extent, and any
        /// font-size placement re-anchors at the requested (x, y).
        /// Plain placements without typography never read extents or
        /// reposition. RPC session loss always rethrows.
        /// </summary>
        private void ApplyTextPlacementAlignmentOnSta(GraphicsPageMutation mutation)
        {
            string primitiveType = mutation.PrimitiveType ?? string.Empty;
            if (!string.Equals(primitiveType, "text", StringComparison.Ordinal)
                && !string.Equals(primitiveType, "number_display", StringComparison.Ordinal))
            {
                return;
            }

            if (!mutation.X.HasValue || !mutation.Y.HasValue) return;
            int reqX = mutation.X.Value;
            int reqY = mutation.Y.Value;
            int reqWidth = mutation.Width ?? 0;

            int? alignCode = ResolvePlacementTextAlignCode(mutation);
            int? fontSize = ResolvePlacementFontSize(mutation);

            if ((alignCode == 2 || alignCode == 1) && reqWidth > 0)
            {
                int? readX = TryReadCoordinateOnSta(MemberAttributeX);
                int? extentX = TryReadCoordinateOnSta(MemberAttributeExtentX);
                if (readX.HasValue && extentX.HasValue)
                {
                    int extentWidth = extentX.Value - readX.Value;
                    if (extentWidth > 0)
                    {
                        int targetX = alignCode == 2
                            ? reqX + (reqWidth - extentWidth) / 2
                            : reqX + reqWidth - extentWidth;
                        TryPositionAtOnSta(targetX, reqY);
                        return;
                    }
                }
            }

            // Left alignment (or no explicit alignment) with a font-size
            // put during placement: re-anchor to kill the −8px Y drift.
            if (fontSize.HasValue)
            {
                TryPositionAtOnSta(reqX, reqY);
            }
        }

        private static int? ResolvePlacementTextAlignCode(GraphicsPageMutation mutation)
        {
            if (mutation.TextAlignCode.HasValue) return mutation.TextAlignCode;
            object value;
            if (mutation.InlineProperties != null
                && mutation.InlineProperties.TryGetValue("text_align", out value) && value != null)
            {
                int code;
                string ignored;
                if (VisualDesignStyling.TryParseTextAlign(value, out code, out ignored)) return code;
            }

            if (mutation.Properties != null
                && mutation.Properties.TryGetValue("text_align", out value) && value != null)
            {
                int code;
                string ignored;
                if (VisualDesignStyling.TryParseTextAlign(value, out code, out ignored)) return code;
            }

            return null;
        }

        private static int? ResolvePlacementFontSize(GraphicsPageMutation mutation)
        {
            if (mutation.FontSize.HasValue) return mutation.FontSize;
            object value;
            if (mutation.InlineProperties != null
                && mutation.InlineProperties.TryGetValue("font_size", out value) && value != null)
            {
                int parsed;
                if (FillAndDisplayAnimationParser.TryParseInt(value, out parsed)) return parsed;
            }

            if (mutation.Properties != null
                && mutation.Properties.TryGetValue("font_size", out value) && value != null)
            {
                int parsed;
                if (FillAndDisplayAnimationParser.TryParseInt(value, out parsed)) return parsed;
            }

            return null;
        }

        /// <summary>
        /// Apply allow-listed <c>set_properties</c> values to the
        /// currently selected object in a fixed order (geometry first,
        /// then text/colors/visibility/display/touch/alarm) so batch
        /// behaviour is deterministic regardless of bag ordering.
        /// </summary>
        private void ApplyPropertiesOnSta(GraphicsPageMutation mutation)
        {
            IReadOnlyDictionary<string, object> properties =
                mutation.Properties ?? new Dictionary<string, object>();

            object value;
            bool hasX = properties.TryGetValue("x", out value) && value != null;
            int newX = hasX ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;
            bool hasY = properties.TryGetValue("y", out value) && value != null;
            int newY = hasY ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : 0;
            if (hasX || hasY)
            {
                if (!hasX) newX = Convert.ToInt32(InvokeOnSta(MemberAttributeX).ReturnValue);
                if (!hasY) newY = Convert.ToInt32(InvokeOnSta(MemberAttributeY).ReturnValue);
                InvokeOnSta(MemberPositionAt, (short)newX, (short)newY);
            }

            // Ticket #54 affine scaling (ADR-0021 §8): read the pre-Put
            // matrix + page anchor AFTER any PositionAt move, then Put the
            // anchor-preserving matrix (local-origin rule for composites).
            AffineScaleProperties affine = ResolveAffineScale(mutation);
            if (affine != null)
            {
                ApplyAffineScaleOnSta(mutation, affine);
            }

            if (properties.TryGetValue("text", out value) && value != null)
            {
                PropertyPutOnSta(MemberAttributeText, Convert.ToString(value, CultureInfo.InvariantCulture));
            }

            // Static colours (ticket #44, ADR-0020 §2): legacy palette
            // integers keep the exact existing I2 Attribute*Colour puts;
            // TrueColor writes the I4 *OnColourEx/*OffColourEx pair
            // (direct RGB 0x00RRGGBB; Off == On when non-flashing).
            ApplyStaticColorOnSta(mutation, "fill_color", mutation.FillColorValue,
                MemberAttributeFillColour, MemberAttributeFillOnColourEx, MemberAttributeFillOffColourEx, isFill: true);
            ApplyStaticColorOnSta(mutation, "line_color", mutation.LineColorValue,
                MemberAttributeLineColour, MemberAttributeLineOnColourEx, MemberAttributeLineOffColourEx, isFill: false);
            ApplyStaticColorOnSta(mutation, "text_color", mutation.TextColorValue,
                MemberAttributeTextColour, MemberAttributeTextOnColourEx, MemberAttributeTextOffColourEx, isFill: false);

            // Ticket #52 visual design lane (ADR-0021 §§1–5): typography,
            // styled buttons, shape styling/effects, ellipse arcs and
            // full alarm-indicator styling. Runs after the static-colour
            // lane so an explicit `filled` wins over the TrueColor-fill
            // SetFill side effect above.
            ApplyVisualDesignOnSta(mutation);

            // Symbol Set authoring + explicit-null clear (ticket #45,
            // ADR-0020 §4/§5): only exact class "Set" accepts symbol_set;
            // incompatible targets fail validation_failed here so the
            // mutation service rolls the .ctg Snapshot Backup back.
            SymbolSetBinding symbolSetBinding = ResolveSymbolSetBinding(mutation);
            bool clearsSymbolSet = mutation.ClearedProperties != null
                && mutation.ClearedProperties.Any(key => string.Equals(
                    GraphicsAnimationCompatibility.NormalizeCategory(key),
                    GraphicsAnimationCompatibility.CategorySymbolSet,
                    StringComparison.Ordinal));
            if (symbolSetBinding != null || clearsSymbolSet)
            {
                int targetAn = mutation.AnimationNumber ?? BagInt(properties, "an", 0);
                string objectClass = ReadClassOnSta();
                GraphicsAnimationCompatibility.ThrowIfIncompatible(
                    targetAn, objectClass, GraphicsAnimationCompatibility.CategorySymbolSet);
                if (symbolSetBinding != null)
                {
                    ApplySymbolSetBindingOnSta(symbolSetBinding, targetAn);
                }
                else
                {
                    ClearSymbolSetOnSta();
                }
            }

            // Ticket #46 animations: explicit-null clears run first
            // (mutation.ClearedProperties distinguishes "clear" from
            // "omitted, preserve"), then structured writes. Running
            // clears first keeps a display_states clear from clobbering a
            // legacy display_value write later in this method.
            ApplyAnimationClearsOnSta(mutation);
            ApplyFillColorAnimationOnSta(mutation);
            ApplyFillLevelOnSta(mutation);
            ApplyDisplayStatesOnSta(mutation);

            // Ticket #53 (ADR-0021 §6): live Trend Object block, gated
            // strictly to Trend-class objects inside ApplyTrendOnSta
            // (including the explicit trend:null pen clear).
            ApplyTrendOnSta(mutation);

            // Ticket #47 transformations/slider/touch/access lane
            // (including its explicit-null clears). Returns true when a
            // structured touch binding (or touch clear) was applied, in
            // which case the legacy touch_cicode shorthand below is
            // superseded (service mutual exclusion keeps both from ever
            // arriving together through mutate_graphics_page).
            bool touchHandled = ApplyTransformTouchAccessOnSta(mutation);

            if (properties.TryGetValue("visibility", out value) && value != null)
            {
                PropertyPutOnSta(MemberPropertyVisibility, Convert.ToString(value, CultureInfo.InvariantCulture));
            }

            if (properties.TryGetValue("display_value", out value) && value != null)
            {
                string expression = Convert.ToString(value, CultureInfo.InvariantCulture);
                short displayType = DisplayTypeFromBag(properties, mutation.DisplayFormat);
                try
                {
                    InvokeOnSta(
                        MemberPropertiesDisplayValuePut,
                        displayType, expression, string.Empty, string.Empty, string.Empty, string.Empty);
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    string objectClass = SafeReadClassOnSta();
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Object (class '" + (objectClass ?? "unknown") + "') rejected 'display_value': Citect Graphics Builder only supports 'display_value' on Text/Number objects ('text' or 'number_display' primitives). Use 'fill_color', 'visibility', or 'touch_cicode' on shapes and buttons.",
                        new Dictionary<string, object>
                        {
                            { "property", "display_value" },
                            { "object_class", objectClass },
                            { "expression", expression },
                            { "hresult", "0x" + ex.HResultCode.ToString("X8") }
                        });
                }
            }

            if (!touchHandled && properties.TryGetValue("touch_cicode", out value) && value != null)
            {
                InvokeOnSta(
                    MemberPropertiesInputTouchPut,
                    TouchActionDown,
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    string.Empty,
                    TouchRepeatRateForDown);
            }

            if (properties.TryGetValue("alarm_indicator", out value) && value != null)
            {
                PropertyPutOnSta(MemberAlarmIndicatorSetExpr, Convert.ToString(value, CultureInfo.InvariantCulture));
                PropertyPutOnSta(MemberAlarmIndicatorSetEnabled, true);
            }

            if (properties.TryGetValue("alarm_indicator_enabled", out value) && value != null)
            {
                PropertyPutOnSta(MemberAlarmIndicatorSetEnabled, Convert.ToBoolean(value, CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// Resolve the affine spec (ticket #54): typed DTO wins, else the
        /// <c>scale_x</c>/<c>scale_y</c>/<c>rotate_deg</c> bag mirror is
        /// parsed+validated through the same Core parser. Null when absent.
        /// </summary>
        private static AffineScaleProperties ResolveAffineScale(GraphicsPageMutation mutation)
        {
            if (mutation.AffineScale != null)
            {
                AffineScaleProperties spec = mutation.AffineScale;
                if (spec.HasAny)
                {
                    if ((spec.ScaleX.HasValue && !AffineTransformMath.IsValidScale(spec.ScaleX.Value))
                        || (spec.ScaleY.HasValue && !AffineTransformMath.IsValidScale(spec.ScaleY.Value)))
                    {
                        throw new ToolException(
                            ToolErrorCode.ValidationFailed,
                            "Affine scaling failed validation: scale_x/scale_y must be finite numbers between 0.05 and 20.0.",
                            new Dictionary<string, object> { { "property", "scale_x" }, { "reason", "invalid_affine_scale" } });
                    }

                    if (spec.RotateDeg.HasValue && !AffineTransformMath.IsValidRotateDeg(spec.RotateDeg.Value))
                    {
                        throw new ToolException(
                            ToolErrorCode.ValidationFailed,
                            "Affine scaling failed validation: rotate_deg must be a finite number between -360 and 360.",
                            new Dictionary<string, object> { { "property", "rotate_deg" }, { "reason", "invalid_affine_scale" } });
                    }
                }

                return spec.HasAny ? spec : null;
            }

            AffineScaleProperties parsed;
            string error;
            if (PagePropertiesParser.TryParseAffineBag(mutation.Properties, out parsed, out error))
            {
                return parsed;
            }

            if (mutation.Properties != null
                && (mutation.Properties.ContainsKey("scale_x") || mutation.Properties.ContainsKey("scale_y") || mutation.Properties.ContainsKey("rotate_deg")))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Affine scaling failed validation: " + error,
                    new Dictionary<string, object> { { "property", "scale_x" }, { "reason", "invalid_affine_scale" } });
            }

            return null;
        }

        /// <summary>
        /// Anchor-preserving affine Put (ADR-0021 §8): ALWAYS read the
        /// pre-Put matrix (<c>AttributeTransformationMatrixGet</c> 6×R8 outs)
        /// and the page anchor (<c>AttributeX</c>/<c>AttributeY</c>) on STA,
        /// compute the local-origin-preserving matrix, then
        /// <c>AttributeTransformationMatrixPut(A, B, C, D, H, K)</c>.
        /// </summary>
        private void ApplyAffineScaleOnSta(GraphicsPageMutation mutation, AffineScaleProperties spec)
        {
            string currentMember = MemberAttributeTransformationMatrixGet;
            try
            {
                // Ticket #65 (ADR-0023 Probe 3): Symbol-class objects rebase
                // their local coordinates on MatrixPut, so the legacy
                // anchor-preserving Put moves them off-page. Pure scale on a
                // Symbol instead emits the rebase recipe keeping the native
                // top-left exact: MatrixPut(sx, 0, 0, sy, X, Y + sy*nativeH).
                // Set and all other classes keep the proven legacy path.
                bool pureScale = !spec.RotateDeg.HasValue || spec.RotateDeg.Value == 0.0;
                if (pureScale
                    && string.Equals(
                        GraphicsAnimationCompatibility.NormalizeClass(SafeReadClassOnSta()),
                        GraphicsAnimationCompatibility.ClassSymbol,
                        StringComparison.Ordinal))
                {
                    GraphicsObjectBounds native = TryReadBoundsOnSta();
                    if (native != null)
                    {
                        currentMember = MemberAttributeTransformationMatrixPut;
                        InvokeOnSta(
                            MemberAttributeTransformationMatrixPut,
                            spec.EffectiveScaleX, 0.0, 0.0, spec.EffectiveScaleY,
                            (double)native.X,
                            native.Y + spec.EffectiveScaleY * native.Height);
                        return;
                    }
                }

                ComInvocationResult matrixResult = InvokeOnSta(
                    MemberAttributeTransformationMatrixGet,
                    ComOut.Double(), ComOut.Double(), ComOut.Double(), ComOut.Double(), ComOut.Double(), ComOut.Double());
                double a0 = matrixResult != null ? (matrixResult.OutDouble(0) ?? 1.0) : 1.0;
                double b0 = matrixResult != null ? (matrixResult.OutDouble(1) ?? 0.0) : 0.0;
                double c0 = matrixResult != null ? (matrixResult.OutDouble(2) ?? 0.0) : 0.0;
                double d0 = matrixResult != null ? (matrixResult.OutDouble(3) ?? 1.0) : 1.0;
                double h0 = matrixResult != null ? (matrixResult.OutDouble(4) ?? 0.0) : 0.0;
                double k0 = matrixResult != null ? (matrixResult.OutDouble(5) ?? 0.0) : 0.0;

                currentMember = MemberAttributeX;
                double anchorX = Convert.ToDouble(InvokeOnSta(MemberAttributeX).ReturnValue, CultureInfo.InvariantCulture);
                currentMember = MemberAttributeY;
                double anchorY = Convert.ToDouble(InvokeOnSta(MemberAttributeY).ReturnValue, CultureInfo.InvariantCulture);

                AffineMatrix matrix = AffineTransformMath.ComputeAnchorPreserving(
                    spec, a0, b0, c0, d0, h0, k0, anchorX, anchorY);
                currentMember = MemberAttributeTransformationMatrixPut;
                InvokeOnSta(
                    MemberAttributeTransformationMatrixPut,
                    matrix.A, matrix.B, matrix.C, matrix.D, matrix.H, matrix.K);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                int an = TargetAnimationNumber(mutation);
                string property = spec.ScaleX.HasValue ? "scale_x"
                    : spec.ScaleY.HasValue ? "scale_y"
                    : "rotate_deg";
                throw VisualComValidationFailed(currentMember, property, an, SafeReadClassOnSta(), ex);
            }
        }

        /// <summary>
        /// Resolve the Symbol Set binding for a mutation (ticket #45):
        /// the typed DTO wins; a direct-bag <c>symbol_set</c> mirror
        /// (tests/legacy DTO construction) is parsed through the same
        /// Core parser. Returns null when the operation carries none.
        /// </summary>
        private static SymbolSetBinding ResolveSymbolSetBinding(GraphicsPageMutation mutation)
        {
            if (mutation == null) return null;
            if (mutation.SymbolSet != null) return mutation.SymbolSet;
            if (mutation.Properties == null) return null;
            object bagValue;
            if (!mutation.Properties.TryGetValue("symbol_set", out bagValue) || bagValue == null)
            {
                return null;
            }

            var typed = bagValue as SymbolSetBinding;
            if (typed != null) return typed;

            var issues = new List<SymbolSetValidationIssue>();
            SymbolSetBinding parsed;
            if (!SymbolSetAnimation.TryParseBlock(bagValue, "symbol_set", out parsed, issues))
            {
                string detail = issues.Count > 0 ? issues[0].Message : "invalid Symbol Set block.";
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Symbol Set binding failed validation: " + detail,
                    new Dictionary<string, object> { { "property", "symbol_set" }, { "reason", "invalid_symbol_set" } });
            }

            return parsed;
        }

        /// <summary>
        /// Apply a Symbol Set binding to the currently selected object
        /// (ticket #45, ADR-0020 §1/§3): <c>PropertiesSymbolSetPut</c>
        /// (type + expressions A-E), then per frame
        /// <c>PropertiesSymbolSetSymbolPut</c> immediately followed by
        /// <c>PropertiesSymbolSetSymbolGetEx</c> verification — Put
        /// silently succeeds on an invalid element/index (and clears a
        /// valid slot), so a failed/empty GetEx fails the batch and the
        /// caller's Snapshot Backup rollback restores the page.
        /// </summary>
        private void ApplySymbolSetBindingOnSta(SymbolSetBinding binding, int animationNumber)
        {
            string[] padded = binding.PaddedExpressions();
            InvokeOnSta(
                MemberPropertiesSymbolSetPut,
                (short)binding.TypeCode, padded[0], padded[1], padded[2], padded[3], padded[4]);

            var frames = binding.Symbols != null
                ? binding.Symbols.Where(f => f != null).OrderBy(f => f.StateIndex).ToList()
                : new List<SymbolSetFrame>();
            foreach (SymbolSetFrame frame in frames)
            {
                InvokeOnSta(
                    MemberPropertiesSymbolSetSymbolPut,
                    (short)frame.StateIndex,
                    frame.LibraryName ?? string.Empty,
                    frame.SymbolName ?? string.Empty);
                VerifySymbolSetFrameOnSta(frame, animationNumber);
            }
        }

        private void VerifySymbolSetFrameOnSta(SymbolSetFrame frame, int animationNumber)
        {
            ComInvocationResult result;
            try
            {
                result = InvokeOnSta(
                    MemberPropertiesSymbolSetSymbolGetEx,
                    (short)frame.StateIndex, ComOut.Str(), ComOut.Str(), ComOut.Str());
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                throw SymbolSetFrameVerificationFailure(frame, animationNumber,
                    "PropertiesSymbolSetSymbolGetEx verification failed for state_index " + frame.StateIndex
                    + " ({library '" + frame.LibraryName + "', symbol '" + frame.SymbolName
                    + "'}): the Symbol Put did not take effect (ADR-0020 §3 — Put silently succeeds on invalid elements).",
                    "0x" + ex.HResultCode.ToString("X8"));
            }

            string element = ToStringOrNull(result.Out(3));
            string library = ToStringOrNull(result.Out(2));
            if (string.IsNullOrWhiteSpace(element))
            {
                throw SymbolSetFrameVerificationFailure(frame, animationNumber,
                    "PropertiesSymbolSetSymbolGetEx verification for state_index " + frame.StateIndex
                    + " returned an empty element ({library '" + frame.LibraryName + "', symbol '" + frame.SymbolName
                    + "'}): the Symbol Put did not take effect (ADR-0020 §3).",
                    null);
            }

            if (!string.Equals(element.Trim(), (frame.SymbolName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(library)
                    && !string.Equals(
                        SymbolSetAnimation.NormalizeLibraryStem(library),
                        SymbolSetAnimation.NormalizeLibraryStem(frame.LibraryName),
                        StringComparison.OrdinalIgnoreCase)))
            {
                throw SymbolSetFrameVerificationFailure(frame, animationNumber,
                    "PropertiesSymbolSetSymbolGetEx verification for state_index " + frame.StateIndex
                    + " returned {library '" + library + "', symbol '" + element
                    + "'} instead of the requested {library '" + frame.LibraryName + "', symbol '" + frame.SymbolName + "'}.",
                    null);
            }
        }

        private static ToolException SymbolSetFrameVerificationFailure(
            SymbolSetFrame frame, int animationNumber, string message, string hresult)
        {
            var details = new Dictionary<string, object>
            {
                { "an", animationNumber },
                { "animation_number", animationNumber },
                { "animation", GraphicsAnimationCompatibility.CategorySymbolSet },
                { "state_index", frame.StateIndex },
                { "library_name", frame.LibraryName },
                { "symbol_name", frame.SymbolName },
                { "reason", "symbol_set_frame_unverified" }
            };
            if (hresult != null) details["hresult"] = hresult;
            return new ToolException(ToolErrorCode.ValidationFailed, message, details);
        }

        /// <summary>
        /// Explicit-null Symbol Set clear (ticket #45, ADR-0020 §5):
        /// probe the currently populated slots first (range follows the
        /// current mode from <c>PropertiesSymbolSetGet</c>, so an on_off
        /// set costs 2 probes, not 256), clear each assigned slot via
        /// <c>PropertiesSymbolSetSymbolPut(idx, "", "")</c>, then reset
        /// with <c>PropertiesSymbolSetPut(0, "", "", "", "", "")</c>.
        /// Compatibility was already enforced by the caller.
        /// </summary>
        private void ClearSymbolSetOnSta()
        {
            int maxIndex = 31;
            try
            {
                ComInvocationResult current = InvokeOnSta(
                    MemberPropertiesSymbolSetGet,
                    ComOut.Int16(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
                int? currentType = ToInt32OrNull(current.Out(0));
                int probedMax = currentType.HasValue
                    ? SymbolSetAnimation.MaxStateIndexForTypeCode(currentType.Value)
                    : -1;
                if (probedMax >= 0) maxIndex = probedMax;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                // Unreadable current binding: fall back to the multistate
                // probe range; the final reset Put below still runs.
            }

            for (int index = 0; index <= maxIndex; index++)
            {
                bool assigned;
                try
                {
                    ComInvocationResult probe = InvokeOnSta(
                        MemberPropertiesSymbolSetSymbolGetEx,
                        (short)index, ComOut.Str(), ComOut.Str(), ComOut.Str());
                    assigned = !string.IsNullOrWhiteSpace(ToStringOrNull(probe.Out(3)));
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    assigned = false;
                }

                if (assigned)
                {
                    InvokeOnSta(MemberPropertiesSymbolSetSymbolPut, (short)index, string.Empty, string.Empty);
                }
            }

            InvokeOnSta(
                MemberPropertiesSymbolSetPut,
                (short)0, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        /// <summary>
        /// Ticket #47 lane: transformations (movement/scaling/rotation),
        /// interactive sliders, multi-action touch, and access metadata,
        /// including the Spike-locked explicit-null clear sequences
        /// (ADR-0020 §5). Typed DTO fields win; direct-bag callers are
        /// parsed through the same Core parser. Returns true when a
        /// structured touch binding or touch clear was applied.
        /// </summary>
        private bool ApplyTransformTouchAccessOnSta(GraphicsPageMutation mutation)
        {
            IReadOnlyDictionary<string, object> properties =
                mutation.Properties ?? new Dictionary<string, object>();
            IReadOnlyCollection<string> cleared = mutation.ClearedProperties ?? new HashSet<string>();

            MovementAnimationSpec movement = mutation.Movement
                ?? ResolveBagSpec<MovementAnimationSpec>(properties, "movement", TransformTouchAccessParser.TryParseMovement);
            ScalingAnimationSpec scaling = mutation.Scaling
                ?? ResolveBagSpec<ScalingAnimationSpec>(properties, "scaling", TransformTouchAccessParser.TryParseScaling);
            TransformationAxisSpec rotation = mutation.Rotation
                ?? ResolveBagSpec<TransformationAxisSpec>(properties, "rotation", TransformTouchAccessParser.TryParseRotation);
            SliderAnimationSpec slider = mutation.Slider
                ?? ResolveBagSpec<SliderAnimationSpec>(properties, "slider", TransformTouchAccessParser.TryParseSlider);
            MultiTouchSpec touch = mutation.Touch
                ?? ResolveBagSpec<MultiTouchSpec>(properties, "touch", TransformTouchAccessParser.TryParseTouch);
            AccessSpec access = mutation.Access
                ?? ResolveBagSpec<AccessSpec>(properties, "access", TransformTouchAccessParser.TryParseAccess);

            bool anySpec = movement != null || scaling != null || rotation != null
                || slider != null || touch != null || access != null;
            bool anyClear = ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryMovement)
                || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryScaling)
                || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryRotation)
                || ContainsClear(cleared, GraphicsAnimationCompatibility.CategorySlider)
                || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryTouch)
                || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryAccess);
            if (!anySpec && !anyClear)
            {
                return false;
            }

            // Spike-verified compatibility matrix (ADR-0020 §4): the #47
            // categories are accepted on every probed class, but the
            // fail-fast guard still runs per category against the live
            // object class so future matrix narrowing stays atomic.
            int an = mutation.AnimationNumber ?? BagInt(properties, "an", 0);
            string objectClass = SafeReadClassOnSta();
            if (movement != null || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryMovement))
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(an, objectClass, GraphicsAnimationCompatibility.CategoryMovement);
            }

            if (scaling != null || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryScaling))
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(an, objectClass, GraphicsAnimationCompatibility.CategoryScaling);
            }

            if (rotation != null || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryRotation))
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(an, objectClass, GraphicsAnimationCompatibility.CategoryRotation);
            }

            if (slider != null || ContainsClear(cleared, GraphicsAnimationCompatibility.CategorySlider))
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(an, objectClass, GraphicsAnimationCompatibility.CategorySlider);
            }

            if (touch != null || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryTouch))
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(an, objectClass, GraphicsAnimationCompatibility.CategoryTouch);
            }

            if (access != null || ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryAccess))
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(an, objectClass, GraphicsAnimationCompatibility.CategoryAccess);
            }

            // Transformations & sliders (centres only via the Put centre
            // parameters — never PropertiesTransCentreOffsetExpressPut).
            if (ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryMovement))
            {
                ClearTransformationOnSta(TransformationActions.MovementHorizontal);
                ClearTransformationOnSta(TransformationActions.MovementVertical);
            }
            else if (movement != null)
            {
                ApplyAxisOrClearOnSta(TransformationActions.MovementHorizontal, movement.Horizontal, movement.HorizontalCleared);
                ApplyAxisOrClearOnSta(TransformationActions.MovementVertical, movement.Vertical, movement.VerticalCleared);
            }

            if (ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryScaling))
            {
                ClearTransformationOnSta(TransformationActions.ScalingHorizontal);
                ClearTransformationOnSta(TransformationActions.ScalingVertical);
            }
            else if (scaling != null)
            {
                ApplyAxisOrClearOnSta(TransformationActions.ScalingHorizontal, scaling.Horizontal, scaling.HorizontalCleared);
                ApplyAxisOrClearOnSta(TransformationActions.ScalingVertical, scaling.Vertical, scaling.VerticalCleared);
            }

            if (ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryRotation))
            {
                ClearTransformationOnSta(TransformationActions.MovementRotational);
            }
            else if (rotation != null)
            {
                ApplyTransformationOnSta(TransformationActions.MovementRotational, rotation);
            }

            if (ContainsClear(cleared, GraphicsAnimationCompatibility.CategorySlider))
            {
                ClearTransformationOnSta(TransformationActions.SliderHorizontal);
                ClearTransformationOnSta(TransformationActions.SliderVertical);
                ClearTransformationOnSta(TransformationActions.SliderRotational);
            }
            else if (slider != null)
            {
                ApplyAxisOrClearOnSta(TransformationActions.SliderHorizontal, slider.Horizontal, slider.HorizontalCleared);
                ApplyAxisOrClearOnSta(TransformationActions.SliderVertical, slider.Vertical, slider.VerticalCleared);
                ApplyAxisOrClearOnSta(TransformationActions.SliderRotational, slider.Rotational, slider.RotationalCleared);
            }

            // Multi-action touch.
            bool touchHandled = false;
            if (ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryTouch))
            {
                ClearTouchOnSta(TouchActions.Up);
                ClearTouchOnSta(TouchActions.Down);
                ClearTouchOnSta(TouchActions.Repeat);
                touchHandled = true;
            }
            else if (touch != null)
            {
                ApplyTouchActionOrClearOnSta(TouchActions.Down, touch.Down, touch.DownCleared);
                ApplyTouchActionOrClearOnSta(TouchActions.Up, touch.Up, touch.UpCleared);
                ApplyTouchActionOrClearOnSta(TouchActions.Repeat, touch.Repeat, touch.RepeatCleared);
                touchHandled = true;
            }

            // Access metadata + conditional disable.
            if (ContainsClear(cleared, GraphicsAnimationCompatibility.CategoryAccess))
            {
                InvokeOnSta(MemberPropertiesAccessGeneralPut, string.Empty, string.Empty, string.Empty, (short)0, (short)0, string.Empty);
                InvokeOnSta(MemberPropertiesAccessDisablePut, string.Empty, false, (short)0);
            }
            else if (access != null)
            {
                if (access.HasGeneralFields)
                {
                    string name = access.Name;
                    string description = access.Description;
                    string tooltip = access.Tooltip;
                    string area = access.Area;
                    string privilege = access.Privilege;
                    string logDevice = access.LogDevice;

                    // Preserve omitted general fields on partial updates:
                    // explicit JSON null was mapped to "" in TryParseAccess,
                    // whereas omitted fields remain null on AccessSpec.
                    if (name == null || description == null || tooltip == null
                        || area == null || privilege == null || logDevice == null)
                    {
                        try
                        {
                            ComInvocationResult existing = InvokeOnSta(
                                MemberPropertiesAccessGeneralGetEx,
                                ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Str());
                            if (existing != null)
                            {
                                if (name == null) name = ToStringOrNull(existing.Out(0));
                                if (description == null) description = ToStringOrNull(existing.Out(1));
                                if (tooltip == null) tooltip = ToStringOrNull(existing.Out(2));
                                if (area == null) area = ToStringOrNull(existing.Out(3));
                                if (privilege == null) privilege = ToStringOrNull(existing.Out(4));
                                if (logDevice == null) logDevice = ToStringOrNull(existing.Out(5));
                            }
                        }
                        catch (ComInvocationException ex)
                        {
                            if (IsRpcSessionLoss(ex)) throw;
                        }
                    }

                    InvokeOnSta(
                        MemberPropertiesAccessGeneralPutEx,
                        name ?? string.Empty,
                        description ?? string.Empty,
                        tooltip ?? string.Empty,
                        area ?? string.Empty,
                        privilege ?? string.Empty,
                        logDevice ?? string.Empty);
                }

                if (access.HasDisable)
                {
                    if (access.DisableCleared || access.Disable == null)
                    {
                        InvokeOnSta(MemberPropertiesAccessDisablePut, string.Empty, false, (short)0);
                    }
                    else
                    {
                        InvokeOnSta(
                            MemberPropertiesAccessDisablePut,
                            access.Disable.Expression ?? string.Empty,
                            access.Disable.InsufficientPrivilege ?? false,
                            (short)AccessDisableStyles.CodeForStyle(access.Disable.Style));
                    }
                }
            }

            return touchHandled;
        }

        private delegate bool TransformTouchAccessTryParse<T>(object value, out T spec, out string error);

        private T ResolveBagSpec<T>(IReadOnlyDictionary<string, object> properties, string key, TransformTouchAccessTryParse<T> parser)
        {
            object value;
            if (properties == null || !properties.TryGetValue(key, out value) || value == null)
            {
                return default(T);
            }

            T spec;
            string error;
            if (!parser(value, out spec, out error))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Animation property '" + key + "' failed validation: " + error,
                    new Dictionary<string, object>
                    {
                        { "property", key },
                        { "reason", "invalid_animation_property" }
                    });
            }

            return spec;
        }

        private static bool ContainsClear(IReadOnlyCollection<string> cleared, string category)
        {
            if (cleared == null) return false;
            foreach (string key in cleared)
            {
                if (string.Equals(key, category, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private void ApplyAxisOrClearOnSta(int action, TransformationAxisSpec axis, bool cleared)
        {
            if (axis != null)
            {
                ApplyTransformationOnSta(action, axis);
            }
            else if (cleared)
            {
                ClearTransformationOnSta(action);
            }
        }

        private void ApplyTransformationOnSta(int action, TransformationAxisSpec axis)
        {
            InvokeOnSta(
                MemberPropertiesTransformationPut,
                (short)action,
                axis.Expression ?? string.Empty,
                axis.EffectiveRangeOrUpdate,
                axis.RangeMin ?? 0.0,
                axis.RangeMax ?? 0.0,
                (short)(axis.OffsetMin ?? 0),
                (short)(axis.OffsetMax ?? 0),
                axis.CustomCentre ?? false,
                (short)(axis.CentreOffsetRight ?? 0),
                (short)(axis.CentreOffsetDown ?? 0));
        }

        private void ClearTransformationOnSta(int action)
        {
            // Spike-locked clear (ADR-0020 §5): empty expression is the
            // disable signal; flag read-back quirks on cleared actions
            // are ignored by inspect gating.
            InvokeOnSta(
                MemberPropertiesTransformationPut,
                (short)action,
                string.Empty,
                false,
                0.0,
                0.0,
                (short)0,
                (short)0,
                false,
                (short)0,
                (short)0);
        }

        private void ApplyTouchActionOrClearOnSta(int action, TouchActionSpec spec, bool cleared)
        {
            if (spec != null)
            {
                InvokeOnSta(
                    MemberPropertiesInputTouchPut,
                    (short)action,
                    spec.Expression ?? string.Empty,
                    spec.LogMessage ?? string.Empty,
                    (short)spec.EffectiveRepeatRate);
            }
            else if (cleared)
            {
                ClearTouchOnSta(action);
            }
        }

        private void ClearTouchOnSta(int action)
        {
            InvokeOnSta(
                MemberPropertiesInputTouchPut,
                (short)action,
                string.Empty,
                string.Empty,
                TouchRepeatRateForDown);
        }

        /// <summary>
        /// Apply one static colour (ticket #44): the typed DTO value
        /// wins; direct-bag callers (tests/legacy DTO construction) are
        /// parsed through the same Core codec. Palette colours keep the
        /// legacy <c>I2</c> put byte-for-byte; TrueColor puts
        /// <c>OnColourEx</c> then <c>OffColourEx</c> as direct-RGB
        /// <c>I4</c>, and fill colours additionally set
        /// <c>AttributeSetFill</c> so the fill renders on fresh shapes
        /// (ADR-0020 §2: Ex puts alone do not render while unfilled).
        /// </summary>
        private void ApplyStaticColorOnSta(
            GraphicsPageMutation mutation, string key, GraphicsColorValue typed,
            string legacyMember, string onMember, string offMember, bool isFill)
        {
            GraphicsColorValue color = typed;
            IReadOnlyDictionary<string, object> properties =
                mutation.Properties ?? new Dictionary<string, object>();
            object bagValue;
            bool hasBagValue = properties.TryGetValue(key, out bagValue) && bagValue != null;
            if (color == null && hasBagValue)
            {
                string error;
                if (!GraphicsColorCodec.TryParse(bagValue, out color, out error))
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Static colour property '" + key + "' failed validation: " + error,
                        new Dictionary<string, object>
                        {
                            { "property", key },
                            { "reason", "invalid_static_color" }
                        });
                }
            }

            if (color == null)
            {
                return;
            }

            if (color.IsPalette)
            {
                PropertyPutOnSta(legacyMember, (short)color.PaletteIndex.Value);
                return;
            }

            PropertyPutOnSta(onMember, color.OnRgb);
            PropertyPutOnSta(offMember, color.OffRgb);
            if (isFill && IsAutoFillableShapeClassOnSta(SafeReadClassOnSta()))
            {
                PropertyPutOnSta(MemberAttributeSetFill, true);
            }
        }

        /// <summary>
        /// True when the selected object class is a fillable vector shape
        /// whose fresh COM default leaves <c>AttributeSetFill</c> off
        /// (<c>SquareV3</c>, <c>CircleV2</c>, <c>Pipe</c>, and closed
        /// <c>PolyLineV2</c>). Open polylines (<c>AttributePolygonOpen == 1</c>)
        /// and non-shape classes (<c>Text</c>, <c>Button</c>, <c>Line</c>) return false.
        /// </summary>
        private bool IsAutoFillableShapeClassOnSta(string objectClass)
        {
            string normalizedClass = GraphicsAnimationCompatibility.NormalizeClass(objectClass);
            if (string.Equals(normalizedClass, GraphicsAnimationCompatibility.ClassSquareV3, StringComparison.Ordinal)
                || string.Equals(normalizedClass, GraphicsAnimationCompatibility.ClassCircleV2, StringComparison.Ordinal)
                || string.Equals(normalizedClass, GraphicsAnimationCompatibility.ClassPipe, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(normalizedClass, GraphicsAnimationCompatibility.ClassPolyLineV2, StringComparison.Ordinal))
            {
                return !IsOpenPolylineOnSta();
            }

            return false;
        }

        private bool IsOpenPolylineOnSta()
        {
            try
            {
                ComInvocationResult openResult = InvokeOnSta(MemberAttributePolygonOpen);
                if (openResult != null && openResult.ReturnValue != null)
                {
                    return Convert.ToInt32(openResult.ReturnValue, CultureInfo.InvariantCulture) != 0;
                }

                return false;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Ticket #52 visual design writes (ADR-0021 §§1–5)
        // ------------------------------------------------------------------

        /// <summary>
        /// Apply ticket #52 visual styling to the currently selected
        /// object. Typed DTO fields win; direct-bag callers are parsed
        /// through the same Core validators (invalid direct values fail
        /// <c>validation_failed</c> here, never reaching COM). Spike-locked
        /// class gates (typography Text-only, button Button-only,
        /// corner/rectangle SquareV3-only, gradient SquareV3/CircleV2,
        /// ellipse CircleV2) fail <c>validation_failed</c> before any
        /// visual put so the caller rolls back the .ctg Snapshot Backup.
        /// Every COM failure rethrows RPC session loss unchanged.
        /// </summary>
        private void ApplyVisualDesignOnSta(GraphicsPageMutation mutation)
        {
            IReadOnlyDictionary<string, object> properties =
                mutation.Properties ?? new Dictionary<string, object>();
            IReadOnlyCollection<string> cleared =
                mutation.ClearedProperties ?? new HashSet<string>();

            // Direct-bag mutual exclusion (service path already rejects):
            // both raw keys supplied in one operation is ambiguous.
            object bagProbe;
            if (properties.TryGetValue("borderless", out bagProbe) && bagProbe != null
                && properties.TryGetValue("rectangle_style", out bagProbe) && bagProbe != null)
            {
                throw VisualValidationFailed(mutation, "borderless",
                    "'borderless' and 'rectangle_style' are mutually exclusive — 'borderless' is shorthand for rectangle_style none/border.");
            }

            bool clearsGradient = ContainsClear(cleared, "gradient");
            bool clearsEffect = ContainsClear(cleared, "effect_3d");

            string font = mutation.Font ?? BagVisualString(properties, "font");
            int? fontSize = mutation.FontSize ?? BagVisualInt(properties, "font_size");
            int? textStyle = mutation.TextStyle;
            if (!textStyle.HasValue && properties.TryGetValue("text_style", out bagProbe) && bagProbe != null)
            {
                int parsedStyle;
                string styleError;
                if (!VisualDesignStyling.TryParseTextStyle(bagProbe, out parsedStyle, out styleError))
                {
                    throw VisualValidationFailed(mutation, "text_style", styleError);
                }

                textStyle = parsedStyle;
            }

            int? textAlignCode = mutation.TextAlignCode;
            if (!textAlignCode.HasValue && properties.TryGetValue("text_align", out bagProbe) && bagProbe != null)
            {
                int parsedAlign;
                string alignError;
                if (!VisualDesignStyling.TryParseTextAlign(bagProbe, out parsedAlign, out alignError))
                {
                    throw VisualValidationFailed(mutation, "text_align", alignError);
                }

                textAlignCode = parsedAlign;
            }

            string displayFormat = mutation.DisplayFormat ?? BagVisualString(properties, "display_format");
            ButtonStyleSpec button = ResolveVisualButton(mutation);
            int? lineWidth = mutation.LineWidth ?? BagVisualInt(properties, "line_width");
            int? lineStyleCode = mutation.LineStyleCode ?? BagVisualEnumInt(properties, "line_style", VisualDesignStyling.TryParseLineStyle);
            int? rectangleStyleCode = mutation.RectangleStyleCode ?? BagVisualEnumInt(properties, "rectangle_style", VisualDesignStyling.TryParseRectangleStyle);
            bool? borderless = mutation.Borderless ?? BagVisualBool(properties, "borderless");
            if (!rectangleStyleCode.HasValue && borderless.HasValue)
            {
                rectangleStyleCode = borderless.Value ? 0 : 1;
            }

            bool? filled = mutation.Filled ?? BagVisualBool(properties, "filled");
            int? cornerRadius = mutation.CornerRadius ?? BagVisualInt(properties, "corner_radius");
            GradientStyleSpec gradient = clearsGradient ? null : ResolveVisualGradient(mutation);
            Effect3dSpec effect = clearsEffect ? null : ResolveVisualEffect(mutation);
            int? ellipseStyleCode = mutation.EllipseStyleCode ?? BagVisualEnumInt(properties, "ellipse_style", VisualDesignStyling.TryParseEllipseStyle);
            int? startAngle = mutation.StartAngle ?? BagVisualInt(properties, "start_angle");
            int? endAngle = mutation.EndAngle ?? BagVisualInt(properties, "end_angle");
            AlarmIndicatorStyleSpec alarmStyle = ResolveVisualAlarm(mutation);

            bool anyTypography = font != null || fontSize.HasValue || textStyle.HasValue
                || textAlignCode.HasValue || displayFormat != null;
            bool anyEllipse = ellipseStyleCode.HasValue || startAngle.HasValue || endAngle.HasValue;
            bool anyVisual = anyTypography || button != null || lineWidth.HasValue
                || lineStyleCode.HasValue || rectangleStyleCode.HasValue || borderless.HasValue
                || filled.HasValue || cornerRadius.HasValue || gradient != null
                || effect != null || anyEllipse || alarmStyle != null
                || clearsGradient || clearsEffect;
            if (!anyVisual)
            {
                return;
            }

            // Offline range re-validation for direct DTO/bag callers that
            // bypassed GraphicsMutationService (spike-locked bounds).
            if (font != null && string.IsNullOrWhiteSpace(font))
            {
                throw VisualValidationFailed(mutation, "font", "'font' must be a non-empty string.");
            }

            if (fontSize.HasValue && (fontSize.Value < 1 || fontSize.Value > 255))
            {
                throw VisualValidationFailed(mutation, "font_size", "'font_size' must be between 1 and 255.");
            }

            if (textStyle.HasValue && (textStyle.Value < 0 || textStyle.Value > 15))
            {
                throw VisualValidationFailed(mutation, "text_style", "'text_style' must be between 0 and 15.");
            }

            if (textAlignCode.HasValue && (textAlignCode.Value < 0 || textAlignCode.Value > 2))
            {
                throw VisualValidationFailed(mutation, "text_align", "'text_align' code must be between 0 and 2.");
            }

            if (lineWidth.HasValue && (lineWidth.Value < 1 || lineWidth.Value > 32))
            {
                throw VisualValidationFailed(mutation, "line_width", "'line_width' must be between 1 and 32 (0 fails live, ADR-0021 §2).");
            }

            if (lineStyleCode.HasValue && (lineStyleCode.Value < 0 || lineStyleCode.Value > 4))
            {
                throw VisualValidationFailed(mutation, "line_style", "'line_style' code must be between 0 and 4.");
            }

            if (rectangleStyleCode.HasValue && (rectangleStyleCode.Value < 0 || rectangleStyleCode.Value > 3))
            {
                throw VisualValidationFailed(mutation, "rectangle_style", "'rectangle_style' code must be between 0 and 3.");
            }

            if (cornerRadius.HasValue && (cornerRadius.Value < 0 || cornerRadius.Value > 32))
            {
                throw VisualValidationFailed(mutation, "corner_radius", "'corner_radius' must be between 0 and 32.");
            }

            if (ellipseStyleCode.HasValue && (ellipseStyleCode.Value < 0 || ellipseStyleCode.Value > 2))
            {
                throw VisualValidationFailed(mutation, "ellipse_style", "'ellipse_style' code must be between 0 and 2.");
            }

            if (startAngle.HasValue && (startAngle.Value < 0 || startAngle.Value > 360))
            {
                throw VisualValidationFailed(mutation, "start_angle", "'start_angle' must be between 0 and 360 (negative angles are stored verbatim by COM, ADR-0021 §3).");
            }

            if (endAngle.HasValue && (endAngle.Value < 0 || endAngle.Value > 360))
            {
                throw VisualValidationFailed(mutation, "end_angle", "'end_angle' must be between 0 and 360.");
            }

            int an = TargetAnimationNumber(mutation);
            string objectClass = SafeReadClassOnSta();

            if (anyTypography)
            {
                ThrowIfVisualClassGate(an, objectClass, "font/font_size/text_style/text_align/display_format",
                    GraphicsAnimationCompatibility.ClassText);
            }

            if (button != null)
            {
                ThrowIfVisualClassGate(an, objectClass, "button", GraphicsAnimationCompatibility.ClassButton);
            }

            if (rectangleStyleCode.HasValue || borderless.HasValue)
            {
                ThrowIfVisualClassGate(an, objectClass, "rectangle_style/borderless",
                    GraphicsAnimationCompatibility.ClassSquareV3);
            }

            if (cornerRadius.HasValue)
            {
                ThrowIfVisualClassGate(an, objectClass, "corner_radius",
                    GraphicsAnimationCompatibility.ClassSquareV3);
            }

            if (gradient != null || clearsGradient)
            {
                ThrowIfVisualClassGate(an, objectClass, "gradient",
                    GraphicsAnimationCompatibility.ClassSquareV3, GraphicsAnimationCompatibility.ClassCircleV2);
            }

            if (anyEllipse)
            {
                ThrowIfVisualClassGate(an, objectClass, "ellipse_style/start_angle/end_angle",
                    GraphicsAnimationCompatibility.ClassCircleV2);
            }

            // Typography (Text only, ADR-0021 §1).
            if (font != null)
            {
                VisualPropertyPutOnSta(MemberAttributeTextFont, font, "font", an, objectClass);
            }

            if (fontSize.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeTextFontSize, (short)fontSize.Value, "font_size", an, objectClass);
            }

            if (textStyle.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeTextStyle, (short)textStyle.Value, "text_style", an, objectClass);
            }

            if (textAlignCode.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeTextJustification, (short)textAlignCode.Value, "text_align", an, objectClass);
            }

            if (displayFormat != null)
            {
                VisualInvokeOnSta(MemberPropertiesDisplayValueTextPut, "display_format", an, objectClass,
                    (short)0, displayFormat);
            }

            // Styled button (Button only, ADR-0021 §5): direct RGB fills,
            // default 0 when omitted. Inspect never reads fills back.
            if (button != null)
            {
                VisualInvokeOnSta(MemberPropertiesButtonPutEx, "button", an, objectClass,
                    (short)button.TypeCode,
                    button.Text ?? string.Empty,
                    button.Font ?? string.Empty,
                    button.LibraryName ?? string.Empty,
                    button.SymbolName ?? string.Empty,
                    button.FillUpRgb,
                    button.FillDownRgb);
            }

            // Shape styling (ADR-0021 §§2–3).
            if (lineWidth.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeLineWidth, (short)lineWidth.Value, "line_width", an, objectClass);
            }

            if (lineStyleCode.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeLineStyle, (short)lineStyleCode.Value, "line_style", an, objectClass);
            }

            if (rectangleStyleCode.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeRectangleStyle, (short)rectangleStyleCode.Value, "rectangle_style", an, objectClass);
            }

            if (filled.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeSetFill, (short)(filled.Value ? 1 : 0), "filled", an, objectClass);
            }

            if (cornerRadius.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeCornerRadius, (short)cornerRadius.Value, "corner_radius", an, objectClass);
            }

            if (clearsGradient)
            {
                VisualPropertyPutOnSta(MemberAttributeGradientMode, (short)0, "gradient", an, objectClass);
            }
            else if (gradient != null)
            {
                VisualPropertyPutOnSta(MemberAttributeGradientMode, (short)gradient.ModeCode, "gradient", an, objectClass);
                if (gradient.Color != null)
                {
                    VisualPropertyPutOnSta(MemberAttributeGradientOnColour, gradient.OnRgb, "gradient", an, objectClass);
                    VisualPropertyPutOnSta(MemberAttributeGradientOffColour, gradient.OffRgb, "gradient", an, objectClass);
                }
                else if (gradient.OffColor != null)
                {
                    VisualPropertyPutOnSta(MemberAttributeGradientOffColour, gradient.OffColor.OnRgb, "gradient", an, objectClass);
                }
            }

            if (clearsEffect)
            {
                VisualPropertyPutOnSta(MemberAttribute3dEffects, (short)0, "effect_3d", an, objectClass);
            }
            else if (effect != null)
            {
                VisualPropertyPutOnSta(MemberAttribute3dEffects, (short)effect.StyleCode, "effect_3d", an, objectClass);
                if (effect.Depth.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAttribute3dEffectDepth, (short)effect.Depth.Value, "effect_3d", an, objectClass);
                }

                if (effect.ShadowColor != null)
                {
                    VisualPropertyPutOnSta(MemberAttributeShadowOnColourEx, effect.ShadowColor.OnRgb, "effect_3d", an, objectClass);
                    VisualPropertyPutOnSta(MemberAttributeShadowOffColourEx, effect.ShadowColor.OffRgb, "effect_3d", an, objectClass);
                }

                if (effect.HighlightColor != null)
                {
                    VisualPropertyPutOnSta(MemberAttributeHiLightOnColourEx, effect.HighlightColor.OnRgb, "effect_3d", an, objectClass);
                    VisualPropertyPutOnSta(MemberAttributeHiLightOffColourEx, effect.HighlightColor.OffRgb, "effect_3d", an, objectClass);
                }

                if (effect.LowlightColor != null)
                {
                    VisualPropertyPutOnSta(MemberAttributeLoLightOnColourEx, effect.LowlightColor.OnRgb, "effect_3d", an, objectClass);
                    VisualPropertyPutOnSta(MemberAttributeLoLightOffColourEx, effect.LowlightColor.OffRgb, "effect_3d", an, objectClass);
                }
            }

            if (ellipseStyleCode.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeEllipseStyle, (short)ellipseStyleCode.Value, "ellipse_style", an, objectClass);
            }

            if (startAngle.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeStartAngle, (short)startAngle.Value, "start_angle", an, objectClass);
            }

            if (endAngle.HasValue)
            {
                VisualPropertyPutOnSta(MemberAttributeEndAngle, (short)endAngle.Value, "end_angle", an, objectClass);
            }

            // Full alarm-indicator styling (ADR-0021 §4): US-spelled
            // AlarmIndicatorSetFrameColor (I4 direct RGB) plus the other
            // Set* property-puts. Legacy alarm_indicator/_enabled lanes
            // above stay untouched and backwards-compatible.
            if (alarmStyle != null)
            {
                if (alarmStyle.FrameColor != null)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetFrameColor, alarmStyle.FrameColor.OnRgb, "alarm_indicator_style", an, objectClass);
                }

                if (alarmStyle.BorderWidth.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetBorderWidth, (short)alarmStyle.BorderWidth.Value, "alarm_indicator_style", an, objectClass);
                }

                if (alarmStyle.BorderPadding.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetBorderPadding, (short)alarmStyle.BorderPadding.Value, "alarm_indicator_style", an, objectClass);
                }

                if (alarmStyle.BorderIsInside.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetBorderIsInside, alarmStyle.BorderIsInside.Value, "alarm_indicator_style", an, objectClass);
                }

                if (alarmStyle.FlagEnabled.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetFlagEnabled, alarmStyle.FlagEnabled.Value, "alarm_indicator_style", an, objectClass);
                }

                if (alarmStyle.FlagLocation.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetFlagLocation, (short)alarmStyle.FlagLocation.Value, "alarm_indicator_style", an, objectClass);
                }

                if (alarmStyle.EquipHierarchy.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetEquipHierarchy, (short)alarmStyle.EquipHierarchy.Value, "alarm_indicator_style", an, objectClass);
                }

                if (alarmStyle.Include.HasValue)
                {
                    VisualPropertyPutOnSta(MemberAlarmIndicatorSetInclude, alarmStyle.Include.Value, "alarm_indicator_style", an, objectClass);
                }
            }
        }

        private delegate bool VisualEnumTryParse(object value, out int code, out string error);

        private int? BagVisualEnumInt(IReadOnlyDictionary<string, object> properties, string key, VisualEnumTryParse parser)
        {
            object value;
            if (properties == null || !properties.TryGetValue(key, out value) || value == null) return null;
            int code;
            string error;
            if (!parser(value, out code, out error))
            {
                // mutation context is only used for AN/details; a null
                // mutation-safe failure is built by the caller wrappers.
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Visual property '" + key + "' failed validation: " + error,
                    new Dictionary<string, object>
                    {
                        { "property", key },
                        { "reason", "invalid_visual_property" }
                    });
            }

            return code;
        }

        private string BagVisualString(IReadOnlyDictionary<string, object> properties, string key)
        {
            object value;
            if (properties == null || !properties.TryGetValue(key, out value) || value == null) return null;
            string text = value as string;
            if (text == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Visual property '" + key + "' must be a string.",
                    new Dictionary<string, object>
                    {
                        { "property", key },
                        { "reason", "invalid_visual_property" }
                    });
            }

            return text;
        }

        private int? BagVisualInt(IReadOnlyDictionary<string, object> properties, string key)
        {
            object value;
            if (properties == null || !properties.TryGetValue(key, out value) || value == null) return null;
            int parsed;
            if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Visual property '" + key + "' must be an integer.",
                    new Dictionary<string, object>
                    {
                        { "property", key },
                        { "reason", "invalid_visual_property" }
                    });
            }

            return parsed;
        }

        private bool? BagVisualBool(IReadOnlyDictionary<string, object> properties, string key)
        {
            object value;
            if (properties == null || !properties.TryGetValue(key, out value) || value == null) return null;
            bool parsed;
            if (!VisualDesignStyling.TryParseBool(value, out parsed))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Visual property '" + key + "' must be a boolean.",
                    new Dictionary<string, object>
                    {
                        { "property", key },
                        { "reason", "invalid_visual_property" }
                    });
            }

            return parsed;
        }

        private GradientStyleSpec ResolveVisualGradient(GraphicsPageMutation mutation)
        {
            if (mutation.Gradient != null)
            {
                GradientStyleSpec validated;
                string error;
                if (!VisualDesignStyling.ValidateGradient(mutation.Gradient, out validated, out error))
                {
                    throw VisualValidationFailed(mutation, "gradient", error);
                }

                return validated;
            }

            return ResolveBagAnimation(mutation, "gradient", delegate(object bag)
            {
                GradientStyleSpec dto;
                string error;
                if (!VisualDesignStyling.TryParseGradient(bag, out dto, out error))
                {
                    throw VisualValidationFailed(mutation, "gradient", error);
                }

                return dto;
            });
        }

        private Effect3dSpec ResolveVisualEffect(GraphicsPageMutation mutation)
        {
            if (mutation.Effect3d != null)
            {
                Effect3dSpec validated;
                string error;
                if (!VisualDesignStyling.ValidateEffect3d(mutation.Effect3d, out validated, out error))
                {
                    throw VisualValidationFailed(mutation, "effect_3d", error);
                }

                return validated;
            }

            return ResolveBagAnimation(mutation, "effect_3d", delegate(object bag)
            {
                Effect3dSpec dto;
                string error;
                if (!VisualDesignStyling.TryParseEffect3d(bag, out dto, out error))
                {
                    throw VisualValidationFailed(mutation, "effect_3d", error);
                }

                return dto;
            });
        }

        private ButtonStyleSpec ResolveVisualButton(GraphicsPageMutation mutation)
        {
            if (mutation.Button != null)
            {
                ButtonStyleSpec validated;
                string error;
                if (!VisualDesignStyling.ValidateButton(mutation.Button, out validated, out error))
                {
                    throw VisualValidationFailed(mutation, "button", error);
                }

                return validated;
            }

            return ResolveBagAnimation(mutation, "button", delegate(object bag)
            {
                ButtonStyleSpec dto;
                string error;
                if (!VisualDesignStyling.TryParseButton(bag, out dto, out error))
                {
                    throw VisualValidationFailed(mutation, "button", error);
                }

                return dto;
            });
        }

        private AlarmIndicatorStyleSpec ResolveVisualAlarm(GraphicsPageMutation mutation)
        {
            if (mutation.AlarmIndicatorStyle != null)
            {
                AlarmIndicatorStyleSpec validated;
                string error;
                if (!VisualDesignStyling.ValidateAlarmIndicatorStyle(mutation.AlarmIndicatorStyle, out validated, out error))
                {
                    throw VisualValidationFailed(mutation, "alarm_indicator_style", error);
                }

                return validated;
            }

            return ResolveBagAnimation(mutation, "alarm_indicator_style", delegate(object bag)
            {
                AlarmIndicatorStyleSpec dto;
                string error;
                if (!VisualDesignStyling.TryParseAlarmIndicatorStyle(bag, out dto, out error))
                {
                    throw VisualValidationFailed(mutation, "alarm_indicator_style", error);
                }

                return dto;
            });
        }

        private static ToolException VisualValidationFailed(GraphicsPageMutation mutation, string property, string message)
        {
            int an = mutation != null ? TargetAnimationNumber(mutation) : 0;
            var details = new Dictionary<string, object>
            {
                { "property", property },
                { "an", an },
                { "animation_number", an },
                { "reason", "invalid_visual_property" }
            };
            return new ToolException(
                ToolErrorCode.ValidationFailed,
                "Visual property '" + property + "' failed validation: " + message,
                details);
        }

        private static ToolException VisualComValidationFailed(
            string member, string property, int an, string objectClass, ComInvocationException ex)
        {
            var details = new Dictionary<string, object>
            {
                { "property", property },
                { "member", member },
                { "an", an },
                { "animation_number", an },
                { "object_class", objectClass },
                { "hresult", "0x" + ex.HResultCode.ToString("X8") },
                { "reason", "visual_property_rejected" }
            };
            return new ToolException(
                ToolErrorCode.ValidationFailed,
                "Object AN " + an + " (class '" + (objectClass ?? "unknown")
                + "') rejected visual property '" + property + "' ('" + member
                + "' failed with HRESULT 0x" + ex.HResultCode.ToString("X8")
                + "); the batch was rolled back. Server reported: " + (ex.Description ?? ex.Message),
                details);
        }

        private static void ThrowIfVisualClassGate(int an, string objectClass, string property, params string[] allowed)
        {
            string error = VisualDesignStyling.ClassGateError(an, objectClass, property, allowed);
            if (error == null) return;
            var details = new Dictionary<string, object>
            {
                { "property", property },
                { "an", an },
                { "animation_number", an },
                { "object_class", objectClass != null ? objectClass.Trim() : null },
                { "reason", "incompatible_visual_property_class" }
            };
            throw new ToolException(ToolErrorCode.ValidationFailed, error, details);
        }

        private void VisualPropertyPutOnSta(string member, object value, string property, int an, string objectClass)
        {
            try
            {
                PropertyPutOnSta(member, value);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                throw VisualComValidationFailed(member, property, an, objectClass, ex);
            }
        }

        private void VisualInvokeOnSta(string member, string property, int an, string objectClass, params object[] args)
        {
            try
            {
                InvokeOnSta(member, args);
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                throw VisualComValidationFailed(member, property, an, objectClass, ex);
            }
        }

        // ------------------------------------------------------------------
        // Ticket #46 animation writes/clears (ADR-0020 §1/§3/§4/§5)
        // ------------------------------------------------------------------

        private static bool IsCleared(GraphicsPageMutation mutation, string animationKey)
        {
            if (mutation == null || mutation.ClearedProperties == null) return false;
            foreach (string key in mutation.ClearedProperties)
            {
                if (string.Equals(key, animationKey, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static int TargetAnimationNumber(GraphicsPageMutation mutation)
        {
            if (mutation.AnimationNumber.HasValue) return mutation.AnimationNumber.Value;
            return BagInt(mutation.Properties, "an", 0);
        }

        private static ToolException AnimationValidationFailed(string animationKey, string message)
        {
            return new ToolException(
                ToolErrorCode.ValidationFailed,
                "Animation '" + animationKey + "' failed validation: " + message,
                new Dictionary<string, object>
                {
                    { "property", animationKey },
                    { "animation", animationKey },
                    { "reason", "invalid_animation" }
                });
        }

        private static T ResolveBagAnimation<T>(GraphicsPageMutation mutation, string key, Func<object, T> parse)
        {
            IReadOnlyDictionary<string, object> properties =
                mutation.Properties ?? new Dictionary<string, object>();
            object bagValue;
            if (!properties.TryGetValue(key, out bagValue) || bagValue == null) return default(T);
            if (bagValue is T) return (T)bagValue;
            return parse(bagValue);
        }

        private FillColorAnimationProperties ResolveFillColorAnimation(GraphicsPageMutation mutation)
        {
            if (mutation.FillColorAnimation != null) return mutation.FillColorAnimation;
            return ResolveBagAnimation(mutation, "fill_color_animation", delegate(object bag)
            {
                FillColorAnimationProperties dto; string error;
                if (!FillAndDisplayAnimationParser.TryParseFillColorAnimation(bag, out dto, out error))
                {
                    throw AnimationValidationFailed("fill_color_animation", error);
                }

                return dto;
            });
        }

        private FillLevelProperties ResolveFillLevel(GraphicsPageMutation mutation)
        {
            if (mutation.FillLevel != null) return mutation.FillLevel;
            return ResolveBagAnimation(mutation, "fill_level", delegate(object bag)
            {
                FillLevelProperties dto; string error;
                if (!FillAndDisplayAnimationParser.TryParseFillLevel(bag, out dto, out error))
                {
                    throw AnimationValidationFailed("fill_level", error);
                }

                return dto;
            });
        }

        private DisplayStatesProperties ResolveDisplayStates(GraphicsPageMutation mutation)
        {
            if (mutation.DisplayStates != null) return mutation.DisplayStates;
            return ResolveBagAnimation(mutation, "display_states", delegate(object bag)
            {
                DisplayStatesProperties dto; string error;
                if (!FillAndDisplayAnimationParser.TryParseDisplayStates(bag, out dto, out error))
                {
                    throw AnimationValidationFailed("display_states", error);
                }

                return dto;
            });
        }

        private void ApplyAnimationClearsOnSta(GraphicsPageMutation mutation)
        {
            bool clearsFillColor = IsCleared(mutation, GraphicsAnimationCompatibility.CategoryFillColorAnimation);
            bool clearsFillLevel = IsCleared(mutation, GraphicsAnimationCompatibility.CategoryFillLevel);
            bool clearsDisplayStates = IsCleared(mutation, GraphicsAnimationCompatibility.CategoryDisplayStates);
            if (!clearsFillColor && !clearsFillLevel && !clearsDisplayStates)
            {
                return;
            }

            int an = TargetAnimationNumber(mutation);
            string objectClass = SafeReadClassOnSta();

            if (clearsFillColor)
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(
                    an, objectClass, GraphicsAnimationCompatibility.CategoryFillColorAnimation);
                // ADR-0020 §5 locked clear sequence.
                InvokeOnSta(
                    MemberPropertiesFillColourPut,
                    (short)0, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
                    false, 0.0, 0.0);
            }

            if (clearsFillLevel)
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(
                    an, objectClass, GraphicsAnimationCompatibility.CategoryFillLevel);
                InvokeOnSta(
                    MemberPropertiesFillLevelPutEx,
                    string.Empty, false, 0.0, 0.0, (short)0, (short)0, (short)0, 0, 0);
            }

            if (clearsDisplayStates)
            {
                GraphicsAnimationCompatibility.ThrowIfIncompatible(
                    an, objectClass, GraphicsAnimationCompatibility.CategoryDisplayStates);
                ClearDisplayStatesOnSta();
            }
        }

        private void ClearDisplayStatesOnSta()
        {
            // ADR-0020 §5: empty every used text slot first (slot 0 always,
            // plus any non-empty slot probed via TextGet; a probe failure
            // on an unused/out-of-mode slot is simply "empty"), THEN the
            // all-empty DisplayValuePut(3, ...) that clears stale slot 0.
            var slotsToEmpty = new List<int> { 0 };
            for (int idx = 0; idx <= 31; idx++)
            {
                string text = null;
                try
                {
                    ComInvocationResult result = InvokeOnSta(
                        MemberPropertiesDisplayValueTextGet, (short)idx, ComOut.Str());
                    if (result != null) text = ToStringOrNull(result.Out(1));
                }
                catch (ComInvocationException ex)
                {
                    if (IsRpcSessionLoss(ex)) throw;
                    continue;
                }

                if (!string.IsNullOrEmpty(text) && !slotsToEmpty.Contains(idx))
                {
                    slotsToEmpty.Add(idx);
                }
            }

            slotsToEmpty.Sort();
            foreach (int idx in slotsToEmpty)
            {
                InvokeOnSta(MemberPropertiesDisplayValueTextPut, (short)idx, string.Empty);
            }

            InvokeOnSta(
                MemberPropertiesDisplayValuePut,
                (short)3, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        private void ApplyFillColorAnimationOnSta(GraphicsPageMutation mutation)
        {
            FillColorAnimationProperties dto = ResolveFillColorAnimation(mutation);
            if (dto == null) return;

            int an = TargetAnimationNumber(mutation);
            string objectClass = SafeReadClassOnSta();
            GraphicsAnimationCompatibility.ThrowIfIncompatible(
                an, objectClass, GraphicsAnimationCompatibility.CategoryFillColorAnimation);

            FillColorAnimationProperties validated; string error;
            if (!FillAndDisplayAnimationParser.ValidateFillColorAnimation(dto, out validated, out error))
            {
                throw AnimationValidationFailed("fill_color_animation", error);
            }

            string[] padded = FillAndDisplayAnimationParser.PadExpressions(validated.Expressions);
            InvokeOnSta(
                MemberPropertiesFillColourPut,
                (short)validated.ModeCode,
                padded[0], padded[1], padded[2], padded[3], padded[4],
                validated.RangeEnabled, (double)validated.RangeMin, (double)validated.RangeMax);

            if (validated.States != null)
            {
                foreach (FillColorAnimationState state in validated.States)
                {
                    if (state == null || state.Color == null) continue;
                    if (state.Color.IsPalette)
                    {
                        InvokeOnSta(
                            MemberPropertiesFillColourColourPut,
                            (short)state.Index, (short)state.Color.PaletteIndex.Value,
                            (short)state.Limit, (short)state.OperatorCode);
                    }
                    else
                    {
                        InvokeOnSta(
                            MemberPropertiesFillColourColourPutEx,
                            (short)state.Index, state.Color.OnRgb, state.Color.OffRgb,
                            (short)state.Limit, (short)state.OperatorCode);
                    }
                }
            }

            // Fresh fillable shapes (SquareV3/CircleV2/Pipe/closed PolyLineV2)
            // are unfilled by default (ADR-0020 §2 / ADR-0021 §6): the dynamic
            // fill only renders once AttributeSetFill is on.
            if (IsAutoFillableShapeClassOnSta(objectClass))
            {
                PropertyPutOnSta(MemberAttributeSetFill, true);
            }
        }

        private void ApplyFillLevelOnSta(GraphicsPageMutation mutation)
        {
            FillLevelProperties dto = ResolveFillLevel(mutation);
            if (dto == null) return;

            int an = TargetAnimationNumber(mutation);
            string objectClass = SafeReadClassOnSta();
            GraphicsAnimationCompatibility.ThrowIfIncompatible(
                an, objectClass, GraphicsAnimationCompatibility.CategoryFillLevel);

            FillLevelProperties validated; string error;
            if (!FillAndDisplayAnimationParser.ValidateFillLevel(dto, out validated, out error))
            {
                throw AnimationValidationFailed("fill_level", error);
            }

            if (validated.BackgroundColor != null && validated.BackgroundColor.IsPalette)
            {
                InvokeOnSta(
                    MemberPropertiesFillLevelPut,
                    validated.Expression ?? string.Empty,
                    validated.RangeEnabled, (double)validated.RangeMin, (double)validated.RangeMax,
                    (short)validated.OffsetMin, (short)validated.OffsetMax,
                    (short)validated.DirectionCode, (short)validated.BackgroundColor.PaletteIndex.Value);
            }
            else
            {
                int backOn = validated.BackgroundColor != null
                    ? validated.BackgroundColor.OnRgb
                    : unchecked((int)0xFF000000);
                int backOff = validated.BackgroundColor != null
                    ? validated.BackgroundColor.OffRgb
                    : unchecked((int)0xFF000000);
                InvokeOnSta(
                    MemberPropertiesFillLevelPutEx,
                    validated.Expression ?? string.Empty,
                    validated.RangeEnabled, (double)validated.RangeMin, (double)validated.RangeMax,
                    (short)validated.OffsetMin, (short)validated.OffsetMax,
                    (short)validated.DirectionCode, backOn, backOff);
            }

            // Fresh fillable shapes (SquareV3/CircleV2/Pipe/closed PolyLineV2)
            // are unfilled by default: enable AttributeSetFill so fill_level
            // renders visibly even when the caller did not pass filled:true.
            if (IsAutoFillableShapeClassOnSta(objectClass))
            {
                PropertyPutOnSta(MemberAttributeSetFill, true);
            }
        }

        private void ApplyDisplayStatesOnSta(GraphicsPageMutation mutation)
        {
            DisplayStatesProperties dto = ResolveDisplayStates(mutation);
            if (dto == null) return;

            int an = TargetAnimationNumber(mutation);
            string objectClass = SafeReadClassOnSta();
            GraphicsAnimationCompatibility.ThrowIfIncompatible(
                an, objectClass, GraphicsAnimationCompatibility.CategoryDisplayStates);

            DisplayStatesProperties validated; string error;
            if (!FillAndDisplayAnimationParser.ValidateDisplayStates(dto, out validated, out error))
            {
                throw AnimationValidationFailed("display_states", error);
            }

            string[] padded = FillAndDisplayAnimationParser.PadExpressions(validated.Expressions);
            InvokeOnSta(
                MemberPropertiesDisplayValuePut,
                (short)validated.ModeCode,
                padded[0], padded[1], padded[2], padded[3], padded[4]);

            if (validated.States != null)
            {
                foreach (DisplayStateEntry state in validated.States)
                {
                    if (state == null) continue;
                    InvokeOnSta(
                        MemberPropertiesDisplayValueTextPut,
                        (short)state.Index, state.Text ?? string.Empty);
                }
            }
        }

        /// <summary>
        /// Structured read-back colour: Ex pair decodes first, legacy
        /// palette is the fallback; sentinels (-1 palette / 0xFF000000
        /// unassigned) yield null rather than a bogus colour.
        /// </summary>
        private static GraphicsColorValue StructuredColor(int? onColourEx, int? offColourEx, int? legacyPalette)
        {
            GraphicsColorValue decoded = GraphicsColorValue.DecodeOnOff(onColourEx, offColourEx);
            if (decoded != null && onColourEx.HasValue && onColourEx.Value != GraphicsColorValue.UnassignedRgb)
            {
                return decoded;
            }

            return legacyPalette.HasValue
                ? GraphicsColorValue.FromPaletteOrNull(legacyPalette.Value)
                : null;
        }

        private short DisplayTypeFromBag(
            IReadOnlyDictionary<string, object> properties,
            string explicitDisplayFormat = null)
        {
            object explicitType;
            if (properties.TryGetValue("display_value_type", out explicitType) && explicitType != null)
            {
                string kind = Convert.ToString(explicitType, CultureInfo.InvariantCulture);
                switch ((kind ?? string.Empty).Trim().ToLowerInvariant())
                {
                    case "on_off": return 0;
                    case "multistate": return 1;
                    case "array": return 2;
                    case "numeric": return 3;
                    case "string": return 4;
                    default: break;
                }
            }

            // Ticket #55 live evidence: a display_format is only coherent
            // under the Numeric type (3) — ADR-0021 §1 slot 0 holds the
            // format string under numeric type, and inspect reads it back
            // gated on type 3. Text-class number displays (e.g. a
            // number_display KPI with display_value + display_format and
            // no explicit type) previously took the String branch below,
            // so the format round-tripped as null. An explicit
            // display_value_type above still wins.
            object formatValue;
            if (!string.IsNullOrEmpty(explicitDisplayFormat)
                || (properties.TryGetValue("display_format", out formatValue) && formatValue != null))
            {
                return 3;
            }

            // ADR 0008 heuristic: Text objects take String (4); every
            // other selected class takes Numeric (3). Live fidelity of
            // the class probe is deferred to hardening.
            return string.Equals(ReadClassOnSta(), "Text", StringComparison.OrdinalIgnoreCase) ? (short)4 : (short)3;
        }

        private int ReadAnimationNumberOnSta()
        {
            return Convert.ToInt32(InvokeOnSta(MemberAttributeAN).ReturnValue);
        }

        private string ReadClassOnSta()
        {
            return InvokeOnSta(MemberAttributeClass).ReturnValue as string;
        }

        private string SafeReadClassOnSta()
        {
            try
            {
                return ReadClassOnSta();
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
                return null;
            }
        }

        private void PropertyPutOnSta(string member, object value)
        {
            _invoker.InvokePropertyPut(_application, member, value);
        }

        private static int BagInt(IReadOnlyDictionary<string, object> properties, string key, int fallback)
        {
            object value;
            return properties != null && properties.TryGetValue(key, out value) && value != null
                ? Convert.ToInt32(value, CultureInfo.InvariantCulture)
                : fallback;
        }

        /// <summary>
        /// Capture a visual preview of the <b>Graphics Page</b>
        /// (ticket #16; member evidence from the <c>CtDraw32.TLB</c> dump
        /// + Extensibility help, 2026-12-11): modal fail-fast, then on
        /// the STA queue: same-**Project** attach verification, open/
        /// activate the page (view change only — nothing is mutated or
        /// saved), then the evidenced lanes in order:
        /// (1) <c>PageGetThumbnail(bstrProject BSTR, bstrFile BSTR)</c>
        /// returning a SAFEARRAY of encoded image bytes (read by the
        /// invoker's SAFEARRAY path);
        /// (2) <c>PageThumbnailToClipboard(nSize I2)</c> — "creates a
        /// thumbnail image of the current page and copies it to the
        /// clipboard", size in pixels (help) — followed by a clipboard
        /// DIB read re-wrapped as BMP.
        /// Each lane's bytes are decode-validated (non-empty,
        /// System.Drawing-decodable, positive dimensions, not blank)
        /// before acceptance; a lane that throws, is empty/corrupt, or
        /// is blank falls through to the next. When no lane yields an
        /// image the call fails <c>preview_failed</c> with per-lane
        /// failure details.
        ///
        /// Lane (3) from the spec — the cropped full-resolution
        /// fallback — has <b>no evidenced member</b> and is deliberately
        /// not invented: the TLB/help surface offers no
        /// copy-page-as-image/metafile or print-to-clipboard member
        /// (<c>ClipboardCopy</c> copies the selected objects,
        /// <c>ConvertToBitmap</c> converts the active object,
        /// <c>PagePrint</c> prints to a printer/dialog). That gap is
        /// recorded for the hardening ticket; until a member is proven,
        /// lane (3) simply does not exist and <c>preview_failed</c>
        /// covers its absence.
        ///
        /// Ticket #25 (<c>mode:"full"</c>, ADR 0015 Lane A) prepends a
        /// Win32 lane before lanes (1)–(2): after attach/open, the
        /// injected full-window capture delegate (production:
        /// <see cref="BuilderWindowCapture"/> — restore-first
        /// <c>PrintWindow(PW_RENDERFULLCONTENT)</c> on the bound
        /// Builder's <c>ctDraw</c> main window, whole client area at
        /// actual client-rect size, saved as PNG) must yield a
        /// decode-validated PNG (<c>capture_source=full_window</c>). ANY
        /// full-lane failure — delegate throws or returns null (no
        /// window, stays iconic, 0-size, <c>PrintWindow</c> false), or
        /// the bytes are empty/corrupt/blank — silently falls through
        /// to lanes (1)–(2) in their exact V1 order; the call never
        /// errors solely because the full lane failed. Thumbnail mode
        /// never invokes the delegate. Unknown modes fail
        /// <c>validation_failed</c> before the modal check/STA work.
        ///
        /// Ticket #60 (ADR-0022 Probe 1, <c>mode:"full"</c> only):
        /// Lane 1 is now the uncropped <c>clipboard_full</c> lane —
        /// <c>PageThumbnailToClipboard(page_width)</c> clamped to
        /// [512, 4096] (1920 default when <c>PageAppearanceGetEx</c> is
        /// unreadable), clipboard poll/retry, BMP→PNG re-encode — then
        /// Lane 2 <c>full_window</c>, Lane 3 <c>com_thumbnail</c>,
        /// Lane 4 <c>clipboard_thumbnail</c>(512). Every full-mode
        /// capture carries <c>PageWidth</c>/<c>PageHeight</c>/<c>Cropped</c>
        /// when page dimensions were readable; RPC session loss on any
        /// COM lane rethrows. Thumbnail mode is unchanged.
        /// </summary>
        public PreviewCapture CapturePreview(string projectName, string pageName, string mode)
        {
            RequireProjectName(projectName);
            RequirePageName(pageName);
            bool fullMode = PreviewModes.Normalize(mode) == PreviewModes.Full;
            ThrowIfModalDialog();

            return RunSta<PreviewCapture>("CapturePreview", _previewTimeout, delegate
            {
                EnsureAttachedOnSta(projectName);
                EnsurePageOpenOnSta(projectName, pageName);

                var laneAttempts = new List<string>();
                var laneFailures = new List<string>();

                int? pageWidth = null;
                int? pageHeight = null;

                if (fullMode)
                {
                    // Ticket #60 (ADR-0022 Probe 1): page canvas size from
                    // PageAppearanceGetEx drives the uncropped lane and the
                    // cropped metadata. Non-RPC failure leaves the dims
                    // null (1920 default request); RPC session loss
                    // rethrows so RunSta resets the dead RCW.
                    TryReadPageDimensionsOnSta(out pageWidth, out pageHeight);
                    int targetSize = (pageWidth.HasValue && pageHeight.HasValue)
                        ? Math.Max(pageWidth.Value, pageHeight.Value)
                        : (pageWidth ?? pageHeight ?? 1920);
                    short clipboardFullSize = (short)Math.Min(Math.Max(targetSize, 512), 4096);

                    // Lane 1 (mode:"full" only, ticket #60): uncropped
                    // full-canvas PageThumbnailToClipboard(page_width).
                    // The clipboard read polls/retries (Probe 1 proved
                    // nSize=1024 can return NULL immediately, settling
                    // after ~500 ms). A BMP at full resolution is
                    // re-encoded to PNG so the MCP image block is not an
                    // ~8 MB raw BMP. Any non-RPC failure falls through.
                    laneAttempts.Add(PreviewCaptureSources.ClipboardFull);
                    try
                    {
                        InvokeOnSta(MemberPageThumbnailToClipboard, clipboardFullSize);
                        byte[] clipboardBytes = ReadClipboardWithRetry();
                        PreviewCapture capture = TryDecodePreview(clipboardBytes, PreviewCaptureSources.ClipboardFull, laneFailures);
                        if (capture != null)
                        {
                            TryReEncodeBmpAsPng(capture);
                            ApplyPageMetadata(capture, pageWidth, pageHeight);
                            return capture;
                        }
                    }
                    catch (ComInvocationException ex)
                    {
                        if (IsRpcSessionLoss(ex)) throw;
                        laneFailures.Add(PreviewCaptureSources.ClipboardFull + ": " + ex.Message);
                    }
                    catch (Exception ex)
                    {
                        laneFailures.Add(PreviewCaptureSources.ClipboardFull + ": " + ex.Message);
                    }

                    // Ticket #61 live evidence: a silent lane-1 fall-through
                    // hid why clipboard_full failed (full_window won). Log
                    // accumulated lane failures before falling through so
                    // the next failure is diagnosable from the server log.
                    if (laneFailures.Count > 0)
                    {
                        LogWarning(
                            "Preview clipboard_full lane failed for Project '" + projectName
                            + "' Page '" + pageName + "': " + string.Join(" ;; ", laneFailures.ToArray())
                            + " (falling through to full_window).");
                    }

                    // Lane 2 (mode:"full" only, ticket #25): restore-first
                    // whole-client-area PrintWindow capture. Any failure —
                    // thrown, null, empty/corrupt/blank — falls through to
                    // the thumbnail lanes below, never an error by itself.
                    laneAttempts.Add(PreviewCaptureSources.FullWindow);
                    try
                    {
                        _fullWindowCaptureProjectName = projectName;
                        _fullWindowCapturePageName = pageName;
                        byte[] fullBytes = _fullWindowCapture();
                        PreviewCapture capture = TryDecodePreview(fullBytes, PreviewCaptureSources.FullWindow, laneFailures);
                        if (capture != null)
                        {
                            ApplyPageMetadata(capture, pageWidth, pageHeight);
                            return capture;
                        }
                    }
                    catch (Exception ex)
                    {
                        laneFailures.Add(PreviewCaptureSources.FullWindow + ": " + ex.Message);
                    }
                }

                // Lane 3 in full mode (Lane 1 in thumbnail mode, unchanged):
                // COM thumbnail SAFEARRAY.
                laneAttempts.Add(PreviewCaptureSources.ComThumbnail);
                try
                {
                    byte[] thumbnail = InvokeOnSta(MemberPageGetThumbnail, projectName, pageName).ReturnValue as byte[];
                    PreviewCapture capture = TryDecodePreview(thumbnail, PreviewCaptureSources.ComThumbnail, laneFailures);
                    if (capture != null)
                    {
                        if (fullMode)
                        {
                            ApplyPageMetadata(capture, pageWidth, pageHeight);
                        }

                        return capture;
                    }
                }
                catch (ComInvocationException ex)
                {
                    if (fullMode && IsRpcSessionLoss(ex)) throw;
                    laneFailures.Add(PreviewCaptureSources.ComThumbnail + ": " + ex.Message);
                }

                // Lane 4 in full mode (Lane 2 in thumbnail mode): clipboard
                // thumbnail of the now-current page. In full mode the
                // clipboard read uses the same poll/retry helper as Lane 1.
                laneAttempts.Add(PreviewCaptureSources.ClipboardThumbnail);
                try
                {
                    InvokeOnSta(MemberPageThumbnailToClipboard, ClipboardThumbnailSizePixels);
                    byte[] clipboardBytes = fullMode ? ReadClipboardWithRetry() : _clipboardReader();
                    PreviewCapture capture = TryDecodePreview(clipboardBytes, PreviewCaptureSources.ClipboardThumbnail, laneFailures);
                    if (capture != null)
                    {
                        if (fullMode)
                        {
                            ApplyPageMetadata(capture, pageWidth, pageHeight);
                        }

                        return capture;
                    }
                }
                catch (ComInvocationException ex)
                {
                    if (fullMode && IsRpcSessionLoss(ex)) throw;
                    laneFailures.Add(PreviewCaptureSources.ClipboardThumbnail + ": " + ex.Message);
                }
                catch (Exception ex)
                {
                    // Any clipboard-lane failure (COM or the local
                    // clipboard reader — e.g. ExternalException /
                    // InvalidOperationException) falls through cleanly
                    // to preview_failed, consistent with the full lanes.
                    laneFailures.Add(PreviewCaptureSources.ClipboardThumbnail + ": " + ex.Message);
                }

                // No further lanes (ticket #60 clipboard_full supersedes
                // the old unevidenced cropped-fallback note).
                var details = new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "page_name", pageName },
                    { "reason", "preview_failed" },
                    { "lanes_attempted", laneAttempts.Cast<object>().ToList() },
                    { "lane_failures", laneFailures.Cast<object>().ToList() }
                };
                string laneSummary = fullMode
                    ? "clipboard-full, full-window, COM thumbnail, and clipboard thumbnail lanes all failed"
                    : "COM thumbnail and clipboard thumbnail lanes both failed; no full-resolution capture member is evidenced in the Builder COM surface";
                throw new ToolException(
                    ToolErrorCode.PreviewFailed,
                    "Graphics Builder returned no usable preview image for Graphics Page '" + pageName
                    + "' in Project '" + projectName + "' (" + laneSummary + ").",
                    details);
            });
        }

        /// <summary>
        /// Decode-validates one lane's bytes and builds the capture
        /// DTO, or records why they were rejected and returns null
        /// (empty, undecodable, unknown format, non-positive size, or
        /// blank — a single sampled colour). The original bytes are
        /// returned verbatim (never re-encoded) so the MCP image block
        /// carries exactly what the lane produced.
        /// </summary>
        internal static PreviewCapture TryDecodePreview(byte[] bytes, string captureSource, List<string> laneFailures)
        {
            string prefix = (captureSource ?? "unknown") + ": ";
            if (bytes == null || bytes.Length == 0)
            {
                if (laneFailures != null) laneFailures.Add(prefix + "empty bytes.");
                return null;
            }

            try
            {
                using (var stream = new MemoryStream(bytes))
                using (Image image = Image.FromStream(stream))
                {
                    if (image.Width <= 0 || image.Height <= 0)
                    {
                        if (laneFailures != null) laneFailures.Add(prefix + "decoded image has non-positive dimensions.");
                        return null;
                    }

                    string mimeType = MimeTypeFromImageFormat(image.RawFormat);
                    if (mimeType == null)
                    {
                        if (laneFailures != null) laneFailures.Add(prefix + "decoded image format is not a supported web image type.");
                        return null;
                    }

                    if (IsBlankImage(image))
                    {
                        if (laneFailures != null) laneFailures.Add(prefix + "decoded image is blank (single colour).");
                        return null;
                    }

                    return new PreviewCapture
                    {
                        ImageBytes = bytes,
                        CaptureSource = captureSource,
                        MimeType = mimeType,
                        Width = image.Width,
                        Height = image.Height
                    };
                }
            }
            catch (Exception ex)
            {
                if (laneFailures != null) laneFailures.Add(prefix + "bytes did not decode as an image (" + ex.GetType().Name + ").");
                return null;
            }
        }

        /// <summary>
        /// Ticket #60: reads <c>PageAppearanceGetEx</c> page dimensions on
        /// the STA thread. Non-RPC failure leaves both null (caller falls
        /// back to the 1920 default request size); RPC session loss
        /// rethrows so <see cref="RunSta{T}"/> resets the dead RCW.
        /// </summary>
        private void TryReadPageDimensionsOnSta(out int? pageWidth, out int? pageHeight)
        {
            pageWidth = null;
            pageHeight = null;
            try
            {
                ComInvocationResult result = InvokeOnSta(
                    MemberPageAppearanceGetEx,
                    ComOut.Str(), ComOut.Str(), ComOut.Str(), ComOut.Int16(), ComOut.Bool(),
                    ComOut.Int16(), ComOut.Int16(), ComOut.Int32(), ComOut.Int32());
                PageAppearanceInfo info = PageAppearanceFromGetEx(result);
                if (info.Width.HasValue && info.Height.HasValue && info.Width.Value > 0 && info.Height.Value > 0)
                {
                    pageWidth = info.Width.Value;
                    pageHeight = info.Height.Value;
                }
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) throw;
            }
        }

        /// <summary>
        /// Ticket #60 (ADR-0022 Probe 1): polls the clipboard reader until
        /// it yields bytes or the attempt budget is spent (default ~2 s at
        /// 100 ms intervals; tests use 0 ms spacing). Reader exceptions
        /// propagate immediately to the calling lane's failure handling.
        /// </summary>
        private byte[] ReadClipboardWithRetry()
        {
            byte[] bytes = null;
            for (int attempt = 0; attempt < _clipboardRetryAttempts; attempt++)
            {
                bytes = _clipboardReader();
                if (bytes != null && bytes.Length > 0)
                {
                    return bytes;
                }

                if (attempt < _clipboardRetryAttempts - 1 && _clipboardRetryIntervalMs > 0)
                {
                    Thread.Sleep(_clipboardRetryIntervalMs);
                }
            }

            return bytes;
        }

        /// <summary>
        /// Ticket #60: stamps <c>page_width</c>/<c>page_height</c> and the
        /// derived <c>cropped</c> flag onto a full-mode capture. When page
        /// dimensions are unknown both stay null and cropped stays null.
        /// </summary>
        private static void ApplyPageMetadata(PreviewCapture capture, int? pageWidth, int? pageHeight)
        {
            if (capture == null)
            {
                return;
            }

            if (pageWidth.HasValue && pageHeight.HasValue)
            {
                capture.PageWidth = pageWidth.Value;
                capture.PageHeight = pageHeight.Value;
                capture.Cropped = capture.Width != pageWidth.Value || capture.Height != pageHeight.Value;
            }
        }

        /// <summary>
        /// Ticket #60: re-encodes a full-resolution BMP decode-validated
        /// capture as PNG (~50–150 KB instead of an ~8 MB raw BMP for the
        /// MCP image block). Any failure keeps the original valid BMP.
        /// </summary>
        private static void TryReEncodeBmpAsPng(PreviewCapture capture)
        {
            if (capture == null || capture.ImageBytes == null || capture.ImageBytes.Length == 0
                || !string.Equals(capture.MimeType, "image/bmp", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            try
            {
                using (var stream = new MemoryStream(capture.ImageBytes))
                using (Image image = Image.FromStream(stream))
                using (Bitmap bitmap = new Bitmap(image))
                using (var pngStream = new MemoryStream())
                {
                    bitmap.Save(pngStream, ImageFormat.Png);
                    byte[] png = pngStream.ToArray();
                    if (png.Length > 0)
                    {
                        capture.ImageBytes = png;
                        capture.MimeType = "image/png";
                    }
                }
            }
            catch (Exception)
            {
                // Keep the original valid BMP bytes.
            }
        }

        private static string MimeTypeFromImageFormat(ImageFormat format)
        {
            if (format == null) return null;
            if (format.Equals(ImageFormat.Png)) return "image/png";
            if (format.Equals(ImageFormat.Bmp)) return "image/bmp";
            if (format.Equals(ImageFormat.Jpeg)) return "image/jpeg";
            if (format.Equals(ImageFormat.Gif)) return "image/gif";
            if (format.Equals(ImageFormat.Tiff)) return "image/tiff";
            return null;
        }

        /// <summary>
        /// Blank = every sampled pixel shares one colour (an empty
        /// rendered page / failed thumbnail). Samples on a bounded
        /// grid (at most ~10k points) so large clipboard images stay
        /// cheap; a page whose content is genuinely a single colour
        /// is blank by this definition (ticket: blank thumbnail falls
        /// through to the next lane).
        /// </summary>
        private static bool IsBlankImage(Image image)
        {
            using (Bitmap bitmap = new Bitmap(image))
            {
                int stepX = Math.Max(1, bitmap.Width / 100);
                int stepY = Math.Max(1, bitmap.Height / 100);
                int? firstColor = null;
                for (int y = 0; y < bitmap.Height; y += stepY)
                {
                    for (int x = 0; x < bitmap.Width; x += stepX)
                    {
                        int argb = bitmap.GetPixel(x, y).ToArgb();
                        if (firstColor == null)
                        {
                            firstColor = argb;
                        }
                        else if (argb != firstColor.Value)
                        {
                            return false;
                        }
                    }
                }

                return true;
            }
        }

        // ------------------------------------------------------------------
        // STA helpers (all COM access happens inside these delegates)
        // ------------------------------------------------------------------

        private T RunSta<T>(string operation, TimeSpan timeout, Func<T> work)
        {
            long epoch = System.Threading.Interlocked.Read(ref _unverifiedEpoch);
            try
            {
                return _queue.Invoke(delegate
                {
                    _staEpoch = epoch;
                    try
                    {
                        return work();
                    }
                    catch (ComInvocationException ex)
                    {
                        // On the STA thread, before this becomes a
                        // ToolException on the caller thread: an RPC
                        // session loss means the cached RCW is dead —
                        // release it so EnsureBoundOnSta re-binds (or
                        // relaunches) on the next call instead of
                        // invoking the corpse forever.
                        if (IsRpcSessionLoss(ex)) ResetComSessionOnSta();
                        throw;
                    }
                }, timeout, operation);
            }
            catch (ComTimeoutException ex)
            {
                MarkUnverified();
                LogWarning(ex.Message);
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Builder operation '" + operation + "' timed out after " + timeout.TotalSeconds.ToString("0.#") + "s; Builder was left running and the session is unverified (the next call re-verifies the active Project/Page).",
                    new Dictionary<string, object>
                    {
                        { "operation", operation },
                        { "timeout_seconds", timeout.TotalSeconds }
                    });
            }
            catch (ToolException)
            {
                throw;
            }
            catch (ComInvocationException ex)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    ex.Message,
                    new Dictionary<string, object>
                    {
                        { "member", ex.Member },
                        { "hresult", "0x" + ex.HResultCode.ToString("X8") }
                    });
            }
        }

        private ComInvocationResult InvokeOnSta(string member, params object[] args)
        {
            return _invoker.Invoke(_application, member, args);
        }

        /// <summary>
        /// Clears a dead COM session on the STA thread (RPC session
        /// loss 0x800706BA/0x800706BE: CtDraw32 exited or crashed):
        /// releases the dead RCW best-effort and resets every
        /// bound-session field, so the next call re-binds via
        /// <see cref="EnsureBoundOnSta"/> instead of invoking the
        /// corpse forever. Also marks the session unverified.
        /// </summary>
        private void ResetComSessionOnSta()
        {
            object application = _application;
            _application = null;
            _launchedByUs = false;
            _launchSelectDone = false;
            _boundBuilderProcessId = 0;
            _propertyDialogsSuppressed = false;
            if (application != null)
            {
                try
                {
                    if (Marshal.IsComObject(application))
                    {
                        Marshal.FinalReleaseComObject(application);
                    }
                }
                catch (Exception)
                {
                    // Best-effort: the RCW is already unreachable/dead;
                    // clearing the cached reference above is what matters.
                }
            }

            MarkUnverified();
        }

        /// <summary>
        /// Bind-only lane for verification reads: reuses the bound
        /// application when present, otherwise binds the already-running
        /// Builder — and NEVER launches CtDraw32.exe. Returns false
        /// (leaving <see cref="_application"/> null) when no Builder is
        /// running or the bind fails, so verification callers can
        /// report "not verified" instead of spawning a visible Builder
        /// just to ask whether a Project/Page is open.
        /// </summary>
        private bool TryBindExistingOnSta()
        {
            if (_application != null) return true;
            if (!_host.IsGraphicsBuilderRunning())
            {
                return false;
            }

            try
            {
                _application = _invoker.BindActiveApplication();
                _launchedByUs = false;
                _launchSelectDone = false;
                _propertyDialogsSuppressed = false;
                _boundBuilderProcessId = SoleBuilderProcessId(BuilderProcessIdsSnapshot());
                LogInfo("Attached to the running Graphics Builder instance.");
                return _application != null;
            }
            catch (ComInvocationException ex)
            {
                // No usable running instance to bind (or it died
                // mid-bind): stay unbound; never launch from here.
                _application = null;
                if (IsRpcSessionLoss(ex))
                {
                    ResetComSessionOnSta();
                }

                return false;
            }
        }

        private void EnsureBoundOnSta()
        {
            if (_application != null) return;
            try
            {
                _application = _invoker.BindActiveApplication();
                _launchedByUs = false;
                // Ticket #25: remember the bound Builder PID when it can
                // be told apart (exactly one CtDraw32 process) so the
                // full-window capture prefers this bridge's own window.
                // Best-effort only: 0 = unknown, title rule applies.
                _boundBuilderProcessId = SoleBuilderProcessId(BuilderProcessIdsSnapshot());
                LogInfo("Attached to the running Graphics Builder instance.");
            }
            catch (ComInvocationException)
            {
                if (_host.IsGraphicsBuilderRunning())
                {
                    throw;
                }

                HashSet<int> beforeLaunch = BuilderProcessIdsSnapshot();
                _application = _invoker.LaunchApplication();
                _launchedByUs = true;
                HashSet<int> afterLaunch = BuilderProcessIdsSnapshot();
                afterLaunch.ExceptWith(beforeLaunch);
                _boundBuilderProcessId = SoleBuilderProcessId(afterLaunch);
                if (_boundBuilderProcessId == 0)
                {
                    _boundBuilderProcessId = SoleBuilderProcessId(BuilderProcessIdsSnapshot());
                }

                LogInfo("Launched a new visible Graphics Builder instance.");
            }
        }

        /// <summary>Snapshot of running CtDraw32 PIDs (best-effort; empty on failure).</summary>
        private static HashSet<int> BuilderProcessIdsSnapshot()
        {
            var ids = new HashSet<int>();
            try
            {
                foreach (Process process in Process.GetProcessesByName(ModalDialogWatchdog.BuilderProcessName))
                {
                    try { ids.Add(process.Id); }
                    finally { process.Dispose(); }
                }
            }
            catch (Exception)
            {
                // PID preference is best-effort (ticket #25): an empty
                // snapshot just falls back to the window-title rule.
            }

            return ids;
        }

        private static int SoleBuilderProcessId(HashSet<int> ids)
        {
            if (ids == null || ids.Count != 1)
            {
                return 0;
            }

            foreach (int id in ids)
            {
                return id;
            }

            return 0;
        }

        /// <summary>
        /// Selected-project match with internal-name tolerance
        /// (ticket #17 Phase H): Builder reports `ProjectSelected` by
        /// the project's internal PROJECT.CIT name, which for
        /// pre-existing starter clones differs from the registry
        /// name (new clones are stamped at creation). Accept a match
        /// on either the requested registry name or the target
        /// project's internal name; mismatch on both stays a
        /// `builder_project_mismatch`. Reader failures fall back to
        /// the strict name comparison only.
        /// </summary>
        private bool SelectedMatchesProject(string selected, string projectName)
        {
            if (string.Equals(selected, projectName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.IsNullOrEmpty(selected) || string.IsNullOrEmpty(projectName))
            {
                return false;
            }

            string directory = null;
            try
            {
                directory = _host.ResolveProjectDirectory(projectName);
            }
            catch
            {
                return false;
            }

            if (string.IsNullOrEmpty(directory))
            {
                return false;
            }

            string internalName = ProjectCitReader.TryReadInternalName(directory);
            return !string.IsNullOrEmpty(internalName)
                && string.Equals(selected, internalName, StringComparison.OrdinalIgnoreCase);
        }

        private string ReadSelectedProjectOnSta()
        {
            // Field-test fix: on cold CtDraw32.exe launch or immediately after
            // a prior Builder closed (stale RCW), the first ProjectSelected
            // read can fail transiently with 0x800706BA / 0x800706BE /
            // 0x80010001 / 0x8001010A before the COM server settles. Reset the
            // stale RCW and re-bind/relaunch up to 3 total attempts so callers
            // (including compile_project) do not have to retry manually.
            const int MaxAttempts = 3;
            for (int attempt = 1; ; attempt++)
            {
                EnsureBoundOnSta();
                try
                {
                    object value = InvokeOnSta(MemberProjectSelected).ReturnValue;
                    return value as string;
                }
                catch (ComInvocationException ex) when (attempt < MaxAttempts && IsTransientAttachRpcError(ex))
                {
                    LogWarning("Transient RPC error 0x" + ex.HResultCode.ToString("X8")
                        + " reading ProjectSelected (attempt " + attempt + "/" + MaxAttempts + "); resetting COM session and retrying.");
                    if (IsRpcSessionLoss(ex))
                    {
                        ResetComSessionOnSta();
                        // Advance _staEpoch past the ResetComSessionOnSta
                        // bump so this same in-flight RunSta recovery can
                        // mark the freshly re-bound session verified.
                        _staEpoch = System.Threading.Interlocked.Read(ref _unverifiedEpoch);
                    }

                    int backoffMs = _projectSelectPollIntervalMs > 1 ? _projectSelectPollIntervalMs : 0;
                    if (backoffMs > 0)
                    {
                        Thread.Sleep(backoffMs);
                    }
                }
            }
        }

        private static bool IsTransientAttachRpcError(ComInvocationException ex)
        {
            if (ex == null)
            {
                return false;
            }

            return IsRpcSessionLoss(ex)
                || ex.HResultCode == RpcCallRejectedHResult
                || ex.HResultCode == RpcServerCallRetryLaterHResult;
        }

        /// <summary>
        /// Bind-only selected-project read for the Verify* lanes:
        /// null when no Builder is running / bindable (never launches).
        /// An RPC failure on the live read propagates so RunSta's STA
        /// catch clears the dead RCW via <see cref="ResetComSessionOnSta"/>.
        /// </summary>
        private string ReadSelectedProjectBindOnlyOnSta()
        {
            if (!TryBindExistingOnSta())
            {
                return null;
            }

            object value = InvokeOnSta(MemberProjectSelected).ReturnValue;
            return value as string;
        }

        private string SafeReadPageNameOnSta()
        {
            try
            {
                return InvokeOnSta(MemberPageName).ReturnValue as string;
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex)) ResetComSessionOnSta();
                return null;
            }
        }

        private void EnsureAttachedOnSta(string projectName)
        {
            string selected = ReadSelectedProjectOnSta();
            if (SelectedMatchesProject(selected, projectName))
            {
                // A cold launch that already opens the first target
                // (LASTDATABASE) consumes the one allowed launch-time
                // select too (live evidence 2026-12-12: otherwise a later
                // different-Project call consumed it, switched selection,
                // and every subsequent correct-Project attach refused).
                if (_launchedByUs)
                {
                    _launchSelectDone = true;
                }
                TrySuppressPropertyDialogsOnSta();
                MarkVerified(projectName, _verifiedPage);
                return;
            }

            if (_launchedByUs && !_launchSelectDone)
            {
                // We launched this instance ourselves, so selecting the
                // target Project is safe (no user session to disturb).
                // On cold start, CtDraw32 opens LASTDATABASE first and
                // settles ProjectSelect asynchronously; poll briefly
                // before declaring a mismatch so callers never need
                // ad-hoc external retry loops.
                InvokeOnSta(MemberProjectSelect, projectName);
                selected = ReadSelectedProjectOnSta();
                if (SelectedMatchesProject(selected, projectName))
                {
                    _launchSelectDone = true;
                    TrySuppressPropertyDialogsOnSta();
                    MarkVerified(projectName, null);
                    return;
                }

                if (_projectSelectSettleTimeout > TimeSpan.Zero)
                {
                    DateTime started = DateTime.UtcNow;
                    DateTime deadline = started.Add(_projectSelectSettleTimeout);
                    DateTime lastSelectIssued = started;
                    while (DateTime.UtcNow < deadline)
                    {
                        Thread.Sleep(_projectSelectPollIntervalMs);
                        selected = ReadSelectedProjectOnSta();
                        if (SelectedMatchesProject(selected, projectName))
                        {
                            _launchSelectDone = true;
                            TrySuppressPropertyDialogsOnSta();
                            MarkVerified(projectName, null);
                            return;
                        }

                        if (DateTime.UtcNow.Subtract(lastSelectIssued) >= TimeSpan.FromSeconds(2))
                        {
                            try
                            {
                                InvokeOnSta(MemberProjectSelect, projectName);
                            }
                            catch (ComInvocationException)
                            {
                                // Builder may still be initializing; keep polling until deadline.
                            }

                            lastSelectIssued = DateTime.UtcNow;
                        }
                    }
                }
                else
                {
                    _launchSelectDone = true;
                }
            }

            MarkUnverified();
            throw new ToolException(
                ToolErrorCode.BuilderProjectMismatch,
                "Graphics Builder has Project '" + (selected ?? "(none)") + "' open, not '" + projectName + "'. Attach refused; Builder was left untouched.",
                new Dictionary<string, object>
                {
                    { "expected_project", projectName },
                    { "actual_project", selected }
                });
        }

        /// <summary>
        /// Suppresses Graphics Builder's automatic new-object property-sheet
        /// modals (Rectangle/Button/Ellipse/Pipe Properties) once per bound
        /// COM session (ADR 0010). Best-effort so mocked invokers without
        /// OptionDisplayPropertiesOnNew scripted remain unaffected.
        /// </summary>
        private void TrySuppressPropertyDialogsOnSta()
        {
            if (_propertyDialogsSuppressed || _application == null)
            {
                return;
            }

            try
            {
                PropertyPutOnSta(MemberOptionDisplayPropertiesOnNew, false);
                _propertyDialogsSuppressed = true;
                LogInfo("Set Graphics Builder OptionDisplayPropertiesOnNew = false.");
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex))
                {
                    ResetComSessionOnSta();
                    return;
                }

                _propertyDialogsSuppressed = true;
                LogWarning("Could not set OptionDisplayPropertiesOnNew: " + ex.Message);
            }
        }

        private void EnsurePageOpenOnSta(string projectName, string pageName)
        {
            string active = SafeReadPageNameOnSta();
            if (string.Equals(active, pageName, StringComparison.OrdinalIgnoreCase))
            {
                MarkVerified(projectName, pageName);
                return;
            }

            InvokeOnSta(MemberPageOpen, projectName, pageName);
            active = SafeReadPageNameOnSta();
            if (!string.Equals(active, pageName, StringComparison.OrdinalIgnoreCase))
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Builder did not activate Page '" + pageName + "' in Project '" + projectName + "' after PageOpen (active page: '" + (active ?? "(none)") + "').",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "page_name", pageName },
                        { "active_page", active }
                    });
            }

            MarkVerified(projectName, pageName);
        }

        private List<string> IncludeChainOnSta(string projectName)
        {
            var chain = new List<string> { projectName };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { projectName };
            try
            {
                string current = InvokeOnSta(MemberProjectFirstInclude).ReturnValue as string;
                while (!string.IsNullOrEmpty(current))
                {
                    if (seen.Add(current)) chain.Add(current);
                    try
                    {
                        current = InvokeOnSta(MemberProjectNextInclude).ReturnValue as string;
                    }
                    catch (ComInvocationException ex)
                    {
                        if (IsRpcSessionLoss(ex))
                        {
                            ResetComSessionOnSta();
                            throw;
                        }

                        break;
                    }
                }
            }
            catch (ComInvocationException ex)
            {
                if (IsRpcSessionLoss(ex))
                {
                    ResetComSessionOnSta();
                    throw;
                }

                // No include cursor available; the Project itself is the chain.
            }

            return chain;
        }

        private List<GenieParameter> TryReadGeniePropertiesOnSta(string project, string library, string genieName)
        {
            ComInvocationResult first;
            try
            {
                first = InvokeOnSta(
                    MemberLibraryFirstPropertyEx,
                    project, library, genieName, ComOut.Str(), ComOut.Str());
            }
            catch (ComInvocationException)
            {
                return null;
            }

            string firstName = first.OutString(3);
            if (string.IsNullOrEmpty(firstName)) return null;

            var properties = new List<GenieParameter>
            {
                new GenieParameter { Name = firstName, DefaultValue = first.OutString(4) }
            };
            while (true)
            {
                ComInvocationResult next;
                try
                {
                    next = InvokeOnSta(MemberLibraryNextPropertyEx, ComOut.Str(), ComOut.Str());
                }
                catch (ComInvocationException)
                {
                    break;
                }

                string name = next.OutString(0);
                if (string.IsNullOrEmpty(name)) break;
                properties.Add(new GenieParameter { Name = name, DefaultValue = next.OutString(1) });
            }

            return properties;
        }

        /// <summary>
        /// Picks a style's default **Template** object through the
        /// documented enumeration (`LibraryFirstObject` Type 3 =
        /// Template, then `LibraryNextObject`): the first
        /// <c>blank</c>/<c>blank@&lt;resolution&gt;</c> object when the
        /// style carries one (the conventional default template name in
        /// the shipped styles), otherwise the first template enumerated.
        /// </summary>
        private string PickDefaultTemplateOnSta(string project, string style)
        {
            var templates = new List<string>();
            try
            {
                ComInvocationResult first = InvokeOnSta(
                    MemberLibraryFirstObject,
                    project, style, (short)3, ComOut.Str());
                string firstName = first.OutString(3);
                if (!string.IsNullOrEmpty(firstName))
                {
                    templates.Add(firstName);
                }
            }
            catch (ComInvocationException)
            {
                // Fall through: no templates enumerated.
            }

            while (templates.Count > 0)
            {
                ComInvocationResult next;
                try
                {
                    next = InvokeOnSta(MemberLibraryNextObject, ComOut.Str());
                }
                catch (ComInvocationException)
                {
                    break;
                }

                string name = next.OutString(0);
                if (string.IsNullOrEmpty(name)) break;
                templates.Add(name);
            }

            if (templates.Count == 0)
            {
                // Citect 2018 R2 live evidence: LibraryFirstObject(..., Type=3)
                // returns empty even for populated .ctt template libraries.
                // Fall back to reading template object names directly from the
                // .ctt file on disk so style-only create_graphics_page works.
                templates.AddRange(DiscoverTemplatesFromCttOnDisk(project, style));
            }

            string preferred = SelectPreferredTemplate(templates);
            if (preferred != null)
            {
                return preferred;
            }

            throw new ToolException(
                ToolErrorCode.ValidationFailed,
                "Template style '" + style + "' in Project '" + project + "' contains no templates to base a Graphics Page on (pass an explicit '<style>.<template>' such as 'tab_style_1.blank@HD1080' or omit template_name for a blank page).",
                new Dictionary<string, object>
                {
                    { "project_name", project },
                    { "template_style", style }
                });
        }

        // SA-Style template names carry a dash before the resolution
        // suffix (e.g. "blank@-HD1080", ADR-0019 Spike B: the SA
        // situational_awareness.ctt names are dash-suffixed), so the
        // dash is optional here; Tab-Style names ("blank@HD1080")
        // keep matching unchanged.
        private static readonly Regex CttTemplateTokenRegex = new Regex(
            @"^[A-Za-z0-9_]+@-?(?:HD1080|WUXGA|SXGA|XGA|WXGA|UXGA|SVGA|VGA|HD720|FHD|UHD)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private List<string> DiscoverTemplatesFromCttOnDisk(string project, string style)
        {
            var results = new List<string>();
            string directory = null;
            try
            {
                directory = _host.ResolveProjectDirectory(project);
            }
            catch
            {
                return results;
            }

            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            {
                return results;
            }

            string targetName = style + ".ctt";
            string matchedPath = null;
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*.ctt"))
                {
                    if (string.Equals(Path.GetFileName(file), targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedPath = file;
                        break;
                    }
                }
            }
            catch
            {
                return results;
            }

            if (matchedPath == null)
            {
                return results;
            }

            try
            {
                // Directory parse FIRST (header + directory bytes only —
                // never the multi-MB bodies): supports @HD768, @-4K,
                // @User and plain template names the token regex misses.
                List<CitectLibraryDirectoryEntry> directoryEntries =
                    CitectLibraryDirectoryReader.ReadDirectoryEntries(matchedPath);
                if (directoryEntries.Count > 0)
                {
                    foreach (CitectLibraryDirectoryEntry directoryEntry in directoryEntries)
                    {
                        if (!string.IsNullOrEmpty(directoryEntry.Name))
                        {
                            results.Add(directoryEntry.Name);
                        }
                    }

                    return results;
                }

                if (CitectLibraryDirectoryReader.HasLibraryHeader(matchedPath))
                {
                    // Binary library with no live directory slots: the
                    // regex scan of the bodies must not invent names.
                    return results;
                }

                // Headerless fallback (synthetic/legacy bytes only).
                byte[] bytes = File.ReadAllBytes(matchedPath);
                return ExtractTemplatesFromCttBytes(bytes);
            }
            catch
            {
                return results;
            }
        }

        /// <summary>
        /// Extracts Citect template object names (e.g. <c>blank@HD1080</c>,
        /// <c>normal@XGA</c>) from a binary <c>.ctt</c> template library file.
        /// </summary>
        internal static List<string> ExtractTemplatesFromCttBytes(byte[] bytes)
        {
            var templates = new List<string>();
            if (bytes == null || bytes.Length == 0)
            {
                return templates;
            }

            // Binary directory parse FIRST when the 09 00 0C 00 library
            // header is present (supports @HD768, @-4K, @User and plain
            // names); the token regex below is only a fallback for
            // headerless synthetic/legacy bytes.
            if (CitectLibraryDirectoryReader.HasLibraryHeader(bytes))
            {
                foreach (CitectLibraryDirectoryEntry directoryEntry in CitectLibraryDirectoryReader.ParseDirectoryEntries(bytes))
                {
                    if (!string.IsNullOrEmpty(directoryEntry.Name))
                    {
                        templates.Add(directoryEntry.Name);
                    }
                }

                return templates;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder();
            for (int i = 0; i <= bytes.Length; i++)
            {
                byte b = i < bytes.Length ? bytes[i] : (byte)0;
                if (b >= 0x21 && b <= 0x7E)
                {
                    sb.Append((char)b);
                }
                else
                {
                    if (sb.Length >= 5 && sb.Length <= 64)
                    {
                        string token = sb.ToString();
                        if (CttTemplateTokenRegex.IsMatch(token) && seen.Add(token))
                        {
                            templates.Add(token);
                        }
                    }

                    sb.Clear();
                }
            }

            return templates;
        }

        internal static string SelectPreferredTemplate(IReadOnlyList<string> templates)
        {
            if (templates == null || templates.Count == 0)
            {
                return null;
            }

            foreach (string candidate in templates)
            {
                if (string.Equals(candidate, "blank@HD1080", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            foreach (string candidate in templates)
            {
                if (string.Equals(candidate, "blank", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            foreach (string candidate in templates)
            {
                if (candidate.EndsWith("@HD1080", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return templates[0];
        }

        private static IEnumerable<string> LibraryStems(string directory)
        {
            var stems = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string pattern in new[] { "*.ctl", "*.ctm" })
            {
                foreach (string file in Directory.EnumerateFiles(directory, pattern))
                {
                    stems.Add(Path.GetFileNameWithoutExtension(file));
                }
            }

            return stems;
        }

        private void ThrowIfModalDialog()
        {
            ModalDialogInfo dialog = DetectModalDialog();
            if (dialog == null) return;
            throw new ToolException(
                ToolErrorCode.BuilderModalDialog,
                "Graphics Builder is blocked by a modal dialog (" + (dialog.Title ?? string.Empty) + "): " + (dialog.Text ?? string.Empty),
                new Dictionary<string, object>
                {
                    { "title", dialog.Title },
                    { "text", dialog.Text }
                });
        }

        private void MarkVerified(string projectName, string pageName)
        {
            if (_staEpoch != System.Threading.Interlocked.Read(ref _unverifiedEpoch))
            {
                // This STA item was enqueued before a timeout marked the
                // session unverified; its late completion must not
                // resurrect verified state. The next call re-verifies.
                return;
            }

            lock (_stateGate)
            {
                _verifiedProject = projectName;
                _verifiedPage = pageName;
                _sessionVerified = true;
            }
        }

        private void MarkUnverified()
        {
            System.Threading.Interlocked.Increment(ref _unverifiedEpoch);
            lock (_stateGate)
            {
                _verifiedProject = null;
                _verifiedPage = null;
                _sessionVerified = false;
                _schemaCache.Clear();
                _propertyDialogsSuppressed = false;
            }
        }

        private void LogInfo(string message)
        {
            if (_logger != null) _logger.Info(message);
        }

        private void LogWarning(string message)
        {
            if (_logger != null) _logger.Warning(message);
        }

        private static void RequireProjectName(string projectName)
        {
            if (string.IsNullOrWhiteSpace(projectName)) throw new ArgumentException("A Project name is required.", "projectName");
        }

        private static void RequirePageName(string pageName)
        {
            if (string.IsNullOrWhiteSpace(pageName)) throw new ArgumentException("A Graphics Page name is required.", "pageName");
        }

        /// <summary>
        /// Merges the two ADR 0007 raw-text sources: keeps the longer text
        /// when one already contains the other, otherwise EXCEPINFO text
        /// followed by Compile Errors window text. Never returns null.
        /// </summary>
        internal static string CombineRawText(string primary, string secondary)
        {
            string first = primary ?? string.Empty;
            string second = (secondary ?? string.Empty).Trim();
            if (second.Length == 0)
            {
                return first;
            }

            if (first.Trim().Length == 0)
            {
                return second;
            }

            if (first.IndexOf(second, StringComparison.Ordinal) >= 0)
            {
                return first;
            }

            if (second.IndexOf(first.Trim(), StringComparison.Ordinal) >= 0)
            {
                return second;
            }

            return first.TrimEnd() + "\r\n" + second;
        }

        /// <summary>
        /// Best-effort <b>Compile Diagnostic</b> parsing from raw compile
        /// text, delegated to the Core tolerant parser
        /// (<see cref="CompileDiagnosticParser"/>): documented
        /// Type/Name/Field/Table/Error/Context fields and E/W/F codes are
        /// recognized when present; unparseable lines are preserved as
        /// message-only diagnostics.
        /// </summary>
        internal static List<CompileDiagnostic> ParseDiagnostics(string rawOutput)
        {
            return CompileDiagnosticParser.Parse(rawOutput);
        }
    }
}
