using System;
using System.Collections.Generic;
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
        public FakeGraphicsBuilderBridge()
        {
            PageObjects = new List<GraphicsPageObject>();
            GenieSchemas = new Dictionary<string, GenieSchema>(StringComparer.OrdinalIgnoreCase);
            AppliedMutations = new List<GraphicsPageMutation>();
            PackedProjects = new List<string>();
            ReloadedPages = new List<string>();
            CreatedPages = new List<CreatedGraphicsPageRequest>();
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
            return new List<GraphicsPageObject>(PageObjects);
        }

        public GraphicsPageObject ApplyMutation(string projectName, string pageName, GraphicsPageMutation mutation)
        {
            AppliedMutations.Add(mutation);
            return new GraphicsPageObject
            {
                ProjectName = projectName,
                PageName = pageName,
                AnimationNumber = mutation != null && mutation.AnimationNumber.HasValue ? mutation.AnimationNumber.Value : 42,
                ObjectType = mutation != null ? mutation.Operation : null
            };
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
            CreatedPages.Add(new CreatedGraphicsPageRequest
            {
                ProjectName = projectName,
                PageName = pageName,
                TemplateProjectName = templateProjectName,
                TemplateStyle = templateStyle,
                TemplateName = templateName
            });
        }

        public byte[] CapturePreview(string projectName, string pageName)
        {
            return PreviewBytes;
        }

        public CompileReport ProjectCompile(string projectName)
        {
            CallLog.Add("ProjectCompile");
            ThrowIfModalDialog();
            ThrowIfProjectMismatch(projectName);
            if (CompileFailure != null)
            {
                throw CompileFailure;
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

        public ModalDialogInfo DetectModalDialog()
        {
            return ModalDialog;
        }
    }
}
