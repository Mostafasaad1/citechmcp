using System;

namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// Backwards-compatible facade for the built-in HMI design guide
    /// (ticket #51, ADR-0021; modularised by issue #58, ADR-0022).
    /// <c>citech://guides/hmi-design</c> is now the thin router/index of
    /// the modular <see cref="GuideCatalog"/> library; this class keeps
    /// the original Uri/Name/MimeType surface and delegates content reads
    /// to the catalog index guide so existing callers keep working.
    /// The markdown source of truth is
    /// <c>docs/agents/guides/index.md</c> (with
    /// <c>docs/agents/hmi-design-guide.md</c> kept as a clean pointer).
    /// Zero extra MCP tools.
    /// </summary>
    public static class HmiDesignGuide
    {
        public const string Uri = GuideCatalog.IndexUri;
        public const string Name = "CitechMCP HMI Design Guide";
        public const string MimeType = GuideCatalog.MimeType;
        public const string Description = "Thin router/index for the modular CitechMCP guide library: when to read each focused guide, per-Project hmi-guidelines.md override precedence, and the quick ISA-101 rules.";

        internal const string EmbeddedResourceName = "CitechMcp.Core.Guides.Index.md";

        public static bool IsGuideUri(string uri)
        {
            return uri != null
                && string.Equals(uri.Trim(), Uri, StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryReadContent(out string content)
        {
            return GuideCatalog.TryReadContent(Uri, out content);
        }

        public static string GetContent()
        {
            return GuideCatalog.GetContent(Uri);
        }
    }
}
