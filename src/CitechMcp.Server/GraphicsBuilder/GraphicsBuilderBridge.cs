using System;
using System.Collections.Generic;
using System.IO;
using CitechMcp.Core.Build;
using CitechMcp.Core.Logging;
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
    /// (by <b>AN</b>), <see cref="ProbeGenieSchema"/> (library property
    /// enumeration — live-proven read-only; the scratch-page placement
    /// proof is deferred, see ADR), <see cref="CreateGraphicsPage"/>
    /// (`PageNew` + `PageSaveAs`, ticket #14; live creation proof
    /// deferred while a user Builder session runs),
    /// <see cref="ProjectCompile"/>,
    /// <see cref="PackProject"/>, <see cref="ReloadGraphicsPage"/> (the
    /// page-restore reopen lane; live re-verification deferred to
    /// hardening), <see cref="DetectModalDialog"/>.
    /// <see cref="ApplyMutation"/> and <see cref="CapturePreview"/>
    /// remain clearly <see cref="NotSupportedException"/> until the
    /// later graphics tickets prove placement/preview on a disposable
    /// instance.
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

        private const string MemberProjectSelected = "ProjectSelected";
        private const string MemberProjectSelect = "ProjectSelect";
        private const string MemberProjectFirstInclude = "ProjectFirstInclude";
        private const string MemberProjectNextInclude = "ProjectNextInclude";
        private const string MemberPageName = "PageName";
        private const string MemberPageOpen = "PageOpen";
        private const string MemberPageAllGetFirstAN = "PageAllGetFirstAN";
        private const string MemberPageAllGetNextAN = "PageAllGetNextAN";
        private const string MemberAttributeAN = "AttributeAN";
        private const string MemberAttributeClass = "AttributeClass";
        private const string MemberLibraryFirstPropertyEx = "LibraryObjectFirstPropertyEx";
        private const string MemberLibraryNextPropertyEx = "LibraryObjectNextPropertyEx";
        private const string MemberLibraryFirstObject = "LibraryFirstObject";
        private const string MemberLibraryNextObject = "LibraryNextObject";
        private const string MemberPageNew = "PageNew";
        private const string MemberPageSaveAs = "PageSaveAs";
        private const string MemberProjectCompile = "ProjectCompile";
        private const string MemberProjectPackDatabase = "ProjectPackDatabase";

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

        private readonly object _stateGate = new object();
        private readonly Dictionary<string, GenieSchema> _schemaCache =
            new Dictionary<string, GenieSchema>(StringComparer.OrdinalIgnoreCase);

        // COM application handle; only touched on the STA thread.
        private object _application;
        private bool _launchedByUs;
        private bool _launchSelectDone;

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
            TimeSpan? compileTimeout)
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
            lock (_stateGate)
            {
                if (_sessionVerified && _verifiedProject != null
                    && string.Equals(_verifiedProject, projectName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            try
            {
                return RunSta<bool>("VerifyActiveProject", _pageTimeout, delegate
                {
                    string selected = ReadSelectedProjectOnSta();
                    bool match = string.Equals(selected, projectName, StringComparison.OrdinalIgnoreCase);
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
            lock (_stateGate)
            {
                if (_sessionVerified
                    && string.Equals(_verifiedProject, projectName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(_verifiedPage, pageName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            try
            {
                return RunSta<bool>("VerifyActivePage", _pageTimeout, delegate
                {
                    string selected = ReadSelectedProjectOnSta();
                    if (!string.Equals(selected, projectName, StringComparison.OrdinalIgnoreCase))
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

                var objects = new List<GraphicsPageObject>();
                bool hasObject;
                try
                {
                    InvokeOnSta(MemberPageAllGetFirstAN);
                    hasObject = true;
                }
                catch (ComInvocationException)
                {
                    hasObject = false;
                }

                while (hasObject)
                {
                    int an = Convert.ToInt32(InvokeOnSta(MemberAttributeAN).ReturnValue);
                    string objectClass = InvokeOnSta(MemberAttributeClass).ReturnValue as string;
                    objects.Add(new GraphicsPageObject
                    {
                        ProjectName = projectName,
                        PageName = pageName,
                        AnimationNumber = an,
                        ObjectType = objectClass
                    });

                    try
                    {
                        InvokeOnSta(MemberPageAllGetNextAN);
                    }
                    catch (ComInvocationException)
                    {
                        hasObject = false;
                    }
                }

                return objects;
            });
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
        /// Create and save a **Graphics Page** through the proven
        /// Extensibility surface (ticket #14 research: `CtDraw32.TLB`
        /// members + `Bin\Help\Citect SCADA\Content\PageNew.html` /
        /// `PageSaveAs.html`): `PageNew(Project, Style, Template,
        /// Resolution, Titlebar, Linked)` creates the page — blank when
        /// the style/template are empty, template-based otherwise —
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
                    InvokeOnSta(MemberPageNew, projectName, string.Empty, string.Empty, (short)0, false, false);
                }
                else
                {
                    string chosenTemplate = template ?? PickDefaultTemplateOnSta(templateProject, style);
                    InvokeOnSta(MemberPageNew, templateProject, style, chosenTemplate, (short)0, true, true);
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

        // ------------------------------------------------------------------
        // Compile / Pack
        // ------------------------------------------------------------------

        public CompileReport ProjectCompile(string projectName)
        {
            RequireProjectName(projectName);
            ThrowIfModalDialog();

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

        public GraphicsPageObject ApplyMutation(string projectName, string pageName, GraphicsPageMutation mutation)
        {
            throw new NotSupportedException(
                "Graphics Builder mutation is not implemented in the bridge skeleton ticket: placement/editing requires disposable-instance proof (see docs/adr/0007). This lane arrives with the graphics authoring tickets.");
        }

        public byte[] CapturePreview(string projectName, string pageName)
        {
            throw new NotSupportedException(
                "Graphics Builder preview capture is not implemented in the bridge skeleton ticket: thumbnail/clipboard capture design arrives with the preview ticket (see docs/adr/0007).");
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
                    return work();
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

        private void EnsureBoundOnSta()
        {
            if (_application != null) return;
            try
            {
                _application = _invoker.BindActiveApplication();
                _launchedByUs = false;
                LogInfo("Attached to the running Graphics Builder instance.");
            }
            catch (ComInvocationException)
            {
                if (_host.IsGraphicsBuilderRunning())
                {
                    throw;
                }

                _application = _invoker.LaunchApplication();
                _launchedByUs = true;
                LogInfo("Launched a new visible Graphics Builder instance.");
            }
        }

        private string ReadSelectedProjectOnSta()
        {
            EnsureBoundOnSta();
            object value = InvokeOnSta(MemberProjectSelected).ReturnValue;
            return value as string;
        }

        private string SafeReadPageNameOnSta()
        {
            try
            {
                return InvokeOnSta(MemberPageName).ReturnValue as string;
            }
            catch (ComInvocationException)
            {
                return null;
            }
        }

        private void EnsureAttachedOnSta(string projectName)
        {
            string selected = ReadSelectedProjectOnSta();
            if (string.Equals(selected, projectName, StringComparison.OrdinalIgnoreCase))
            {
                MarkVerified(projectName, _verifiedPage);
                return;
            }

            if (_launchedByUs && !_launchSelectDone)
            {
                // We launched this instance ourselves, so selecting the
                // target Project is safe (no user session to disturb).
                InvokeOnSta(MemberProjectSelect, projectName);
                _launchSelectDone = true;
                selected = ReadSelectedProjectOnSta();
                if (string.Equals(selected, projectName, StringComparison.OrdinalIgnoreCase))
                {
                    MarkVerified(projectName, null);
                    return;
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
                    catch (ComInvocationException)
                    {
                        break;
                    }
                }
            }
            catch (ComInvocationException)
            {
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

            foreach (string candidate in templates)
            {
                if (string.Equals(candidate, "blank", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            if (templates.Count > 0)
            {
                return templates[0];
            }

            throw new ToolException(
                ToolErrorCode.ValidationFailed,
                "Template style '" + style + "' in Project '" + project + "' contains no templates to base a Graphics Page on.",
                new Dictionary<string, object>
                {
                    { "project_name", project },
                    { "template_style", style }
                });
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
