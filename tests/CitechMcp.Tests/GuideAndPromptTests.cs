using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Issue #66 (V3.4): contradiction-free Reference Guides (7 embedded
    /// resources incl. theme.json), 5 MCP Prompts (incl. layout_grid),
    /// and procedural Skill Playbooks checked by semantic consistency
    /// (valid URIs, valid theme.json hex tokens, zero banned factual
    /// errors) instead of the old verbatim guide mirror. Offline only.
    /// Tool count must stay exactly 66.
    /// </summary>
    public sealed class GuideCatalogTests
    {
        [Fact]
        public void AllExposesSevenGuidesWithStableIdentity()
        {
            Assert.Equal(7, GuideCatalog.All.Count);

            string[] expectedUris =
            {
                "citech://guides/hmi-design",
                "citech://guides/scada-bootstrap",
                "citech://guides/hmi-layout-theme",
                "citech://guides/pid-graphics",
                "citech://guides/instrumentation-trends-alarms",
                "citech://guides/visual-qa",
                "citech://guides/theme.json"
            };
            string[] expectedSlugs =
            {
                "hmi-design",
                "scada-bootstrap",
                "hmi-layout-theme",
                "pid-graphics",
                "instrumentation-trends-alarms",
                "visual-qa",
                "theme.json"
            };
            string[] expectedMimeTypes =
            {
                "text/markdown",
                "text/markdown",
                "text/markdown",
                "text/markdown",
                "text/markdown",
                "text/markdown",
                "application/json"
            };

            for (int i = 0; i < expectedUris.Length; i++)
            {
                GuideDefinition guide = GuideCatalog.All[i];
                Assert.Equal(expectedUris[i], guide.Uri);
                Assert.Equal(expectedSlugs[i], guide.Slug);
                Assert.False(string.IsNullOrWhiteSpace(guide.Name));
                Assert.Equal(expectedMimeTypes[i], guide.MimeType);
                Assert.False(string.IsNullOrWhiteSpace(guide.Description));
                Assert.False(string.IsNullOrWhiteSpace(guide.EmbeddedResourceName));
            }

            Assert.Equal(expectedUris.Length, GuideCatalog.All.Select(g => g.Uri).Distinct().Count());
        }

        [Fact]
        public void EveryGuideIsReadableAndNonEmpty()
        {
            foreach (GuideDefinition guide in GuideCatalog.All)
            {
                string content;
                Assert.True(guide.TryReadContent(out content), "Guide unreadable: " + guide.Uri);
                Assert.False(string.IsNullOrWhiteSpace(content));
                Assert.Equal(content, guide.GetContent());
                Assert.Equal(content, GuideCatalog.GetContent(guide.Uri));

                GuideDefinition byUri;
                Assert.True(GuideCatalog.TryGetByUri(guide.Uri, out byUri));
                Assert.Same(guide, byUri);
                Assert.True(GuideCatalog.IsGuideUri(guide.Uri));
                Assert.True(GuideCatalog.IsGuideUri(" " + guide.Uri + " "));
            }
        }

        [Fact]
        public void UnknownGuideUriIsNotResolved()
        {
            GuideDefinition guide;
            Assert.False(GuideCatalog.TryGetByUri("citech://guides/nope", out guide));
            Assert.Null(guide);
            Assert.False(GuideCatalog.IsGuideUri("citech://guides/nope"));
            Assert.False(GuideCatalog.IsGuideUri("citech://projects/ProjA/hmi-guidelines"));
            Assert.False(GuideCatalog.IsGuideUri(null));
            Assert.False(GuideCatalog.IsGuideUri(""));

            string content;
            Assert.False(GuideCatalog.TryReadContent("citech://guides/nope", out content));
            Assert.Null(content);
        }

        [Fact]
        public void HmiDesignGuideDelegatesToIndexGuide()
        {
            GuideDefinition index;
            Assert.True(GuideCatalog.TryGetByUri(HmiDesignGuide.Uri, out index));
            Assert.Equal("hmi-design", index.Slug);
            Assert.Equal(HmiDesignGuide.Name, index.Name);
            Assert.Equal(HmiDesignGuide.MimeType, index.MimeType);
            Assert.Equal(index.GetContent(), HmiDesignGuide.GetContent());

            string viaLegacy;
            Assert.True(HmiDesignGuide.TryReadContent(out viaLegacy));
            Assert.Equal(index.GetContent(), viaLegacy);
            Assert.True(HmiDesignGuide.IsGuideUri(HmiDesignGuide.Uri));
            Assert.False(HmiDesignGuide.IsGuideUri("citech://guides/scada-bootstrap"));
        }

        [Fact]
        public void IndexIsThinRouterNamingAllFiveGuidesThemeAndOverridePrecedence()
        {
            string index = GuideCatalog.GetContent("citech://guides/hmi-design");
            Assert.Contains("citech://guides/scada-bootstrap", index);
            Assert.Contains("citech://guides/hmi-layout-theme", index);
            Assert.Contains("citech://guides/pid-graphics", index);
            Assert.Contains("citech://guides/instrumentation-trends-alarms", index);
            Assert.Contains("citech://guides/visual-qa", index);
            Assert.Contains("citech://guides/theme.json", index);
            Assert.Contains("application/json", index);
            Assert.Contains("layout_grid", index);
            Assert.Contains("bootstrap_scada_project", index);
            Assert.Contains("design_hmi_page", index);
            Assert.Contains("wire_pid_and_animations", index);
            Assert.Contains("qa_graphics_page", index);
            Assert.Contains("isa101_dark", index);
            Assert.Contains("isa101_light", index);
            Assert.Contains("vivid_dark", index);
            Assert.Contains("hmi-guidelines.md", index);
            Assert.Contains("citech://projects/{project_name}/hmi-guidelines", index);
            Assert.Contains("override", index);
            Assert.Contains("ISA-101", index);
        }

        [Theory]
        [InlineData("citech://guides/scada-bootstrap", "list_starter_styles")]
        [InlineData("citech://guides/scada-bootstrap", "situational_awareness")]
        [InlineData("citech://guides/scada-bootstrap", "tab_style")]
        [InlineData("citech://guides/scada-bootstrap", "create_project")]
        [InlineData("citech://guides/scada-bootstrap", "Cluster1")]
        [InlineData("citech://guides/scada-bootstrap", "IO Server")]
        [InlineData("citech://guides/scada-bootstrap", "Alarm Server")]
        [InlineData("citech://guides/scada-bootstrap", "Trend Server")]
        [InlineData("citech://guides/scada-bootstrap", "Report Server")]
        [InlineData("citech://guides/scada-bootstrap", "MODNET30")]
        [InlineData("citech://guides/scada-bootstrap", "CDAB")]
        [InlineData("citech://guides/scada-bootstrap", "word-order")]
        [InlineData("citech://guides/scada-bootstrap", "byte order")]
        [InlineData("citech://guides/scada-bootstrap", "00001")]
        [InlineData("citech://guides/scada-bootstrap", "40001")]
        [InlineData("citech://guides/scada-bootstrap", "40003")]
        [InlineData("citech://guides/scada-bootstrap", "Equipment")]
        [InlineData("citech://guides/scada-bootstrap", "Variable Tags")]
        [InlineData("citech://guides/scada-bootstrap", "Alarm Categories")]
        [InlineData("citech://guides/scada-bootstrap", "TREND.DBF")]
        [InlineData("citech://guides/scada-bootstrap", "Trend Tags")]
        [InlineData("citech://guides/scada-bootstrap", "Cicode")]
        [InlineData("citech://guides/scada-bootstrap", "PGBUTTON.FONT")]
        [InlineData("citech://guides/scada-bootstrap", "PGBUTTON.DBF")]
        [InlineData("citech://guides/scada-bootstrap", "fonts.DBF")]
        [InlineData("citech://guides/scada-bootstrap", "SA_Button")]
        [InlineData("citech://guides/scada-bootstrap", "create_graphics_page(set_as_startup: true)")]
        [InlineData("citech://guides/scada-bootstrap", "Studio Lockout")]
        [InlineData("citech://guides/scada-bootstrap", "Runtime Lockout")]
        [InlineData("citech://guides/scada-bootstrap", "bulk_upsert_parameters")]
        [InlineData("citech://guides/scada-bootstrap", "Page/Startup")]
        [InlineData("citech://guides/scada-bootstrap", "MultiMonitors/StartupPageScreen1")]
        [InlineData("citech://guides/scada-bootstrap", "pack_project")]
        [InlineData("citech://guides/scada-bootstrap", "compile_project")]
        [InlineData("citech://guides/scada-bootstrap", "pg*.dbf")]
        [InlineData("citech://guides/scada-bootstrap", "19")]
        [InlineData("citech://guides/scada-bootstrap", "configure_computer_setup")]
        [InlineData("citech://guides/scada-bootstrap", "standard.blank")]
        [InlineData("citech://guides/scada-bootstrap", "PageNew(\"Include\",\"Standard\",\"blank\"")]
        [InlineData("citech://guides/scada-bootstrap", "background_color: \"#0F172A\"")]
        [InlineData("citech://guides/scada-bootstrap", "situational_awareness.blank@-HD1080")]
        [InlineData("citech://guides/hmi-layout-theme", "1920x1080")]
        [InlineData("citech://guides/hmi-layout-theme", "1536x864")]
        [InlineData("citech://guides/hmi-layout-theme", "125%")]
        [InlineData("citech://guides/hmi-layout-theme", "0.8x")]
        [InlineData("citech://guides/hmi-layout-theme", "x: 24..1896")]
        [InlineData("citech://guides/hmi-layout-theme", "y: 24..1056")]
        [InlineData("citech://guides/hmi-layout-theme", "8px")]
        [InlineData("citech://guides/hmi-layout-theme", "16px")]
        [InlineData("citech://guides/hmi-layout-theme", "24px")]
        [InlineData("citech://guides/hmi-layout-theme", "citech://guides/theme.json")]
        [InlineData("citech://guides/hmi-layout-theme", "isa101_dark")]
        [InlineData("citech://guides/hmi-layout-theme", "isa101_light")]
        [InlineData("citech://guides/hmi-layout-theme", "vivid_dark")]
        [InlineData("citech://guides/hmi-layout-theme", "#0F172A")]
        [InlineData("citech://guides/hmi-layout-theme", "#1E293B")]
        [InlineData("citech://guides/hmi-layout-theme", "#334155")]
        [InlineData("citech://guides/hmi-layout-theme", "#475569")]
        [InlineData("citech://guides/hmi-layout-theme", "#F8FAFC")]
        [InlineData("citech://guides/hmi-layout-theme", "#94A3B8")]
        [InlineData("citech://guides/hmi-layout-theme", "#D4D8DC")]
        [InlineData("citech://guides/hmi-layout-theme", "#E5E9EC")]
        [InlineData("citech://guides/hmi-layout-theme", "#9AA3AB")]
        [InlineData("citech://guides/hmi-layout-theme", "#DC2626")]
        [InlineData("citech://guides/hmi-layout-theme", "#F59E0B")]
        [InlineData("citech://guides/hmi-layout-theme", "#FACC15")]
        [InlineData("citech://guides/hmi-layout-theme", "#38BDF8")]
        [InlineData("citech://guides/hmi-layout-theme", "#22C55E")]
        [InlineData("citech://guides/hmi-layout-theme", "#06B6D4")]
        [InlineData("citech://guides/hmi-layout-theme", "#0E7490")]
        [InlineData("citech://guides/hmi-layout-theme", "72px Header Bar")]
        [InlineData("citech://guides/hmi-layout-theme", "y=24..96")]
        [InlineData("citech://guides/hmi-layout-theme", "56px Footer Bar")]
        [InlineData("citech://guides/hmi-layout-theme", "y=1000..1056")]
        [InlineData("citech://guides/hmi-layout-theme", "y=112..984")]
        [InlineData("citech://guides/hmi-layout-theme", "Overview")]
        [InlineData("citech://guides/hmi-layout-theme", "Faceplate")]
        [InlineData("citech://guides/hmi-layout-theme", "Segoe UI")]
        [InlineData("citech://guides/hmi-layout-theme", "###.#")]
        [InlineData("citech://guides/hmi-layout-theme", "ExtentX-X")]
        [InlineData("citech://guides/hmi-layout-theme", "PositionAt")]
        [InlineData("citech://guides/hmi-layout-theme", "text_align: \"center\"")]
        [InlineData("citech://guides/hmi-layout-theme", "text_align: \"right\"")]
        [InlineData("citech://guides/hmi-layout-theme", "effect_3d")]
        [InlineData("citech://guides/hmi-layout-theme", "SquareV3")]
        [InlineData("citech://guides/hmi-layout-theme", "fill_color: \"#334155\"")]
        [InlineData("citech://guides/hmi-layout-theme", "line_color: \"#475569\"")]
        [InlineData("citech://guides/hmi-layout-theme", "corner_radius: 6")]
        [InlineData("citech://guides/hmi-layout-theme", "SA_Button")]
        [InlineData("citech://guides/hmi-layout-theme", "fonts.DBF")]
        [InlineData("citech://guides/hmi-layout-theme", "TOGGLE BURNER")]
        [InlineData("citech://guides/hmi-layout-theme", "START")]
        [InlineData("citech://guides/hmi-layout-theme", "STOP")]
        [InlineData("citech://guides/hmi-layout-theme", "4.5:1")]
        [InlineData("citech://guides/pid-graphics", "search_graphics_library")]
        [InlineData("citech://guides/pid-graphics", "situational_awareness.blank@-HD1080")]
        [InlineData("citech://guides/pid-graphics", "standard.blank")]
        [InlineData("citech://guides/pid-graphics", "scale_x")]
        [InlineData("citech://guides/pid-graphics", "scale_y")]
        [InlineData("citech://guides/pid-graphics", "inspect_graphics_page")]
        [InlineData("citech://guides/pid-graphics", "place_pipe")]
        [InlineData("citech://guides/pid-graphics", "place_polygon(closed: false)")]
        [InlineData("citech://guides/pid-graphics", "PolyLineV2")]
        [InlineData("citech://guides/pid-graphics", "(0,0,0)")]
        [InlineData("citech://guides/pid-graphics", "fill_color_animation")]
        [InlineData("citech://guides/pid-graphics", "anchor: \"top_left\"")]
        [InlineData("citech://guides/pid-graphics", "bounds:")]
        [InlineData("citech://guides/pid-graphics", "pipe_endpoints_unattached")]
        [InlineData("citech://guides/pid-graphics", "on_off")]
        [InlineData("citech://guides/pid-graphics", "multistate")]
        [InlineData("citech://guides/pid-graphics", "fill_level")]
        [InlineData("citech://guides/pid-graphics", "group_objects")]
        [InlineData("citech://guides/pid-graphics", "import_image")]
        [InlineData("citech://guides/pid-graphics", ".bmp")]
        [InlineData("citech://guides/pid-graphics", ".jpg")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "CircleV2")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "ellipse_style: \"arc\"")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "clockwise from 12 o'clock")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "270°..90°")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "MovementHorizontal")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "PropertiesTransformationPut")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "Rotation")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "place_trend")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "Tr_SteamPressure")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "SB_SteamPressure")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "TREND.DBF")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "1..32767")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "pixels_per_sample")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "1..32")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "SAMPLEPER")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "pen_1")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "slider.horizontal")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "display_states")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "fill_color_animation")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "#DC2626")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "#C084FC")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "unacknowledged")]
        [InlineData("citech://guides/instrumentation-trends-alarms", "acknowledged")]
        [InlineData("citech://guides/visual-qa", "layout_diagnostics")]
        [InlineData("citech://guides/visual-qa", "canvas_coverage_pct")]
        [InlineData("citech://guides/visual-qa", "occupancy_coverage_pct")]
        [InlineData("citech://guides/visual-qa", "card_emptiness")]
        [InlineData("citech://guides/visual-qa", "object_overlaps")]
        [InlineData("citech://guides/visual-qa", "text_overlaps")]
        [InlineData("citech://guides/visual-qa", "pipe_endpoints_unattached")]
        [InlineData("citech://guides/visual-qa", "off_palette_colors")]
        [InlineData("citech://guides/visual-qa", "contrast_issues")]
        [InlineData("citech://guides/visual-qa", "out_of_bounds")]
        [InlineData("citech://guides/visual-qa", "clipped_objects")]
        [InlineData("citech://guides/visual-qa", "preview_graphics_page(mode: \"full\")")]
        [InlineData("citech://guides/visual-qa", "Graphics Builder")]
        [InlineData("citech://guides/visual-qa", "Runtime")]
        [InlineData("citech://guides/visual-qa", "20-Point")]
        [InlineData("citech://guides/visual-qa", ">= 16/20")]
        [InlineData("citech://guides/visual-qa", "Independent Visual Review")]
        public void GuideContentCarriesRequiredTokens(string uri, string token)
        {
            string content = GuideCatalog.GetContent(uri);
            Assert.Contains(token, content);
        }

        [Fact]
        public void UnionOfGuidesCoversLegacyMonolithTokensWithoutPrintfFormat()
        {
            string union = string.Join("\n", GuideCatalog.All.Select(g => g.GetContent()).ToArray());
            Assert.Contains("PGBUTTON.DBF", union);
            Assert.Contains("fonts.DBF", union);
            Assert.Contains("SA_Button", union);
            Assert.Contains("###.#", union);
            Assert.DoesNotContain("%.1f", union);
            Assert.DoesNotContain("tickets #53/#54", union);
        }

        [Fact]
        public void ToolCountStays66()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(66, registry.Definitions.Count);
        }
    }

    public sealed class McpPromptCatalogTests
    {
        [Fact]
        public void AllExposesFivePromptsWithExpectedArguments()
        {
            Assert.Equal(5, McpPromptCatalog.All.Count);
            Assert.Equal(
                new[] { "bootstrap_scada_project", "design_hmi_page", "layout_grid", "wire_pid_and_animations", "qa_graphics_page" },
                McpPromptCatalog.All.Select(p => p.Name).ToArray());

            AssertArguments("bootstrap_scada_project", "project_name", "starter_style", "plc_protocol");
            AssertArguments("design_hmi_page", "project_name", "page_name", "theme", "process_domain");
            AssertArguments("layout_grid", "archetype", "theme", "card_count");
            AssertArguments("wire_pid_and_animations", "project_name", "page_name");
            AssertArguments("qa_graphics_page", "project_name", "page_name");

            foreach (McpPromptDefinition prompt in McpPromptCatalog.All)
            {
                Assert.False(string.IsNullOrWhiteSpace(prompt.Description));
                foreach (McpPromptArgumentDefinition arg in prompt.Arguments)
                {
                    Assert.False(arg.Required);
                    Assert.False(string.IsNullOrWhiteSpace(arg.Description));
                }
            }
        }

        private static void AssertArguments(string promptName, params string[] expected)
        {
            McpPromptDefinition definition;
            Assert.True(McpPromptCatalog.TryGetDefinition(promptName, out definition));
            Assert.Equal(expected, definition.Arguments.Select(a => a.Name).ToArray());
        }

        [Theory]
        [InlineData("bootstrap_scada_project", "citech://guides/scada-bootstrap")]
        [InlineData("design_hmi_page", "citech://guides/hmi-layout-theme")]
        [InlineData("design_hmi_page", "citech://guides/theme.json")]
        [InlineData("layout_grid", "citech://guides/hmi-layout-theme")]
        [InlineData("layout_grid", "citech://guides/theme.json")]
        [InlineData("wire_pid_and_animations", "citech://guides/pid-graphics")]
        [InlineData("wire_pid_and_animations", "citech://guides/instrumentation-trends-alarms")]
        [InlineData("wire_pid_and_animations", "citech://guides/theme.json")]
        [InlineData("qa_graphics_page", "citech://guides/visual-qa")]
        public void PromptMessagesReferenceRelevantGuides(string name, string guideUri)
        {
            McpPromptResult result = McpPromptCatalog.GetPrompt(name, null);
            Assert.Equal(name, result.Name);
            Assert.False(string.IsNullOrWhiteSpace(result.Description));
            Assert.NotEmpty(result.Messages);
            string text = string.Join("\n", result.Messages.Select(m => m.Text).ToArray());
            Assert.Contains(guideUri, text);
            Assert.Contains("citech://guides/hmi-design", text);
            foreach (McpPromptMessage message in result.Messages)
            {
                Assert.Equal("user", message.Role);
                Assert.False(string.IsNullOrWhiteSpace(message.Text));
            }
        }

        [Theory]
        [InlineData("overview")]
        [InlineData("unit")]
        [InlineData("trend")]
        [InlineData("faceplate")]
        public void LayoutGridReturnsExactHd1080RectanglesForEveryArchetype(string archetype)
        {
            string text = PromptText(McpPromptCatalog.GetPrompt("layout_grid",
                new Dictionary<string, string> { { "archetype", archetype } }));
            Assert.Contains(archetype, text);
            Assert.Contains("12-column", text);
            Assert.Contains("1920x1080", text);
            Assert.Contains("x=24, y=24, w=1872, h=72", text);
            Assert.Contains("x=24, y=1000, w=1872, h=56", text);
            Assert.Contains("y=112..984", text);
            Assert.Contains("isa101_dark", text);
            Assert.Contains("citech://guides/theme.json", text);
            Assert.Contains("mutate_graphics_page", text);
        }

        [Fact]
        public void LayoutGridHonoursThemeAndCardCountArguments()
        {
            string text = PromptText(McpPromptCatalog.GetPrompt("layout_grid",
                new Dictionary<string, string>
                {
                    { "archetype", "trend" },
                    { "theme", "vivid_dark" },
                    { "card_count", "6" }
                }));
            Assert.Contains("trend", text);
            Assert.Contains("vivid_dark", text);
            Assert.Contains("6", text);
            Assert.Contains("#0F172A", text);
        }

        [Fact]
        public void LayoutGridDefaultsAreOverviewAndIsa101Dark()
        {
            string text = PromptText(McpPromptCatalog.GetPrompt("layout_grid", null));
            Assert.Contains("overview", text);
            Assert.Contains("isa101_dark", text);
        }

        [Fact]
        public void QaGraphicsPagePromptContains20PointRubricAndEveryDiagnosticsKey()
        {
            string text = PromptText(McpPromptCatalog.GetPrompt("qa_graphics_page", null));
            Assert.Contains("20-point", text);
            Assert.Contains(">= 16/20", text);
            Assert.Contains("zero `0`", text);
            string[] diagnosticsKeys =
            {
                "object_overlaps", "text_overlaps", "occupancy_coverage_pct", "card_emptiness",
                "pipe_endpoints_unattached", "off_palette_colors", "contrast_issues",
                "out_of_bounds", "clipped_objects"
            };
            foreach (string key in diagnosticsKeys) Assert.Contains(key, text);
        }

        [Fact]
        public void GetPromptWithArgumentsInterpolatesValues()
        {
            var args = new Dictionary<string, string>
            {
                { "project_name", "SteamBoiler" },
                { "page_name", "Overview" },
                { "starter_style", "situational_awareness" },
                { "plc_protocol", "MODNET30/CDAB" },
                { "theme", "dark" },
                { "process_domain", "steam boiler" }
            };

            string bootstrap = PromptText(McpPromptCatalog.GetPrompt("bootstrap_scada_project", args));
            Assert.Contains("SteamBoiler", bootstrap);
            Assert.Contains("situational_awareness", bootstrap);
            Assert.Contains("MODNET30/CDAB", bootstrap);

            string design = PromptText(McpPromptCatalog.GetPrompt("design_hmi_page", args));
            Assert.Contains("SteamBoiler", design);
            Assert.Contains("Overview", design);
            Assert.Contains("dark", design);
            Assert.Contains("steam boiler", design);

            string pid = PromptText(McpPromptCatalog.GetPrompt("wire_pid_and_animations", args));
            Assert.Contains("Overview", pid);

            string qa = PromptText(McpPromptCatalog.GetPrompt("qa_graphics_page", args));
            Assert.Contains("layout_diagnostics", qa);
        }

        [Fact]
        public void GetPromptWithoutArgumentsStillWorks()
        {
            foreach (McpPromptDefinition prompt in McpPromptCatalog.All)
            {
                McpPromptResult result;
                Assert.True(McpPromptCatalog.TryGetPrompt(prompt.Name, null, out result));
                Assert.NotNull(result);
                Assert.NotEmpty(result.Messages);

                McpPromptResult empty;
                Assert.True(McpPromptCatalog.TryGetPrompt(prompt.Name, new Dictionary<string, string>(), out empty));
                Assert.NotNull(empty);
            }
        }

        [Fact]
        public void UnknownPromptFails()
        {
            McpPromptResult result;
            Assert.False(McpPromptCatalog.TryGetPrompt("no_such_prompt", null, out result));
            Assert.Null(result);
            Assert.Throws<KeyNotFoundException>(delegate { McpPromptCatalog.GetPrompt("no_such_prompt", null); });
            Assert.Throws<KeyNotFoundException>(delegate { McpPromptCatalog.GetPrompt(null, null); });
        }

        private static string PromptText(McpPromptResult result)
        {
            return string.Join("\n", result.Messages.Select(m => m.Text).ToArray());
        }
    }

    public sealed class SemanticConsistencyTests
    {
        private static readonly string[] SkillSlugs =
        {
            "scada-bootstrap", "hmi-layout-theme", "pid-graphics",
            "instrumentation-trends-alarms", "visual-qa"
        };

        private static readonly string[] SkillGuideUris =
        {
            "citech://guides/scada-bootstrap",
            "citech://guides/hmi-layout-theme",
            "citech://guides/pid-graphics",
            "citech://guides/instrumentation-trends-alarms",
            "citech://guides/visual-qa"
        };

        [Theory]
        [InlineData("scada-bootstrap", "citech://guides/scada-bootstrap")]
        [InlineData("hmi-layout-theme", "citech://guides/hmi-layout-theme")]
        [InlineData("pid-graphics", "citech://guides/pid-graphics")]
        [InlineData("instrumentation-trends-alarms", "citech://guides/instrumentation-trends-alarms")]
        [InlineData("visual-qa", "citech://guides/visual-qa")]
        public void SkillIsProceduralPlaybookNotVerbatimGuideCopy(string slug, string uri)
        {
            string root = LocateRepoRoot();
            string skillPath = Path.Combine(root, "skills", "citech-" + slug, "SKILL.md");
            Assert.True(File.Exists(skillPath), "Skill pack missing: " + skillPath);

            string raw = File.ReadAllText(skillPath, Encoding.UTF8).Replace("\r\n", "\n");
            Assert.StartsWith("---\n", raw);
            Assert.Contains("\nname: citech-" + slug + "\n", raw);

            int frontmatterEnd = raw.IndexOf("\n---\n", StringComparison.Ordinal);
            Assert.True(frontmatterEnd > 0, "Skill pack frontmatter not terminated: " + skillPath);
            string frontmatter = raw.Substring(0, frontmatterEnd);
            Assert.Contains("description:", frontmatter);
            Assert.Contains("description: Use when", frontmatter);
            string body = raw.Substring(frontmatterEnd + "\n---\n".Length);

            // Procedural playbook markers: workflow steps, JSON recipe,
            // decision tree, anti-pattern table, golden showcase pointer.
            Assert.Contains("Workflow", body);
            Assert.Contains("mutate_graphics_page", body);
            Assert.Contains("```json", body);
            Assert.Contains("If you see", body);
            Assert.Contains("Anti-Pattern", body);
            Assert.Contains("examples/operator-hmi-v34/", body);
            Assert.Contains(uri, body);

            string guide = GuideCatalog.GetContent(uri).Replace("\r\n", "\n");
            Assert.NotEqual(guide, body);
        }

        [Fact]
        public void VisualQaSkillContainsDesignAcceptanceRubricScorecard()
        {
            string skill = ReadSkillBody("visual-qa");
            Assert.Contains("20-Point", skill);
            Assert.Contains(">= 16/20", skill);
            Assert.Contains("zero `0`", skill);
            Assert.Contains("Independent Visual Review", skill);
            foreach (string criterion in RubricCriterionKeywords)
            {
                Assert.Contains(criterion, skill);
            }
        }

        internal static readonly string[] RubricCriterionKeywords =
        {
            "Hierarchy", "Alignment", "Contrast", "Typography", "State",
            "Pipe", "Alarm", "Trend", "Safe Controls", "Occupancy"
        };

        [Fact]
        public void EveryGuideUriMentionedInGuidesOrSkillsExistsInCatalog()
        {
            var texts = new List<string>();
            foreach (GuideDefinition guide in GuideCatalog.All) texts.Add(guide.GetContent());
            foreach (string slug in SkillSlugs) texts.Add(ReadSkill("citech-" + slug));

            var regex = new Regex("citech://guides/[a-z0-9._-]+", RegexOptions.IgnoreCase);
            foreach (string text in texts)
            {
                foreach (Match match in regex.Matches(text))
                {
                    string uri = match.Value.TrimEnd('.', ',', ')', '`', '"', '\'');
                    Assert.True(GuideCatalog.IsGuideUri(uri),
                        "Guide/Skill mentions unknown guide URI: " + uri);
                }
            }
        }

        [Fact]
        public void EveryActiveHexTokenInGuidesAndSkillsIsInThemeCatalog()
        {
            var texts = new List<string>();
            foreach (GuideDefinition guide in GuideCatalog.All) texts.Add(guide.GetContent());
            foreach (string slug in SkillSlugs) texts.Add(ReadSkill("citech-" + slug));

            var regex = new Regex("#[0-9A-Fa-f]{6}\\b");
            foreach (string text in texts)
            {
                foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
                {
                    // Explicitly marked BAD / anti-pattern rows and
                    // verified contrast examples are not active tokens.
                    string lower = line.ToLowerInvariant();
                    if (lower.Contains("bad:") || lower.Contains("anti-pattern")
                        || lower.Contains("contrast example") || lower.Contains("do not use"))
                    {
                        continue;
                    }

                    foreach (Match match in regex.Matches(line))
                    {
                        Assert.True(ThemeCatalog.IsColorInAnyTheme(match.Value),
                            "Off-palette hex (not in theme.json) cited as active token: " + match.Value + " in: " + line);
                    }
                }
            }
        }

        [Fact]
        public void ZeroBannedFactualErrorsInAnyGuideOrSkill()
        {
            var texts = new List<string>();
            foreach (GuideDefinition guide in GuideCatalog.All) texts.Add(guide.GetContent());
            foreach (string slug in SkillSlugs) texts.Add(ReadSkill("citech-" + slug));

            string[] banned =
            {
                "%.1f",
                "y: 20..1060",
                "40011` = first",
                "40011 is the first",
                "first holding register shown",
                "Bind the needle to `movement`",
                "bind the needle to movement",
                "x = card_x + card_width / 2"
            };
            foreach (string text in texts)
            {
                string haystack = text;
                foreach (string bad in banned)
                {
                    Assert.DoesNotContain(bad, haystack, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        [Fact]
        public void LegacyHmiDesignGuideFileIsCleanPointerToIndex()
        {
            string root = LocateRepoRoot();
            string pointerPath = Path.Combine(root, "docs", "agents", "hmi-design-guide.md");
            Assert.True(File.Exists(pointerPath));
            string pointer = File.ReadAllText(pointerPath, Encoding.UTF8);
            Assert.Contains("docs/agents/guides/index.md", pointer);
            Assert.Contains("citech://guides/hmi-design", pointer);
            Assert.Contains("citech://guides/scada-bootstrap", pointer);
        }

        [Fact]
        public void EmbeddedIndexMatchesSingleSourceFile()
        {
            string root = LocateRepoRoot();
            string indexPath = Path.Combine(root, "docs", "agents", "guides", "index.md");
            Assert.True(File.Exists(indexPath));
            string onDisk = File.ReadAllText(indexPath, Encoding.UTF8);
            Assert.Equal(onDisk, GuideCatalog.GetContent("citech://guides/hmi-design"));
        }

        private static string ReadSkill(string folder)
        {
            string root = LocateRepoRoot();
            string path = Path.Combine(root, "skills", folder, "SKILL.md");
            Assert.True(File.Exists(path), "Skill missing: " + path);
            return File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n");
        }

        private static string ReadSkillBody(string slug)
        {
            string raw = ReadSkill("citech-" + slug);
            int frontmatterEnd = raw.IndexOf("\n---\n", StringComparison.Ordinal);
            if (frontmatterEnd <= 0) return raw;
            return raw.Substring(frontmatterEnd + "\n---\n".Length);
        }

        private static string LocateRepoRoot()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                if (File.Exists(Path.Combine(directory, "CitechMcp.sln")))
                {
                    return directory;
                }

                DirectoryInfo parent = Directory.GetParent(directory);
                directory = parent != null ? parent.FullName : null;
            }

            throw new Xunit.Sdk.XunitException("Repo root (CitechMcp.sln) not found above test output directory.");
        }
    }
}
