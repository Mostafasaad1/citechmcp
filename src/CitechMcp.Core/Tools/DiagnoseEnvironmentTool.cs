using System;
using System.Collections.Generic;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// The <c>diagnose_environment</c> production tool: reports the
    /// resolved Citect SCADA 2018 install and user-data roots with the
    /// source tier that produced each path (cli / environment / registry /
    /// standard), the installed version when discoverable, whether
    /// Citect Studio, Graphics Builder, and Citect Runtime are running,
    /// and the discovered <b>Starter Projects</b>. <b>Studio Lockout</b> is
    /// triggered by Citect Studio only; a running Graphics Builder alone
    /// does not block DBF writes. <b>Runtime Lockout</b> (ticket #19) is
    /// triggered by Citect Runtime only and is reported distinctly via
    /// <c>runtime_running</c>/<c>runtime_lockout_active</c>. Diagnosis
    /// always succeeds as a report — missing installs surface as warnings,
    /// not a tool error.
    /// </summary>
    public static class DiagnoseEnvironmentTool
    {
        public const string ToolName = "diagnose_environment";

        public const string StudioLockoutNote =
            "Studio Lockout is triggered by Citect Studio (CitectIDE.exe) only: configuration-table writes are refused while Studio runs. "
            + "A running Graphics Builder (CtDraw32.exe) alone does not trigger Studio Lockout.";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Diagnose the local Citect SCADA 2018 environment: resolved install and user-data paths with the source tier (cli/environment/registry/standard) for each, "
                + "installed version when discoverable (citect_version), whether Citect Studio (studio_running/studio_lockout_active), Graphics Builder (graphics_builder_running), and Citect Runtime (runtime_running/runtime_lockout_active) are running, and discovered Starter Projects (starter_projects). "
                + "Studio Lockout is triggered by Citect Studio only — a running Graphics Builder alone does not block writes. Runtime Lockout is triggered by Citect Runtime only — configuration-table writes are refused while Runtime runs, while Graphics Builder tools remain available. Takes no arguments.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    { "properties", new Dictionary<string, object>() },
                    { "additionalProperties", false }
                },
                Handle);
        }

        private static ToolResult Handle(ToolContext context, IReadOnlyDictionary<string, object> arguments)
        {
            if (context == null || context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "diagnose_environment requires a host environment, which is not configured.");
            }

            ICitectHostEnvironment host = context.HostEnvironment;
            List<string> warnings = new List<string>();

            ResolvedPath citectHome = host.ResolveCitectHomePath();
            ResolvedPath userRoot = host.ResolveUserRootPath();
            bool studioRunning = host.IsCitectStudioRunning();
            bool graphicsBuilderRunning = host.IsGraphicsBuilderRunning();
            bool runtimeRunning = host.IsCitectRuntimeRunning();

            if (citectHome == null || string.IsNullOrWhiteSpace(citectHome.Path))
            {
                warnings.Add("Citect SCADA 2018 R2 install not found. Set --citect-home or CITECHMCP_CITECT_HOME to override discovery.");
            }

            if (userRoot == null || string.IsNullOrWhiteSpace(userRoot.Path))
            {
                warnings.Add("Citect user-data root not found. Set --user-root or CITECHMCP_USER_ROOT to override discovery.");
            }

            List<object> starters = new List<object>();
            foreach (StarterProject starter in host.DiscoverStarterProjects())
            {
                starters.Add(new Dictionary<string, object>
                {
                    { "name", starter.Name },
                    { "path", starter.FullPath }
                });
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "citect_home", DescribePath(citectHome) },
                { "user_root", DescribePath(userRoot) },
                { "citect_version", host.ResolveCitectVersion() },
                { "studio_running", studioRunning },
                { "graphics_builder_running", graphicsBuilderRunning },
                { "studio_lockout_active", studioRunning },
                { "studio_lockout_note", StudioLockoutNote },
                { "runtime_running", runtimeRunning },
                { "runtime_lockout_active", runtimeRunning },
                { "starter_projects", starters }
            };

            return ToolResult.Success(data, warnings);
        }

        private static Dictionary<string, object> DescribePath(ResolvedPath resolved)
        {
            if (resolved == null)
            {
                return new Dictionary<string, object>
                {
                    { "path", null },
                    { "source", PathResolutionSource.NotFound.ToWireString() },
                    { "source_detail", "host environment returned no resolution" }
                };
            }

            return new Dictionary<string, object>
            {
                { "path", resolved.Path },
                { "source", resolved.Source.ToWireString() },
                { "source_detail", resolved.SourceDetail }
            };
        }
    }
}
