using System.Collections.Generic;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Edge seam over the Windows/Citect host boundary: Citect SCADA 2018
    /// path and project-registry resolution plus running-process probes.
    /// Tests substitute a deterministic fake so 3-tier discovery,
    /// <b>Studio Lockout</b> (triggered by <c>CitectIDE.exe</c> only), and
    /// missing-install errors are exercised without a real installation.
    /// The production implementation is
    /// <c>CitechMcp.Core.Environment.CitectHostEnvironment</c>.
    /// </summary>
    public interface ICitectHostEnvironment
    {
        /// <summary>Resolved Citect SCADA 2018 install root, or null when not found.</summary>
        string ResolveCitectHome();

        /// <summary>Resolved Citect SCADA 2018 install root with its resolution tier, or a not-found result.</summary>
        ResolvedPath ResolveCitectHomePath();

        /// <summary>Resolved user-data root that contains user <b>Projects</b>, or null when not found.</summary>
        string ResolveUserRoot();

        /// <summary>Resolved user-data root with its resolution tier, or a not-found result.</summary>
        ResolvedPath ResolveUserRootPath();

        /// <summary>Discovered <b>Starter Projects</b> (<c>.ctz</c> archives) beside the user-data root.</summary>
        IReadOnlyList<StarterProject> DiscoverStarterProjects();

        /// <summary>Installed Citect SCADA version when discoverable (for example <c>8.20.0000</c>), otherwise null.</summary>
        string ResolveCitectVersion();

        /// <summary>
        /// Directory of the registered <b>Project</b> named
        /// <paramref name="projectName"/>, or null when no such
        /// <b>Project</b> is registered.
        /// </summary>
        string ResolveProjectDirectory(string projectName);

        /// <summary>True while Citect Studio (<c>CitectIDE.exe</c>) is running. This alone triggers Studio Lockout.</summary>
        bool IsCitectStudioRunning();

        /// <summary>True while Graphics Builder (<c>CtDraw32.exe</c>) is running. This alone does not trigger Studio Lockout.</summary>
        bool IsGraphicsBuilderRunning();

        /// <summary>True while Citect Runtime (<c>Citect32.exe</c>) is running. This alone triggers Runtime Lockout for Core DBF writes (ticket #19).</summary>
        bool IsCitectRuntimeRunning();
    }
}
