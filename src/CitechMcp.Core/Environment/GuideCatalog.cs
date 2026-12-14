using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// One built-in modular Guide Resource (issue #58, ADR-0022): stable
    /// MCP URI, slug, display metadata, and the embedded markdown that
    /// backs it. Pure Core logic — the stdio transport just forwards
    /// <see cref="GetContent"/> output as a <c>text/markdown</c> resource.
    /// </summary>
    public sealed class GuideDefinition
    {
        public GuideDefinition(string uri, string slug, string name, string mimeType, string description, string embeddedResourceName)
        {
            Uri = uri;
            Slug = slug;
            Name = name;
            MimeType = mimeType;
            Description = description;
            EmbeddedResourceName = embeddedResourceName;
        }

        public string Uri { get; private set; }

        public string Slug { get; private set; }

        public string Name { get; private set; }

        public string MimeType { get; private set; }

        public string Description { get; private set; }

        public string EmbeddedResourceName { get; private set; }

        public bool TryReadContent(out string content)
        {
            content = null;
            try
            {
                using (Stream stream = typeof(GuideDefinition).Assembly.GetManifestResourceStream(EmbeddedResourceName))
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

        public string GetContent()
        {
            string content;
            if (!TryReadContent(out content))
            {
                throw new InvalidOperationException(
                    "Built-in guide embedded resource '" + EmbeddedResourceName + "' (" + Uri + ") is unavailable.");
            }

            return content;
        }
    }

    /// <summary>
    /// The modular 5+1 Guide Resource Library (issue #58, ADR-0022):
    /// <c>citech://guides/hmi-design</c> is the backwards-compatible thin
    /// router/index, plus five focused guides (scada-bootstrap,
    /// hmi-layout-theme, pid-graphics, instrumentation-trends-alarms,
    /// visual-qa), plus the machine-readable <c>theme.json</c> palette
    /// (issue #64, ADR-0023) served as <c>application/json</c>. Single
    /// source of truth for the markdown guides is
    /// <c>docs/agents/guides/*.md</c>, embedded via
    /// <c>&lt;EmbeddedResource&gt;</c> in <c>CitechMcp.Core.csproj</c>;
    /// the repo Skill Playbooks under <c>skills/citech-*/</c> are
    /// procedural companions (not verbatim copies) checked by semantic
    /// consistency tests (issue #66). Zero extra MCP tools.
    /// </summary>
    public static class GuideCatalog
    {
        public const string IndexUri = "citech://guides/hmi-design";
        public const string MimeType = "text/markdown";

        private static readonly GuideDefinition[] Guides =
        {
            new GuideDefinition(
                IndexUri,
                "hmi-design",
                "CitechMCP HMI Design Guide",
                MimeType,
                "Thin router/index for the modular CitechMCP guide library: when to read each focused guide, per-Project hmi-guidelines.md override precedence, and the quick ISA-101 rules.",
                "CitechMcp.Core.Guides.Index.md"),
            new GuideDefinition(
                "citech://guides/scada-bootstrap",
                "scada-bootstrap",
                "CitechMCP SCADA Bootstrap Guide",
                MimeType,
                "Bootstrap a Citect SCADA Project: Starter Styles, standalone Cluster1 topology, MODNET30 driver with CDAB 32-bit float word order (40001 first holding register), Equipment and Variable Tags, Alarm Categories, Trend Tags, Cicode, logical button fonts, startup page, pack/compile, standard.blank dark-page creation, and Computer Setup.",
                "CitechMcp.Core.Guides.ScadaBootstrap.md"),
            new GuideDefinition(
                "citech://guides/hmi-layout-theme",
                "hmi-layout-theme",
                "CitechMCP HMI Layout & Theme Guide",
                MimeType,
                "True 1920x1080 canvas coordinates vs 125% DPI scaling, exact 8px/24px grid (x: 24..1896, y: 24..1056) with 72px header/56px footer bands and 12-column archetypes, 3 theme.json palettes (isa101_dark, isa101_light, vivid_dark), Probe-1 text_align centering (width + ExtentX-X + PositionAt), no effect_3d on dark themes, ISA-101 L1-L3 hierarchy, safe START/STOP controls, and WCAG contrast rules.",
                "CitechMcp.Core.Guides.HmiLayoutTheme.md"),
            new GuideDefinition(
                "citech://guides/pid-graphics",
                "pid-graphics",
                "CitechMCP P&ID Graphics Guide",
                MimeType,
                "Library Symbol discovery, anchor top_left placement returning rendered bounds, aspect-preserving scaling, PolyLineV2 (place_polygon closed:false) static colored runs (static Pipe renders (0,0,0) black; place_pipe only with dynamic fill_color_animation), closed place_polygon fills, Symbol Sets, tank fill_level, Z-order, and single-batch $ref authoring.",
                "CitechMcp.Core.Guides.PidGraphics.md"),
            new GuideDefinition(
                "citech://guides/instrumentation-trends-alarms",
                "instrumentation-trends-alarms",
                "CitechMCP Instrumentation, Trends & Alarms Guide",
                MimeType,
                "Muted static arc geometry (clockwise from 12 o'clock, no permanent red), live ISA-101 linear analog MovementHorizontal pointers with SP tick and PV/SP/deviation (Rotation does not move on PolyLineV2), full-width live Trend Objects bound to TREND.DBF Trend Tags (pen_1..pen_4), interactive setpoint sliders, and ISA-18.2 alarm priority shapes with data-quality cues.",
                "CitechMcp.Core.Guides.InstrumentationTrendsAlarms.md"),
            new GuideDefinition(
                "citech://guides/visual-qa",
                "visual-qa",
                "CitechMCP Visual QA Guide",
                MimeType,
                "inspect_graphics_page LayoutDiagnostics v2 (object_overlaps, text_overlaps, occupancy_coverage_pct, card_emptiness, pipe_endpoints_unattached, off_palette_colors, contrast_issues, out_of_bounds, clipped_objects) with remediation, the 10-criterion 20-Point Design Acceptance Rubric (ship >= 16/20, zero 0 scores) and Independent Visual Review, uncropped preview_graphics_page(mode: full), Graphics Builder vs live Runtime differences, and the mandatory 2-state verification loop.",
                "CitechMcp.Core.Guides.VisualQa.md"),
            new GuideDefinition(
                "citech://guides/theme.json",
                "theme.json",
                "CitechMCP Theme Palette (theme.json)",
                "application/json",
                "Machine-readable theme.json palettes (isa101_dark, isa101_light, vivid_dark): exact hex tokens for surfaces, text, equipment, ISA-18.2 alarms and trend pens, WCAG minimums, and the default theme. Single source of truth parsed by ThemeCatalog for LayoutDiagnosticsAnalyzer off-palette and contrast checks.",
                "CitechMcp.Core.Guides.theme.json")
        };

        public static IReadOnlyList<GuideDefinition> All
        {
            get { return Guides; }
        }

        public static bool IsGuideUri(string uri)
        {
            GuideDefinition ignored;
            return TryGetByUri(uri, out ignored);
        }

        public static bool TryGetByUri(string uri, out GuideDefinition guide)
        {
            guide = null;
            if (string.IsNullOrWhiteSpace(uri)) return false;

            string trimmed = uri.Trim();
            foreach (GuideDefinition candidate in Guides)
            {
                if (string.Equals(trimmed, candidate.Uri, StringComparison.OrdinalIgnoreCase))
                {
                    guide = candidate;
                    return true;
                }
            }

            return false;
        }

        public static bool TryReadContent(string uri, out string content)
        {
            GuideDefinition guide;
            if (!TryGetByUri(uri, out guide))
            {
                content = null;
                return false;
            }

            return guide.TryReadContent(out content);
        }

        public static string GetContent(string uri)
        {
            GuideDefinition guide;
            if (!TryGetByUri(uri, out guide))
            {
                throw new InvalidOperationException(
                    "Unknown built-in guide URI '" + (uri ?? string.Empty) + "'. Advertised guides: " + JoinUris() + ".");
            }

            return guide.GetContent();
        }

        private static string JoinUris()
        {
            var uris = new List<string>();
            foreach (GuideDefinition guide in Guides) uris.Add(guide.Uri);
            return string.Join(", ", uris.ToArray());
        }
    }
}
