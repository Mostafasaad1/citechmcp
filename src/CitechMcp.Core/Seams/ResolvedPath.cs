using System;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// The resolution tier that produced a <see cref="ResolvedPath"/>. The
    /// precedence order is CLI override, then environment variable, then
    /// Windows Registry / Citect configuration, then standard derived
    /// paths, then not found.
    /// </summary>
    public enum PathResolutionSource
    {
        NotFound,
        CliOverride,
        EnvironmentVariable,
        Registry,
        Standard
    }

    public static class PathResolutionSourceExtensions
    {
        /// <summary>Wire string for <see cref="PathResolutionSource"/>: cli, environment, registry, standard, not_found.</summary>
        public static string ToWireString(this PathResolutionSource source)
        {
            switch (source)
            {
                case PathResolutionSource.CliOverride: return "cli";
                case PathResolutionSource.EnvironmentVariable: return "environment";
                case PathResolutionSource.Registry: return "registry";
                case PathResolutionSource.Standard: return "standard";
                case PathResolutionSource.NotFound: return "not_found";
                default: throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown path resolution source.");
            }
        }
    }

    /// <summary>
    /// One resolved host path together with the tier that produced it.
    /// <see cref="Path"/> is null when <see cref="Source"/> is
    /// <see cref="PathResolutionSource.NotFound"/>. <see cref="SourceDetail"/>
    /// records the concrete CLI flag, environment variable, registry value,
    /// or standard-path derivation for diagnostics.
    /// </summary>
    public sealed class ResolvedPath
    {
        public ResolvedPath(string path, PathResolutionSource source, string sourceDetail)
        {
            Path = path;
            Source = source;
            SourceDetail = sourceDetail ?? string.Empty;
        }

        public string Path { get; }

        public PathResolutionSource Source { get; }

        public string SourceDetail { get; }

        public static ResolvedPath NotFound(string sourceDetail = null)
        {
            return new ResolvedPath(null, PathResolutionSource.NotFound, sourceDetail ?? "not found by any resolution tier");
        }
    }
}
