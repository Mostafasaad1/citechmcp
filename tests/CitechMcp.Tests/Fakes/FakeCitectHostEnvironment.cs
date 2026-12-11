using System;
using System.Collections.Generic;
using CitechMcp.Core.Seams;

namespace CitechMcp.Tests.Fakes
{
    /// <summary>
    /// Deterministic in-memory <see cref="ICitectHostEnvironment"/> for tests:
    /// configurable resolved paths, registered <b>Projects</b>, and
    /// running-process probe results.
    /// </summary>
    public sealed class FakeCitectHostEnvironment : ICitectHostEnvironment
    {
        public FakeCitectHostEnvironment()
        {
            Projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        public string CitectHome { get; set; }

        public string UserRoot { get; set; }

        public Dictionary<string, string> Projects { get; }

        public bool StudioRunning { get; set; }

        public bool GraphicsBuilderRunning { get; set; }

        public string ResolveCitectHome()
        {
            return CitectHome;
        }

        public string ResolveUserRoot()
        {
            return UserRoot;
        }

        public string ResolveProjectDirectory(string projectName)
        {
            string directory;
            return projectName != null && Projects.TryGetValue(projectName, out directory) ? directory : null;
        }

        public bool IsCitectStudioRunning()
        {
            return StudioRunning;
        }

        public bool IsGraphicsBuilderRunning()
        {
            return GraphicsBuilderRunning;
        }
    }
}
