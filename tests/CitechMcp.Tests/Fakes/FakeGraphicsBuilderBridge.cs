using System;
using System.Collections.Generic;
using CitechMcp.Core.Seams;

namespace CitechMcp.Tests.Fakes
{
    /// <summary>
    /// Deterministic in-memory <see cref="IGraphicsBuilderBridge"/> for
    /// offline tests: simulated active <b>Project</b>/<b>Graphics Page</b>,
    /// page objects, a modal popup, <b>Genie</b> schemas, preview bytes,
    /// and <b>Compile Diagnostics</b>.
    /// </summary>
    public sealed class FakeGraphicsBuilderBridge : IGraphicsBuilderBridge
    {
        public FakeGraphicsBuilderBridge()
        {
            PageObjects = new List<GraphicsPageObject>();
            GenieSchemas = new Dictionary<string, GenieSchema>(StringComparer.OrdinalIgnoreCase);
            AppliedMutations = new List<GraphicsPageMutation>();
            PackedProjects = new List<string>();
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

        public byte[] PreviewBytes { get; set; }

        public CompileReport CompileReportToReturn { get; set; }

        public ModalDialogInfo ModalDialog { get; set; }

        public void AttachOrLaunch(string projectName)
        {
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
            GenieSchema schema;
            return genieName != null && GenieSchemas.TryGetValue(genieName, out schema) ? schema : null;
        }

        public byte[] CapturePreview(string projectName, string pageName)
        {
            return PreviewBytes;
        }

        public CompileReport ProjectCompile(string projectName)
        {
            CompileReport report = CompileReportToReturn;
            if (report != null && string.IsNullOrEmpty(report.ProjectName))
            {
                report.ProjectName = projectName;
            }

            return report;
        }

        public void PackProject(string projectName)
        {
            PackedProjects.Add(projectName);
        }

        public ModalDialogInfo DetectModalDialog()
        {
            return ModalDialog;
        }
    }
}
