using System;
using System.Collections.Generic;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Tests.Fakes
{
    /// <summary>
    /// Deterministic in-memory <see cref="IGraphicsBuilderBridge"/> for
    /// offline tests: simulated active <b>Project</b>/<b>Graphics Page</b>,
    /// page objects, a modal popup, <b>Genie</b> schemas, preview bytes,
    /// and <b>Compile Diagnostics</b>. <see cref="PackProject"/> and
    /// <see cref="ProjectCompile"/> mirror the production bridge: every
    /// attempt is appended to <see cref="CallLog"/> first, then a set
    /// <see cref="ModalDialog"/> fails fast with
    /// <c>builder_modal_dialog</c>, a set <see cref="OpenProjectOverride"/>
    /// differing from the target fails with
    /// <c>builder_project_mismatch</c>, and a configured
    /// <see cref="PackFailure"/>/<see cref="CompileFailure"/> is thrown.
    /// </summary>
    public sealed class FakeGraphicsBuilderBridge : IGraphicsBuilderBridge
    {
        /// <summary>One recorded <see cref="CreateGraphicsPage"/> call.</summary>
        public sealed class CreatedGraphicsPageRequest
        {
            public string ProjectName { get; set; }

            public string PageName { get; set; }

            public string TemplateProjectName { get; set; }

            public string TemplateStyle { get; set; }

            public string TemplateName { get; set; }
        }

        /// <summary>One recorded <see cref="CopyGraphicsPage"/> call.</summary>
        public sealed class CopiedGraphicsPageRequest
        {
            public string ProjectName { get; set; }

            public string SourcePageName { get; set; }

            public string TargetPageName { get; set; }
        }
        public FakeGraphicsBuilderBridge()
        {
            PageObjects = new List<GraphicsPageObject>();
            GenieSchemas = new Dictionary<string, GenieSchema>(StringComparer.OrdinalIgnoreCase);
            AppliedMutations = new List<GraphicsPageMutation>();
            PackedProjects = new List<string>();
            ReloadedPages = new List<string>();
            CreatedPages = new List<CreatedGraphicsPageRequest>();
            CopiedPages = new List<CopiedGraphicsPageRequest>();
            ClosedPages = new List<string>();
            CallLog = new List<string>();
            PreviewBytes = new byte[0];
            CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };
        }

        public string ActiveProject { get; set; }

        public string ActivePage { get; set; }

        public List<GraphicsPageObject> PageObjects { get; set; }

        public Dictionary<string, GenieSchema> GenieSchemas { get; }

        public List<GraphicsPageMutation> AppliedMutations { get; }

        public List<string> PackedProjects { get; }

        /// <summary><b>Graphics Page</b> names passed to <see cref="ReloadGraphicsPage"/>, in call order.</summary>
        public List<string> ReloadedPages { get; }

        /// <summary>Successful <see cref="CreateGraphicsPage"/> requests, in call order.</summary>
        public List<CreatedGraphicsPageRequest> CreatedPages { get; }

        /// <summary>Successful <see cref="CopyGraphicsPage"/> requests, in call order.</summary>
        public List<CopiedGraphicsPageRequest> CopiedPages { get; }

        /// <summary><b>Graphics Page</b> names passed to <see cref="CloseGraphicsPage"/>, in call order.</summary>
        public List<string> ClosedPages { get; }

        /// <summary>Optional side effect invoked inside a successful copy (project, source, target); tests use it to simulate PageSaveAs file/row writes.</summary>
        public Action<string, string, string> CopyGraphicsPageHook { get; set; }

        /// <summary>Optional side effect invoked inside a successful create; tests use it to simulate PageSaveAs replacing page files.</summary>
        public Action<CreatedGraphicsPageRequest> CreateGraphicsPageHook { get; set; }

        /// <summary>Page appearance returned by <see cref="ReadPageAppearance"/> (ticket #54); null (default) = unavailable.</summary>
        public PageAppearanceInfo PageAppearanceToReturn { get; set; }

        /// <summary>When set, ReadPageAppearance throws this after logging the attempt.</summary>
        public Exception ReadPageAppearanceFailure { get; set; }

        public byte[] PreviewBytes { get; set; }

        public CompileReport CompileReportToReturn { get; set; }

        public ModalDialogInfo ModalDialog { get; set; }

        /// <summary>Ordered bridge operation attempts ("PackProject", "ProjectCompile", ...), including failed ones.</summary>
        public List<string> CallLog { get; }

        /// <summary>When set and different from the target, Pack/Compile fail with builder_project_mismatch (production attach rule).</summary>
        public string OpenProjectOverride { get; set; }

        /// <summary>When set, PackProject throws this after logging the attempt.</summary>
        public Exception PackFailure { get; set; }

        /// <summary>When set, ProjectCompile throws this after logging the attempt.</summary>
        public Exception CompileFailure { get; set; }

        /// <summary>When set, ReloadGraphicsPage throws this after logging the attempt.</summary>
        public Exception ReloadFailure { get; set; }

        /// <summary>When set, CreateGraphicsPage throws this after logging the attempt.</summary>
        public Exception CreatePageFailure { get; set; }

        /// <summary>When set, CopyGraphicsPage throws this after logging the attempt.</summary>
        public Exception CopyPageFailure { get; set; }

        /// <summary>When set, CloseGraphicsPage throws this after logging the attempt.</summary>
        public Exception ClosePageFailure { get; set; }

        /// <summary>When set, ProbeGenieSchema throws this after counting/logging the attempt.</summary>
        public Exception ProbeFailure { get; set; }

        public int PackCallCount
        {
            get { return CallLog.FindAll(entry => entry == "PackProject").Count; }
        }

        public int CompileCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ProjectCompile").Count; }
        }

        public int ReloadCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ReloadGraphicsPage").Count; }
        }

        public int CreatePageCallCount
        {
            get { return CallLog.FindAll(entry => entry == "CreateGraphicsPage").Count; }
        }

        public int CopyPageCallCount
        {
            get { return CallLog.FindAll(entry => entry == "CopyGraphicsPage").Count; }
        }

        public int ClosePageCallCount
        {
            get { return CallLog.FindAll(entry => entry == "CloseGraphicsPage").Count; }
        }

        public int ProbeCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ProbeGenieSchema").Count; }
        }

        public void AttachOrLaunch(string projectName)
        {
            CallLog.Add("AttachOrLaunch");
            ThrowIfProjectMismatch(projectName);
            ActiveProject = projectName;
        }

        public bool VerifyActiveProject(string projectName)
        {
            return string.Equals(ActiveProject, projectName, StringComparison.OrdinalIgnoreCase);
        }

        public bool VerifyActivePage(string projectName, string pageName)
        {
            return VerifyActiveProject(projectName)
                && string.Equals(ActivePage, pageName, StringComparison.OrdinalIgnoreCase);
        }

        public IReadOnlyList<GraphicsPageObject> EnumeratePageObjects(string projectName, string pageName)
        {
            CallLog.Add("EnumeratePageObjects:" + projectName + "/" + pageName);
            return new List<GraphicsPageObject>(PageObjects);
        }

        public GraphicsPageObject ApplyMutation(string projectName, string pageName, GraphicsPageMutation mutation)
        {
            GraphicsMutationBatchResult result = ApplyMutationBatch(projectName, pageName, new[] { mutation });
            GraphicsMutationResult first = result.Results.Count > 0 ? result.Results[0] : null;
            return new GraphicsPageObject
            {
                ProjectName = projectName,
                PageName = pageName,
                AnimationNumber = first != null && first.AnimationNumber.HasValue ? first.AnimationNumber.Value : 0,
                ObjectType = first != null && first.ObjectType != null ? first.ObjectType : (mutation != null ? mutation.Operation : null)
            };
        }

        /// <summary>When set, the batch operation at this index fails (after <see cref="BatchOperationHook"/> runs).</summary>
        public int? BatchFailureAtIndex { get; set; }

        /// <summary>Failure thrown for <see cref="BatchFailureAtIndex"/> / save / verify phases (ToolException codes are preserved).</summary>
        public Exception BatchFailure { get; set; }

        /// <summary>When set, placement results carry these rendered bounds (ticket #65); null (default) = no bounds.</summary>
        public GraphicsObjectBounds BoundsToReturn { get; set; }

        /// <summary>When true, the fake PageSave step fails with a batch failure (phase <c>save</c>).</summary>
        public bool BatchFailAtSave { get; set; }

        /// <summary>When true, the fake verification step fails with a batch failure (phase <c>verify</c>).</summary>
        public bool BatchFailAtVerify { get; set; }

        /// <summary>Hook invoked per operation index before the failure check (simulates partial on-disk writes).</summary>
        public Action<int> BatchOperationHook { get; set; }

        /// <summary>Next fake AN assigned to a placement; increments per placement.</summary>
        public int NextAnimationNumber { get; set; } = 100;

        /// <summary>Pages the fake batch saved, in call order ("project|page").</summary>
        public List<string> SavedPages { get; } = new List<string>();

        public int BatchCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ApplyMutationBatch").Count; }
        }

        public int PageSaveCallCount
        {
            get { return SavedPages.Count; }
        }

        public GraphicsMutationBatchResult ApplyMutationBatch(string projectName, string pageName, IReadOnlyList<GraphicsPageMutation> mutations)
        {
            CallLog.Add("ApplyMutationBatch");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (mutations == null || mutations.Count == 0)
            {
                throw new ArgumentException("At least one mutation operation is required.", "mutations");
            }

            ActiveProject = projectName;
            ActivePage = pageName;
            var results = new List<GraphicsMutationResult>();
            var applied = new List<int>();
            // Ticket #51: per-batch ref -> AN map (definitions are
            // case-insensitive; keys preserve the defining case).
            var resolvedRefs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < mutations.Count; i++)
            {
                GraphicsPageMutation mutation = mutations[i];
                if (BatchOperationHook != null)
                {
                    BatchOperationHook(i);
                }

                if (BatchFailureAtIndex.HasValue && BatchFailureAtIndex.Value == i)
                {
                    throw BatchFailureFor(new List<int>(applied), i, "operations");
                }

                AppliedMutations.Add(mutation);
                applied.Add(i);
                var result = new GraphicsMutationResult
                {
                    OperationIndex = i,
                    Operation = mutation != null ? mutation.Operation : null
                };
                string operation = mutation != null ? mutation.Operation : null;
                if (operation == "delete_objects")
                {
                    result.AnimationNumbers = ResolveDeleteTargets(mutation, resolvedRefs, i);
                    result.ObjectType = null;
                }
                else if (operation == "arrange_objects")
                {
                    result.AnimationNumbers = ResolveArrangeTargets(mutation, resolvedRefs, i);
                    if (mutation != null && result.AnimationNumbers.Count > 0)
                    {
                        mutation.AnimationNumber = result.AnimationNumbers[0];
                    }
                    result.ObjectType = null;
                    ArrangeObjectsSpec arrange = mutation != null ? mutation.Arrange : null;
                    object lockValue;
                    bool locked = (arrange != null && arrange.Lock == true)
                        || (mutation != null && mutation.Properties != null
                            && mutation.Properties.TryGetValue("lock", out lockValue)
                            && lockValue is bool && (bool)lockValue);
                    result.Warnings = locked
                        ? new List<string> { LayoutWarningMessages.LockObjectOneWay }
                        : new List<string>();
                }
                else if (operation == "group_objects")
                {
                    // Group targets resolve like delete targets, then the
                    // new group takes the next fake AN and registers ref.
                    ResolveDeleteTargets(mutation, resolvedRefs, i);
                    int groupAn = NextAnimationNumber++;
                    result.AnimationNumbers = new List<int> { groupAn };
                    result.ObjectType = "Group";
                    if (mutation != null && !string.IsNullOrEmpty(mutation.Ref))
                    {
                        resolvedRefs[mutation.Ref.Trim()] = groupAn;
                    }
                }
                else if (operation == "ungroup_object")
                {
                    int target = mutation != null && !string.IsNullOrEmpty(mutation.TargetRef)
                        ? ResolveRefForFake(mutation.TargetRef, resolvedRefs, i)
                        : (mutation != null && mutation.AnimationNumber.HasValue ? mutation.AnimationNumber.Value : 0);
                    if (mutation != null) mutation.AnimationNumber = target;
                    result.AnimationNumbers = new List<int> { target };
                    result.ObjectType = "Group";
                }
                else if (operation == "set_page_properties")
                {
                    result.AnimationNumbers = new List<int>();
                    result.ObjectType = null;
                }
                else if (operation == "set_properties")
                {
                    int target = ResolveSetTarget(mutation, resolvedRefs, i);
                    result.AnimationNumbers = new List<int> { target };
                    result.ObjectType = "Genie";
                }
                else
                {
                    int placedAn = NextAnimationNumber++;
                    result.AnimationNumbers = new List<int> { placedAn };
                    // Ticket #45: DrawSymbolSet places a "Set"-class object.
                    // Ticket #53 (ADR-0021 §6): Pipe / PolyLineV2 / Trend /
                    // Bitmap are the exact AttributeClass strings.
                    result.ObjectType = operation == "place_symbol_set" ? "Set"
                        : operation == "place_pipe" ? "Pipe"
                        : operation == "place_polygon" ? "PolyLineV2"
                        : operation == "place_trend" ? "Trend"
                        : operation == "import_image" ? "Bitmap"
                        : operation;
                    if (mutation != null && !string.IsNullOrEmpty(mutation.Ref))
                    {
                        resolvedRefs[mutation.Ref.Trim()] = placedAn;
                    }

                    if (mutation != null && FakeHasInlineProperties(mutation))
                    {
                        mutation.AnimationNumber = placedAn;
                    }

                    result.Bounds = BoundsToReturn;
                }

                results.Add(result);
            }

            if (BatchFailAtSave)
            {
                throw BatchFailureFor(new List<int>(applied), null, "save");
            }

            SavedPages.Add(projectName + "|" + pageName);
            if (BatchFailAtVerify)
            {
                throw BatchFailureFor(new List<int>(applied), null, "verify");
            }

            return new GraphicsMutationBatchResult
            {
                Results = results,
                Saved = true,
                ResolvedRefs = new Dictionary<string, int>(resolvedRefs, StringComparer.OrdinalIgnoreCase)
            };
        }

        private static bool FakeHasInlineProperties(GraphicsPageMutation mutation)
        {
            return mutation.HasInlineProperties
                || (mutation.InlineProperties != null && mutation.InlineProperties.Count > 0)
                || (mutation.InlineClearedProperties != null && mutation.InlineClearedProperties.Count > 0);
        }

        private static int ResolveRefForFake(string refName, Dictionary<string, int> resolvedRefs, int operationIndex)
        {
            string name = (refName ?? string.Empty).Trim();
            if (name.StartsWith("$", StringComparison.Ordinal)) name = name.Substring(1);
            int an;
            if (!resolvedRefs.TryGetValue(name, out an))
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Operation at index " + operationIndex + " references '$" + name
                    + "', which no earlier operation in this batch defined with 'ref'.",
                    new Dictionary<string, object>
                    {
                        { "operation_index", operationIndex },
                        { "ref", name },
                        { "reason", "unknown_ref" }
                    });
            }

            return an;
        }

        private static int ResolveSetTarget(
            GraphicsPageMutation mutation, Dictionary<string, int> resolvedRefs, int operationIndex)
        {
            if (mutation == null) return 0;
            if (!string.IsNullOrEmpty(mutation.TargetRef))
            {
                int resolved = ResolveRefForFake(mutation.TargetRef, resolvedRefs, operationIndex);
                mutation.AnimationNumber = resolved;
                return resolved;
            }

            return mutation.AnimationNumber ?? 0;
        }

        private static List<int> ResolveDeleteTargets(
            GraphicsPageMutation mutation, Dictionary<string, int> resolvedRefs, int operationIndex)
        {
            var targets = new List<int>();
            if (mutation == null) return targets;
            if (mutation.TargetRefs != null && mutation.TargetRefs.Count > 0)
            {
                foreach (object entry in mutation.TargetRefs)
                {
                    string refName = entry as string;
                    if (refName != null)
                    {
                        targets.Add(ResolveRefForFake(refName, resolvedRefs, operationIndex));
                    }
                    else if (entry != null)
                    {
                        targets.Add(Convert.ToInt32(entry, System.Globalization.CultureInfo.InvariantCulture));
                    }
                }

                return targets;
            }

            if (mutation.TargetAnimationNumbers != null)
            {
                targets.AddRange(mutation.TargetAnimationNumbers);
            }

            return targets;
        }

        private static List<int> ResolveArrangeTargets(
            GraphicsPageMutation mutation, Dictionary<string, int> resolvedRefs, int operationIndex)
        {
            var targets = ResolveDeleteTargets(mutation, resolvedRefs, operationIndex);
            if (targets.Count > 0) return targets;
            if (mutation == null) return targets;
            if (!string.IsNullOrEmpty(mutation.TargetRef))
            {
                targets.Add(ResolveRefForFake(mutation.TargetRef, resolvedRefs, operationIndex));
                return targets;
            }

            if (mutation.AnimationNumber.HasValue)
            {
                targets.Add(mutation.AnimationNumber.Value);
                return targets;
            }

            if (mutation.Properties != null)
            {
                object anValue;
                if (mutation.Properties.TryGetValue("an", out anValue) && anValue != null)
                {
                    string refName = anValue as string;
                    if (refName != null && refName.StartsWith("$", StringComparison.Ordinal))
                    {
                        targets.Add(ResolveRefForFake(refName, resolvedRefs, operationIndex));
                    }
                    else
                    {
                        targets.Add(Convert.ToInt32(anValue, System.Globalization.CultureInfo.InvariantCulture));
                    }
                }
            }

            return targets;
        }

        private GraphicsMutationBatchException BatchFailureFor(List<int> applied, int? failedIndex, string phase)
        {
            Exception failure = BatchFailure ?? new InvalidOperationException("Fake batch failure at phase '" + phase + "'.");
            ToolException toolFailure = failure as ToolException;
            ToolErrorCode code = toolFailure != null ? toolFailure.Code : ToolErrorCode.InternalError;
            object details = toolFailure != null ? toolFailure.Details : null;
            return new GraphicsMutationBatchException(applied, failedIndex, phase, code, failure.Message, details);
        }

        public GenieSchema ProbeGenieSchema(string projectName, string genieName)
        {
            return ProbeGenieSchema(projectName, genieName, null);
        }

        public GenieSchema ProbeGenieSchema(string projectName, string genieName, string libraryName)
        {
            CallLog.Add("ProbeGenieSchema");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (ProbeFailure != null)
            {
                throw ProbeFailure;
            }

            GenieSchema schema;
            if (genieName == null || !GenieSchemas.TryGetValue(genieName, out schema))
            {
                return null;
            }

            if (libraryName != null && schema.LibraryName != null
                && !string.Equals(schema.LibraryName, libraryName, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return schema;
        }

        public GenieSchema ProbeGenieSchemaInSourceProject(string sourceProjectName, string libraryName, string genieName)
        {
            CallLog.Add("ProbeGenieSchemaInSourceProject");
            ThrowIfModalDialog();
            // Deliberately no project-mismatch check: cross-project
            // read-only probe (Phase I seam semantics).
            if (ProbeFailure != null)
            {
                throw ProbeFailure;
            }

            GenieSchema schema;
            if (genieName == null || !GenieSchemas.TryGetValue(genieName, out schema))
            {
                return null;
            }

            if (libraryName != null && schema.LibraryName != null
                && !string.Equals(schema.LibraryName, libraryName, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return schema;
        }

        public void CreateGraphicsPage(string projectName, string pageName, string templateProjectName, string templateStyle, string templateName)
        {
            CallLog.Add("CreateGraphicsPage");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (CreatePageFailure != null)
            {
                throw CreatePageFailure;
            }

            ActiveProject = projectName;
            ActivePage = pageName;
            var request = new CreatedGraphicsPageRequest
            {
                ProjectName = projectName,
                PageName = pageName,
                TemplateProjectName = templateProjectName,
                TemplateStyle = templateStyle,
                TemplateName = templateName
            };
            CreatedPages.Add(request);
            if (CreateGraphicsPageHook != null)
            {
                CreateGraphicsPageHook(request);
            }
        }

        public void CopyGraphicsPage(string projectName, string sourcePageName, string targetPageName)
        {
            CallLog.Add("CopyGraphicsPage");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (CopyPageFailure != null)
            {
                throw CopyPageFailure;
            }

            ActiveProject = projectName;
            ActivePage = targetPageName;
            CopiedPages.Add(new CopiedGraphicsPageRequest
            {
                ProjectName = projectName,
                SourcePageName = sourcePageName,
                TargetPageName = targetPageName
            });
            if (CopyGraphicsPageHook != null)
            {
                CopyGraphicsPageHook(projectName, sourcePageName, targetPageName);
            }
        }

        public void CloseGraphicsPage(string projectName, string pageName)
        {
            CallLog.Add("CloseGraphicsPage");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (ClosePageFailure != null)
            {
                throw ClosePageFailure;
            }

            ClosedPages.Add(pageName);
            if (string.Equals(ActivePage, pageName, StringComparison.OrdinalIgnoreCase))
            {
                ActivePage = null;
            }
        }

        /// <summary>Lane provenance reported by the fake preview capture (ticket #16).</summary>
        public string PreviewCaptureSource { get; set; } = "com_thumbnail";

        /// <summary>Media type reported by the fake preview capture, or null (tool sniffs it).</summary>
        public string PreviewMimeType { get; set; }

        public int PreviewWidth { get; set; }

        public int PreviewHeight { get; set; }

        /// <summary>Ticket #60: fake page dimensions / cropped flag (null = unknown).</summary>
        public int? PreviewPageWidth { get; set; }

        public int? PreviewPageHeight { get; set; }

        public bool? PreviewCropped { get; set; }

        /// <summary>When set, CapturePreview throws this after logging the attempt.</summary>
        public Exception PreviewFailure { get; set; }

        public int PreviewCallCount
        {
            get { return CallLog.FindAll(entry => entry == "CapturePreview").Count; }
        }

        /// <summary>Mode passed to the most recent <see cref="CapturePreview"/> call (ticket #25).</summary>
        public string LastPreviewMode { get; set; }

        public PreviewCapture CapturePreview(string projectName, string pageName, string mode)
        {
            CallLog.Add("CapturePreview");
            LastPreviewMode = mode;
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (PreviewFailure != null)
            {
                throw PreviewFailure;
            }

            ActiveProject = projectName;
            ActivePage = pageName;
            return new PreviewCapture
            {
                ImageBytes = PreviewBytes,
                CaptureSource = PreviewCaptureSource,
                MimeType = PreviewMimeType,
                Width = PreviewWidth,
                Height = PreviewHeight,
                PageWidth = PreviewPageWidth,
                PageHeight = PreviewPageHeight,
                Cropped = PreviewCropped
            };
        }

        /// <summary>Optional hook invoked inside ProjectCompile (simulates CtCmp32 side effects such as Errlog.dbf writes).</summary>
        public Action OnProjectCompile { get; set; }

        /// <summary>Force-full flag passed to the most recent <see cref="ProjectCompile(string, bool)"/> call (Issue #82).</summary>
        public bool LastCompileForceFull { get; private set; }

        public CompileReport ProjectCompile(string projectName)
        {
            return ProjectCompile(projectName, false);
        }

        public CompileReport ProjectCompile(string projectName, bool forceFull)
        {
            LastCompileForceFull = forceFull;
            CallLog.Add("ProjectCompile");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (CompileFailure != null)
            {
                throw CompileFailure;
            }

            if (OnProjectCompile != null)
            {
                OnProjectCompile();
            }

            CompileReport report = CompileReportToReturn;
            if (report != null && string.IsNullOrEmpty(report.ProjectName))
            {
                report.ProjectName = projectName;
            }

            return report;
        }

        public void PackProject(string projectName)
        {
            CallLog.Add("PackProject");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (PackFailure != null)
            {
                throw PackFailure;
            }

            PackedProjects.Add(projectName);
        }

        public void ReloadGraphicsPage(string projectName, string pageName)
        {
            CallLog.Add("ReloadGraphicsPage");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (ReloadFailure != null)
            {
                throw ReloadFailure;
            }

            ActiveProject = projectName;
            ActivePage = pageName;
            ReloadedPages.Add(pageName);
        }

        private void ThrowIfModalDialog()
        {
            if (ModalDialog == null)
            {
                return;
            }

            throw new ToolException(
                ToolErrorCode.BuilderModalDialog,
                "Graphics Builder is blocked by a modal dialog (" + (ModalDialog.Title ?? string.Empty) + "): " + (ModalDialog.Text ?? string.Empty),
                new Dictionary<string, object>
                {
                    { "title", ModalDialog.Title },
                    { "text", ModalDialog.Text }
                });
        }

        private void ThrowIfProjectMismatch(string projectName)
        {
            if (OpenProjectOverride == null
                || string.Equals(OpenProjectOverride, projectName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            throw new ToolException(
                ToolErrorCode.BuilderProjectMismatch,
                "Graphics Builder has Project '" + OpenProjectOverride + "' open, not '" + projectName + "'. Attach refused; Builder was left untouched.",
                new Dictionary<string, object>
                {
                    { "expected_project", projectName },
                    { "actual_project", OpenProjectOverride }
                });
        }

        public int ReadPageAppearanceCallCount
        {
            get { return CallLog.FindAll(entry => entry == "ReadPageAppearance").Count; }
        }

        public PageAppearanceInfo ReadPageAppearance(string projectName, string pageName)
        {
            CallLog.Add("ReadPageAppearance");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (ReadPageAppearanceFailure != null)
            {
                throw ReadPageAppearanceFailure;
            }

            return PageAppearanceToReturn;
        }

        /// <summary>When true, SelectProject simulates the Studio-embedded no-op: selection never moves and the fake fails builder_project_mismatch (Issue #82, Probe 3).</summary>
        public bool SelectProjectNoOp { get; set; }

        /// <summary>When set, SelectProject throws this after logging the attempt.</summary>
        public Exception SelectProjectFailure { get; set; }

        /// <summary>Project name passed to the most recent SelectProject call.</summary>
        public string LastSelectProjectName { get; private set; }

        /// <summary>Expected internal name passed to the most recent SelectProject call.</summary>
        public string LastSelectExpectedInternalName { get; private set; }

        public int SelectProjectCallCount
        {
            get { return CallLog.FindAll(entry => entry == "SelectProject").Count; }
        }

        public BuilderProjectSelectionResult SelectProject(string projectName, string expectedInternalName)
        {
            CallLog.Add("SelectProject");
            LastSelectProjectName = projectName;
            LastSelectExpectedInternalName = expectedInternalName;
            ThrowIfModalDialog();
            if (SelectProjectFailure != null)
            {
                throw SelectProjectFailure;
            }

            string previous = ActiveProject;
            if (string.Equals(previous, projectName, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(expectedInternalName)
                    && string.Equals(previous, expectedInternalName, StringComparison.OrdinalIgnoreCase)))
            {
                return new BuilderProjectSelectionResult
                {
                    SelectedProject = projectName,
                    PreviousProject = previous,
                    Switched = false,
                    ProjectSelectedReadback = previous,
                    ExpectedInternalName = expectedInternalName
                };
            }

            if (SelectProjectNoOp)
            {
                throw new ToolException(
                    ToolErrorCode.BuilderProjectMismatch,
                    "Graphics Builder did not switch to Project '" + projectName + "': ProjectSelected still reports '"
                        + (previous ?? "(none)") + "' after ProjectSelect. In Studio-embedded (/e) Graphics Builder, "
                        + "project selection is locked to Citect Studio; close Citect Studio and use a standalone "
                        + "Graphics Builder, then retry select_builder_project.",
                    new Dictionary<string, object>
                    {
                        { "expected_project", projectName },
                        { "expected_internal_name", expectedInternalName },
                        { "actual_project_before", previous },
                        { "actual_project_after", previous },
                        { "actual_project", previous }
                    });
            }

            ActiveProject = projectName;
            return new BuilderProjectSelectionResult
            {
                SelectedProject = projectName,
                PreviousProject = previous,
                Switched = true,
                ProjectSelectedReadback = projectName,
                ExpectedInternalName = expectedInternalName
            };
        }

        public ModalDialogInfo DetectModalDialog()
        {
            return ModalDialog;
        }
    }
}
