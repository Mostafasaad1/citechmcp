using System;
using System.IO;
using System.Text;

namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// The built-in ISA-101 / Situational Awareness HMI design guide
    /// (ticket #51, ADR-0021): served over MCP as
    /// <c>citech://guides/hmi-design</c> alongside the per-Project
    /// <c>hmi-guidelines</c> resources (<see cref="HmiGuidelines"/>).
    /// The markdown source of truth is
    /// <c>docs/agents/hmi-design-guide.md</c>, embedded into this
    /// assembly via <c>&lt;EmbeddedResource&gt;</c> in
    /// <c>CitechMcp.Core.csproj</c> so the resource works from any
    /// working directory. Zero extra MCP tools.
    /// </summary>
    public static class HmiDesignGuide
    {
        public const string Uri = "citech://guides/hmi-design";
        public const string Name = "CitechMCP HMI Design Guide";
        public const string MimeType = "text/markdown";
        public const string Description = "Built-in ISA-101 / Situational Awareness HMI design guide for authoring Citect SCADA Graphics Pages (canvas/grid, colour tokens, typography, P&ID alignment, Z-order, visual QA).";

        internal const string EmbeddedResourceName = "CitechMcp.Core.HmiDesignGuide.md";

        public static bool IsGuideUri(string uri)
        {
            return uri != null
                && string.Equals(uri.Trim(), Uri, StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryReadContent(out string content)
        {
            content = null;
            try
            {
                using (Stream stream = typeof(HmiDesignGuide).Assembly.GetManifestResourceStream(EmbeddedResourceName))
                {
                    if (stream == null) return false;
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        content = reader.ReadToEnd();
                    }
                }

                return !string.IsNullOrWhiteSpace(content);
            }
            catch
            {
                content = null;
                return false;
            }
        }

        public static string GetContent()
        {
            string content;
            if (!TryReadContent(out content))
            {
                throw new InvalidOperationException(
                    "Built-in HMI design guide embedded resource '" + EmbeddedResourceName + "' is unavailable.");
            }

            return content;
        }
    }
}
