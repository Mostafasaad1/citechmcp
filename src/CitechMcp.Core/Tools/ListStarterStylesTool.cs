using System.Collections.Generic;
using CitechMcp.Core.Projects;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>list_starter_styles</c>: dynamically discovers installed
    /// <b>Starter Projects</b> (<c>.ctz</c> archives peeked in memory via
    /// <c>ZipArchive</c> with zero temp extraction, plus registered starter
    /// folders through <see cref="Seams.ICitectHostEnvironment"/>) and
    /// groups them into canonical <b>Starter Styles</b>
    /// (<c>situational_awareness</c>, <c>tab_style</c>, <c>classic</c>,
    /// <c>other</c>), gracefully omitting any style with zero installed
    /// starters (ADR-0019 + Spike B addendum).
    /// </summary>
    public static class ListStarterStylesTool
    {
        public const string ToolName = "list_starter_styles";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Discover the installed Starter Styles. Scans installed .ctz Starter Projects (peeking INCLUDE.DBF in memory) and registered starter folders, grouping them into situational_awareness, tab_style, classic, and other (styles with no installed starter are omitted). Each style returns its description, default_starter, starters, default_includes (the default starter's built-in INCLUDE.DBF rows), transitive_includes (DFS-resolved Include chain), and sample_templates. Takes no arguments.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                        }
                    },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new ProjectEngineeringService(context).ListStarterStyles(arguments);
                });
        }
    }
}
