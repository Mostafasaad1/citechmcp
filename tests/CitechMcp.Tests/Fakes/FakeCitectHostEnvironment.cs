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

        public PathResolutionSource CitectHomeSource { get; set; } = PathResolutionSource.Registry;

        public string CitectHomeSourceDetail { get; set; } = "fake registry";

        public PathResolutionSource UserRootSource { get; set; } = PathResolutionSource.Registry;

        public string UserRootSourceDetail { get; set; } = "fake registry";

        public List<StarterProject> Starters { get; } = new List<StarterProject>();

        public string CitectVersion { get; set; }

        public Dictionary<string, string> Projects { get; }

        public bool StudioRunning { get; set; }

        /// <summary>Ticket #61: when true, the running Studio is only the
        /// Graphics Builder's Project Editor companion (parent CtDraw32), so
        /// IsCitectStudioRunningOutsideGraphicsBuilder() returns false.</summary>
        public bool StudioIsGraphicsBuilderCompanion { get; set; }

        public bool GraphicsBuilderRunning { get; set; }

        public bool RuntimeRunning { get; set; }

        public string ResolveCitectHome()
        {
            return CitectHome;
        }

        public ResolvedPath ResolveCitectHomePath()
        {
            return CitectHome == null
                ? ResolvedPath.NotFound("fake: no Citect home configured")
                : new ResolvedPath(CitectHome, CitectHomeSource, CitectHomeSourceDetail);
        }

        public string ResolveUserRoot()
        {
            return UserRoot;
        }

        public ResolvedPath ResolveUserRootPath()
        {
            return UserRoot == null
                ? ResolvedPath.NotFound("fake: no user root configured")
                : new ResolvedPath(UserRoot, UserRootSource, UserRootSourceDetail);
        }

        public IReadOnlyList<StarterProject> DiscoverStarterProjects()
        {
            return new List<StarterProject>(Starters);
        }

        public string ResolveCitectVersion()
        {
            return CitectVersion;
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

        public bool IsCitectStudioRunningOutsideGraphicsBuilder()
        {
            return StudioRunning && !StudioIsGraphicsBuilderCompanion;
        }

        public bool IsGraphicsBuilderRunning()
        {
            return GraphicsBuilderRunning;
        }

        public bool IsCitectRuntimeRunning()
        {
            return RuntimeRunning;
        }
    }
}
