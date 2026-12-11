namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Edge seam over the Windows/Citect host boundary: Citect SCADA 2018
    /// path and project-registry resolution plus running-process probes.
    /// Tests substitute a deterministic fake so 3-tier discovery,
    /// <b>Studio Lockout</b> (triggered by <c>CitectIDE.exe</c> only), and
    /// missing-install errors are exercised without a real installation.
    /// No real registry or process logic lives behind this interface in
    /// the foundation skeleton; a production implementation arrives with
    /// the environment-resolver ticket.
    /// </summary>
    public interface ICitectHostEnvironment
    {
        /// <summary>Resolved Citect SCADA 2018 install root, or null when not found.</summary>
        string ResolveCitectHome();

        /// <summary>Resolved user-data root that contains user <b>Projects</b>, or null when not found.</summary>
        string ResolveUserRoot();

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
    }
}
