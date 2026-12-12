using System;
using System.IO;
using CitechMcp.Core.Environment;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Default <c>citect.ini</c> path resolution (ticket #37), shared by the
    /// Server Runtime lifecycle lane and Core
    /// <c>configure_computer_setup</c> (ticket #40). Lifted verbatim from the
    /// adapter's former resolver (registry <c>DefaultINIPath</c>,
    /// sibling-<c>Config</c> fallback — the same discovery
    /// <c>VendorReIndexRunner</c> uses) with zero behavior change:
    /// when the user root came from a <c>--user-root</c> /
    /// <c>CITECHMCP_USER_ROOT</c> override
    /// (<see cref="PathResolutionSource.CliOverride"/> /
    /// <see cref="PathResolutionSource.EnvironmentVariable"/>), only the
    /// sibling <c>&lt;dataRoot&gt;\Config\citect.ini</c> is eligible — never
    /// the Windows Registry <c>DefaultIniPath</c>, which belongs to the real
    /// workstation install and must not be mutated by an isolated
    /// (<c>--user-root &lt;temp&gt;\User</c>) server. Without an override,
    /// registry first, then sibling. The registry reader is injectable so
    /// offline tests can prove the isolation on a machine with a real
    /// registry ini.
    /// </summary>
    public static class CitectIniPathResolver
    {
        public static string ResolveDefaultIniPath(ICitectHostEnvironment hostEnvironment)
        {
            return ResolveDefaultIniPath(hostEnvironment, delegate
            {
                var info = new WindowsCitectRegistryReader().GetCitectScadaInfo();
                return info != null ? info.DefaultIniPath : null;
            });
        }

        public static string ResolveDefaultIniPath(
            ICitectHostEnvironment hostEnvironment, Func<string> registryDefaultIniPathProvider)
        {
            ResolvedPath resolvedUserRoot = null;
            try
            {
                resolvedUserRoot = hostEnvironment != null ? hostEnvironment.ResolveUserRootPath() : null;
            }
            catch (Exception)
            {
                resolvedUserRoot = null;
            }

            bool overrideIsolated = resolvedUserRoot != null
                && (resolvedUserRoot.Source == PathResolutionSource.CliOverride
                    || resolvedUserRoot.Source == PathResolutionSource.EnvironmentVariable);
            if (overrideIsolated)
            {
                string overrideSibling = SiblingIniPath(resolvedUserRoot.Path);
                return overrideSibling != null && File.Exists(overrideSibling) ? overrideSibling : null;
            }

            try
            {
                string fromRegistry = registryDefaultIniPathProvider != null
                    ? registryDefaultIniPathProvider()
                    : null;
                if (!string.IsNullOrWhiteSpace(fromRegistry) && File.Exists(fromRegistry))
                {
                    return fromRegistry;
                }
            }
            catch (Exception)
            {
                // Fall through to the sibling-config discovery below.
            }

            try
            {
                string userRoot = resolvedUserRoot != null ? resolvedUserRoot.Path : null;
                if (string.IsNullOrWhiteSpace(userRoot) && hostEnvironment != null)
                {
                    userRoot = hostEnvironment.ResolveUserRoot();
                }

                string sibling = SiblingIniPath(userRoot);
                if (sibling != null && File.Exists(sibling))
                {
                    return sibling;
                }
            }
            catch (Exception)
            {
                // No resolvable ini: the caller reports the preflight blocker.
            }

            return null;
        }

        /// <summary>
        /// Sibling <c>Config\citect.ini</c> beside the user root's parent data
        /// root (<c>&lt;dataRoot&gt;\User</c> → <c>&lt;dataRoot&gt;\Config\citect.ini</c>),
        /// or null when <paramref name="userRoot"/> is blank or has no parent.
        /// </summary>
        public static string SiblingIniPath(string userRoot)
        {
            if (string.IsNullOrWhiteSpace(userRoot))
            {
                return null;
            }

            string dataRoot = Path.GetDirectoryName(
                userRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return dataRoot == null ? null : Path.Combine(dataRoot, "Config", "citect.ini");
        }
    }
}
