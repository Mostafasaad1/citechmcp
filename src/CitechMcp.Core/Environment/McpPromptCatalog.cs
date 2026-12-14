using System;
using System.Collections.Generic;
using System.Text;

namespace CitechMcp.Core.Environment
{
    /// <summary>One optional argument accepted by an MCP prompt (issue #58).</summary>
    public sealed class McpPromptArgumentDefinition
    {
        public McpPromptArgumentDefinition(string name, string description, bool required)
        {
            Name = name;
            Description = description;
            Required = required;
        }

        public string Name { get; private set; }

        public string Description { get; private set; }

        public bool Required { get; private set; }
    }

    /// <summary>Advertised metadata for one MCP prompt (issue #58).</summary>
    public sealed class McpPromptDefinition
    {
        public McpPromptDefinition(string name, string description, IReadOnlyList<McpPromptArgumentDefinition> arguments)
        {
            Name = name;
            Description = description;
            Arguments = arguments;
        }

        public string Name { get; private set; }

        public string Description { get; private set; }

        public IReadOnlyList<McpPromptArgumentDefinition> Arguments { get; private set; }
    }

    /// <summary>One rendered prompt message (Core mirror of the SDK PromptMessage).</summary>
    public sealed class McpPromptMessage
    {
        public McpPromptMessage(string role, string text)
        {
            Role = role;
            Text = text;
        }

        public string Role { get; private set; }

        public string Text { get; private set; }
    }

    /// <summary>Rendered prompt result (Core mirror of the SDK GetPromptResult).</summary>
    public sealed class McpPromptResult
    {
        public McpPromptResult(string name, string description, IReadOnlyList<McpPromptMessage> messages)
        {
            Name = name;
            Description = description;
            Messages = messages;
        }

        public string Name { get; private set; }

        public string Description { get; private set; }

        public IReadOnlyList<McpPromptMessage> Messages { get; private set; }
    }

    /// <summary>
    /// Pure Core catalog behind the MCP <c>prompts/list</c> /
    /// <c>prompts/get</c> stdio handlers (issue #58, ADR-0022; 5th
    /// <c>layout_grid</c> prompt in issue #66, ADR-0023): five
    /// structured workflow prompts referencing the modular
    /// <see cref="GuideCatalog"/> guides and
    /// <c>citech://guides/theme.json</c>. Kept in Core (no SDK dependency)
    /// so it is testable offline without stdio; the Server transport maps
    /// these definitions/results onto the SDK protocol types and throws
    /// MCP <c>InvalidParams</c> for unknown prompt names. Zero new tools:
    /// tool count stays 55.
    /// </summary>
    public static class McpPromptCatalog
    {
        public const string BootstrapScadaProject = "bootstrap_scada_project";
        public const string DesignHmiPage = "design_hmi_page";
        public const string LayoutGrid = "layout_grid";
        public const string WirePidAndAnimations = "wire_pid_and_animations";
        public const string QaGraphicsPage = "qa_graphics_page";

        private static readonly McpPromptDefinition[] Prompts =
        {
            new McpPromptDefinition(
                BootstrapScadaProject,
                "Bootstrap a complete Citect SCADA Project: starter style, standalone topology, MODNET30 driver with CDAB 32-bit float word order, Equipment and tags, alarms, Trend Tags, Cicode, startup page, pack/compile, and Computer Setup.",
                new[]
                {
                    new McpPromptArgumentDefinition("project_name", "Name of the Project to create or wire (optional; ask the user if omitted).", false),
                    new McpPromptArgumentDefinition("starter_style", "Starter Style: situational_awareness or tab_style (optional).", false),
                    new McpPromptArgumentDefinition("plc_protocol", "PLC protocol/driver and word order, e.g. MODNET30 with CDAB word order (optional).", false)
                }),
            new McpPromptDefinition(
                DesignHmiPage,
                "Design one ISA-101 Graphics Page on the true 1920x1080 canvas: citech://guides/theme.json tokens, exact 8px/24px grid, Probe-1 text_align centering via width/ExtentX-X/PositionAt, and dark-theme flat buttons without effect_3d.",
                new[]
                {
                    new McpPromptArgumentDefinition("project_name", "Name of the Project that owns the page (optional).", false),
                    new McpPromptArgumentDefinition("page_name", "Name of the Graphics Page to design (optional).", false),
                    new McpPromptArgumentDefinition("theme", "Page theme: isa101_dark (default), isa101_light, or vivid_dark (optional).", false),
                    new McpPromptArgumentDefinition("process_domain", "Process domain of the page, e.g. steam boiler, water treatment (optional).", false)
                }),
            new McpPromptDefinition(
                LayoutGrid,
                "Exact deterministic 12-column 1920x1080 layout rectangles for one archetype (overview, unit, trend, faceplate) and one theme.json theme (isa101_dark, isa101_light, vivid_dark): 24px margins, 16px gutters, 72px header, 56px footer, y=112..984 body.",
                new[]
                {
                    new McpPromptArgumentDefinition("archetype", "Page archetype: overview, unit, trend, or faceplate (optional, default overview).", false),
                    new McpPromptArgumentDefinition("theme", "Theme: isa101_dark, isa101_light, or vivid_dark (optional, default isa101_dark).", false),
                    new McpPromptArgumentDefinition("card_count", "Optional number of content cards to tile inside the body (optional).", false)
                }),
            new McpPromptDefinition(
                WirePidAndAnimations,
                "Wire a P&ID page: library Symbols (anchor top_left + bounds), PolyLineV2 colored static runs (Pipe renders (0,0,0) static), closed polygons, Symbol Sets, tank fill_level, MovementHorizontal analog pointers, live trends, sliders, and ISA-18.2 alarm animations.",
                new[]
                {
                    new McpPromptArgumentDefinition("project_name", "Name of the Project that owns the page (optional).", false),
                    new McpPromptArgumentDefinition("page_name", "Name of the P&ID Graphics Page to wire (optional).", false)
                }),
            new McpPromptDefinition(
                QaGraphicsPage,
                "QA one Graphics Page: every LayoutDiagnostics v2 key, the 10-criterion 20-point Design Acceptance Rubric (ship >= 16/20, zero `0` scores), uncropped full preview, Graphics Builder vs Runtime differences, and the mandatory 2-state live Runtime verification loop.",
                new[]
                {
                    new McpPromptArgumentDefinition("project_name", "Name of the Project that owns the page (optional).", false),
                    new McpPromptArgumentDefinition("page_name", "Name of the Graphics Page to QA (optional).", false)
                })
        };

        public static IReadOnlyList<McpPromptDefinition> All
        {
            get { return Prompts; }
        }

        public static bool TryGetDefinition(string name, out McpPromptDefinition definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(name)) return false;

            string trimmed = name.Trim();
            foreach (McpPromptDefinition candidate in Prompts)
            {
                if (string.Equals(trimmed, candidate.Name, StringComparison.OrdinalIgnoreCase))
                {
                    definition = candidate;
                    return true;
                }
            }

            return false;
        }

        public static bool TryGetPrompt(string name, IDictionary<string, string> arguments, out McpPromptResult result)
        {
            McpPromptDefinition definition;
            if (!TryGetDefinition(name, out definition))
            {
                result = null;
                return false;
            }

            result = new McpPromptResult(definition.Name, definition.Description, new[]
            {
                new McpPromptMessage("user", Render(definition.Name, arguments))
            });
            return true;
        }

        public static McpPromptResult GetPrompt(string name, IDictionary<string, string> arguments)
        {
            McpPromptResult result;
            if (!TryGetPrompt(name, arguments, out result))
            {
                throw new KeyNotFoundException(
                    "Unknown prompt '" + (name ?? string.Empty) + "'. Available prompts: " + JoinNames() + ".");
            }

            return result;
        }

        private static string Render(string name, IDictionary<string, string> arguments)
        {
            if (string.Equals(name, BootstrapScadaProject, StringComparison.Ordinal))
            {
                return RenderBootstrap(arguments);
            }

            if (string.Equals(name, DesignHmiPage, StringComparison.Ordinal))
            {
                return RenderDesign(arguments);
            }

            if (string.Equals(name, LayoutGrid, StringComparison.Ordinal))
            {
                return RenderLayoutGrid(arguments);
            }

            if (string.Equals(name, WirePidAndAnimations, StringComparison.Ordinal))
            {
                return RenderWirePid(arguments);
            }

            return RenderQa(arguments);
        }

        private static string RenderBootstrap(IDictionary<string, string> arguments)
        {
            string projectName = Arg(arguments, "project_name", "<project_name>");
            string starterStyle = Arg(arguments, "starter_style", "situational_awareness");
            string plcProtocol = Arg(arguments, "plc_protocol", "MODNET30 with CDAB word order");

            var text = new StringBuilder();
            text.AppendLine("Bootstrap a complete Citect SCADA Project named '" + projectName + "' using starter style '" + starterStyle + "' and PLC protocol '" + plcProtocol + "'.");
            text.AppendLine();
            text.AppendLine("Read first: citech://guides/scada-bootstrap (full recipe), citech://guides/theme.json (single source of truth for hex tokens), and citech://guides/hmi-design (index). Follow this step sequence:");
            text.AppendLine("1. diagnose_environment, then list_starter_styles; confirm situational_awareness vs tab_style before create_project.");
            text.AppendLine("2. create_project with starter_style '" + starterStyle + "' (omit/ask if the user did not choose).");
            text.AppendLine("3. Declare standalone Topology: Cluster1 with IO Server, Alarm Server, Trend Server, and Report Server.");
            text.AppendLine("4. Wire the PLC via " + plcProtocol + ": MODNET30 is the Citect Modbus TCP protocol driver; CDAB is the 32-bit float word-order convention (swapped-word float32 byte/word order), not a device. Set explicit byte order, verify one known register pair. Address formats (5-digit): 00001 (discrete); 40001 is the first holding register (e.g. 40003); register 11 is written 40011, the eleventh register, not the base.");
            text.AppendLine("5. Build the Equipment hierarchy, then Variable Tags for every signal graphics/alarms/trends/Cicode will use.");
            text.AppendLine("6. Define Alarm Categories, then Alarms per Variable Tag; upsert TREND.DBF Trend Tags (Tr_*) for every signal that must trend.");
            text.AppendLine("7. Add Cicode Files (one per equipment unit); remember the PGBUTTON.FONT logical-font rule: fonts.DBF names like SA_Button, never OS font names.");
            text.AppendLine("8. Create the startup page with create_graphics_page(set_as_startup: true) (Studio/Runtime Lockout: Studio and Runtime closed), or bulk_upsert_parameters Page/Startup + MultiMonitors/StartupPageScreen1. Dark themes: create from standard.blank (PageNew(\"Include\",\"Standard\",\"blank\",2,true,true)) + set_page_properties(width: 1920, height: 1080, background_color: \"#0F172A\") for zero 150px empty SA header band; pair isa101_light with situational_awareness.blank@-HD1080.");
            text.AppendLine("9. pack_project (all 19 pg*.dbf tables are now auto-reindexed), then compile_project to 0 errors.");
            text.AppendLine("10. configure_computer_setup (startup mode/page, server roles), then hand the startup page to the visual-qa guide loop: citech://guides/visual-qa.");
            return text.ToString();
        }

        private static string RenderDesign(IDictionary<string, string> arguments)
        {
            string projectName = Arg(arguments, "project_name", "<project_name>");
            string pageName = Arg(arguments, "page_name", "<page_name>");
            string theme = Arg(arguments, "theme", "isa101_dark");
            string domain = Arg(arguments, "process_domain", "<process_domain>");

            var text = new StringBuilder();
            text.AppendLine("Design Graphics Page '" + pageName + "' in Project '" + projectName + "' (" + theme + " theme, process domain: " + domain + ").");
            text.AppendLine();
            text.AppendLine("Read first: citech://guides/hmi-layout-theme (canvas, tokens, typography, flat buttons), citech://guides/theme.json (exact hex tokens for isa101_dark, isa101_light, vivid_dark), and citech://guides/hmi-design (index). Get exact rectangles from prompts/get layout_grid first — never improvise coordinates. Follow this step sequence:");
            text.AppendLine("1. inspect_graphics_page for page_appearance; confirm the true 1920x1080 canvas (never cap at 1536x864: at 125% DPI Runtime scales 1920x1080 by 0.8x).");
            text.AppendLine("2. set_page_properties: exactly one theme.json theme (isa101_dark #0F172A canvas default quiet, isa101_light #D4D8DC, or vivid_dark #0F172A opt-in), title, dimensions. Dark themes create from standard.blank + PageAppearanceSetEx(1920,1080,bg) + PageSave (zero 150px SA band); isa101_light pairs with situational_awareness.blank@-HD1080.");
            text.AppendLine("3. Lay out on the exact 8px/24px grid: envelope x: 24..1896, y: 24..1056 (strictly multiples of 8px), 16px gutters, 72px Header Bar at y=24..96, 56px Footer Bar at y=1000..1056, content body y=112..984, zero overlap.");
            text.AppendLine("4. Typography (ADR-0023 Probe 1): Segoe UI point sizes, bold for titles/values only, every KPI with ###.# display_format plus a muted unit label. Single-line DrawText is left-anchored at AttributeX: mutate_graphics_page centers/right-aligns via text_align: \"center\"/\"right\" + explicit box width using post-typography ExtentX-X + PositionAt (multiline text justifies per-line within the widest line).");
            text.AppendLine("5. Dark-theme controls: flat SquareV3 (#334155 fill / #475569 border, corner_radius: 6) + touch + centered #F8FAFC bold Text, not native Button (PropertiesButtonPutEx face fills render grey). Ban effect_3d Win32 bevels on dark themes. Native Button only with a fonts.DBF logical font (SA_Button). Safe controls: separate START / STOP (never single-click \"TOGGLE BURNER\"), confirmation on critical equipment, Citect privilege via access, interlock/permissive indicator, commanded-vs-actual feedback. ISA-101 hierarchy L1 Overview -> L2 Unit -> L3 Control Faceplate.");
            text.AppendLine("6. Author in one mutate_graphics_page batch ($ref + inline properties): cards, then content, then controls last.");
            text.AppendLine("7. Finish with citech://guides/visual-qa: clean LayoutDiagnostics v2, then preview_graphics_page(mode: \"full\") review.");
            return text.ToString();
        }

        private static string RenderLayoutGrid(IDictionary<string, string> arguments)
        {
            string archetypeRaw = Arg(arguments, "archetype", "overview");
            string themeRaw = Arg(arguments, "theme", "isa101_dark");
            string cardCount = null;
            string rawCardCount;
            if (arguments != null && arguments.TryGetValue("card_count", out rawCardCount)
                && !string.IsNullOrWhiteSpace(rawCardCount))
            {
                cardCount = rawCardCount.Trim();
            }

            string archetype = archetypeRaw.Trim().ToLowerInvariant();
            string usedArchetype = archetype;
            if (archetype != "overview" && archetype != "unit" && archetype != "trend" && archetype != "faceplate")
            {
                usedArchetype = "overview";
            }

            ThemeDefinition theme;
            string usedTheme = themeRaw.Trim().ToLowerInvariant();
            if (!ThemeCatalog.TryGetTheme(usedTheme, out theme))
            {
                usedTheme = ThemeCatalog.DarkThemeName;
                ThemeCatalog.TryGetTheme(usedTheme, out theme);
            }

            string canvasHex = theme != null ? theme.CanvasHex : "#0F172A";
            string cardHex = theme != null ? theme.CardHex : "#1E293B";

            var text = new StringBuilder();
            text.AppendLine("Layout grid — archetype '" + usedArchetype + "'"
                + (usedArchetype != archetype ? " (requested '" + archetypeRaw + "' is unknown; using overview)" : "")
                + ", theme '" + usedTheme + "'"
                + (theme == null || usedTheme != themeRaw.Trim().ToLowerInvariant()
                    ? " (requested '" + themeRaw + "' is unknown; using isa101_dark)" : "")
                + " (canvas " + canvasHex + ", card " + cardHex + ").");
            text.AppendLine("Read first: citech://guides/hmi-layout-theme and citech://guides/theme.json (exact tokens for isa101_dark, isa101_light, vivid_dark); index: citech://guides/hmi-design. Place with mutate_graphics_page using these exact rectangles — never improvise ragged coordinates.");
            text.AppendLine("12-column 1920x1080 grid: 24px outer margins, 16px gutters, envelope x: 24..1896, y: 24..1056 (all edges strictly multiples of 8px).");
            text.AppendLine("header_bar: x=24, y=24, w=1872, h=72");
            text.AppendLine("footer_bar: x=24, y=1000, w=1872, h=56");
            text.AppendLine("body: x=24, w=1872, y=112..984 (872px tall)");
            if (cardCount != null)
            {
                text.AppendLine("card_count: " + cardCount + " requested — tile " + cardCount + " content cards row-major inside the body below, preserving header_bar/footer_bar and 16px gutters; shrink/merge the archetype cards, never the header or footer.");
            }

            text.AppendLine("Archetype rectangles (" + usedArchetype + "):");
            if (usedArchetype == "unit")
            {
                text.AppendLine("process_card: x=24, y=112, w=1240, h=560");
                text.AppendLine("trend_card: x=1280, y=112, w=616, h=272");
                text.AppendLine("alarm_card: x=1280, y=400, w=616, h=272");
                text.AppendLine("bottom_card: x=24, y=688, w=1872, h=296");
                text.AppendLine("L2 Unit: process left, trend + alarms/quality right, detail strip below.");
            }
            else if (usedArchetype == "trend")
            {
                text.AppendLine("trend_card: x=24, y=112, w=1872, h=520");
                text.AppendLine("stats_card: x=24, y=648, w=928, h=336");
                text.AppendLine("legend_card: x=968, y=648, w=928, h=336");
                text.AppendLine("Trend archetype: place_trend auto-fits >= 50% of trend_card width; Y-axis min/max labels, time-span label, and adjacent pen legend inside the same card.");
            }
            else if (usedArchetype == "faceplate")
            {
                text.AppendLine("context_left: x=24, y=112, w=456, h=872");
                text.AppendLine("context_right: x=1440, y=112, w=456, h=872");
                text.AppendLine("faceplate_card: x=512, y=192, w=896, h=712");
                text.AppendLine("start_button: x=536, y=680, w=416, h=72");
                text.AppendLine("stop_button: x=968, y=680, w=416, h=72");
                text.AppendLine("L3 Faceplate: centered modal card; separate START / STOP buttons (never single-click TOGGLE BURNER), confirmation + privilege (access) + interlock indicator + commanded-vs-actual feedback inside faceplate_card.");
            }
            else
            {
                text.AppendLine("kpi_1: x=24, y=112, w=456, h=160");
                text.AppendLine("kpi_2: x=496, y=112, w=456, h=160");
                text.AppendLine("kpi_3: x=968, y=112, w=456, h=160");
                text.AppendLine("kpi_4: x=1440, y=112, w=456, h=160");
                text.AppendLine("summary_left: x=24, y=288, w=1240, h=400");
                text.AppendLine("summary_right: x=1280, y=288, w=616, h=400");
                text.AppendLine("bottom_left: x=24, y=704, w=928, h=280");
                text.AppendLine("bottom_right: x=968, y=704, w=928, h=280");
                text.AppendLine("L1 Overview: KPI strip, summary + alarms, bottom detail; populate the 72px Header Bar (title, live clock, active alarm banner, navigation) and 56px Footer Bar.");
            }

            text.AppendLine("Author: set_page_properties first (theme canvas " + canvasHex + "), then cards, content, controls last, in one mutate_graphics_page batch. Verify with citech://guides/visual-qa.");
            return text.ToString();
        }

        private static string RenderWirePid(IDictionary<string, string> arguments)
        {
            string projectName = Arg(arguments, "project_name", "<project_name>");
            string pageName = Arg(arguments, "page_name", "<page_name>");

            var text = new StringBuilder();
            text.AppendLine("Wire the P&ID Graphics Page '" + pageName + "' in Project '" + projectName + "': Symbols, pipes, fills, gauges, trends, sliders, and alarm animations.");
            text.AppendLine();
            text.AppendLine("Read first: citech://guides/pid-graphics (Symbols, ports, pipes), citech://guides/instrumentation-trends-alarms (gauges, trends, alarms), and citech://guides/theme.json (pen/alarm tokens); index: citech://guides/hmi-design. Follow this step sequence:");
            text.AppendLine("1. search_graphics_library for every equipment symbol (never guess names). Dark themes: standard.blank via PageNew(\"Include\",\"Standard\",\"blank\",2,true,true) + set_page_properties(width: 1920, height: 1080, background_color: \"#0F172A\") (zero 150px SA band); isa101_light: situational_awareness.blank@-HD1080.");
            text.AppendLine("2. Place with aspect-preserved scale_x/scale_y and anchor: \"top_left\" (default on place_symbol/place_symbol_set — symbols never climb into card headers); use the returned rendered bounds: { x, y, width, height } and inspect_graphics_page to snap pipe ends within <= 16px of equipment nozzles (verified by pipe_endpoints_unattached).");
            text.AppendLine("3. Static colored process runs: place_polygon(closed: false) (PolyLineV2) with line_width + line_color — static Pipe renders (0,0,0) black in Builder and Runtime under every static color lane. Use place_pipe ONLY when driven by dynamic fill_color_animation (never with effect_3d). Closed place_polygon arrows/flames/baffles; TrueColor/fill animation auto-fills closed shapes (no explicit filled: true needed). Ban effect_3d bevels on dark themes (flat SquareV3 #1E293B + 1px #334155 border).");
            text.AppendLine("4. Animate equipment: Symbol Sets on_off/multistate over Variable Tags; tank fill_level over the level tag (vessel empty-portion outline stays visible: #334155/#475569 border, never dark-on-dark invisible).");
            text.AppendLine("5. Instruments: static arc geometry only as muted CircleV2 ellipse_style: \"arc\" bands (clockwise from 12 o'clock, top semicircle 270°..90°, muted #334155/#475569 bands, never permanent red); live pointer = ISA-101 Linear Analog MovementHorizontal marker (PropertiesTransformationPut action 0, +/-1px) + SP tick #F59E0B + PV/SP/limits/deviation readout — Rotation on PolyLineV2 does not move at Runtime, never ship a rotary needle. place_trend auto-fits requested width (>= 50% of card width), pens bound to TREND.DBF Trend Tags (Tr_SteamPressure, never SB_SteamPressure; samples 1..32767, pixels_per_sample 1..32, never 0), pen colours pen_1..pen_4 from citech://guides/theme.json, Y-axis min/max + time-span labels + adjacent legend in the same card; wait several SAMPLEPER intervals at Runtime.");
            text.AppendLine("6. Setpoint sliders: rail + thumb + slider.horizontal range/offset + live numeric readout. ISA-18.2 alarms: High #DC2626 + #F8FAFC text, Medium #F59E0B + #0F172A text, Low #38BDF8 + #0F172A text (colour + distinct shape redundant coding), flash = unacknowledged / steady = acknowledged (display_states + fill_color_animation), Data Quality #C084FC outline + \"?\"/\"BAD\" cue. Safe controls: separate START/STOP, confirmation, privilege (access), interlock indicator, commanded-vs-actual feedback — never single-click TOGGLE BURNER.");
            text.AppendLine("7. One $ref + inline properties batch in Z-order (cards, pipes, equipment, text, controls); group_objects legends; import_image only as .bmp/.jpg backing evidence.");
            text.AppendLine("8. Verify with citech://guides/visual-qa before handoff.");
            return text.ToString();
        }

        private static string RenderQa(IDictionary<string, string> arguments)
        {
            string projectName = Arg(arguments, "project_name", "<project_name>");
            string pageName = Arg(arguments, "page_name", "<page_name>");

            var text = new StringBuilder();
            text.AppendLine("QA Graphics Page '" + pageName + "' in Project '" + projectName + "' until it passes Builder and live Runtime checks.");
            text.AppendLine();
            text.AppendLine("Read first: citech://guides/visual-qa (full QA loop, every LayoutDiagnostics v2 field + remediation), citech://guides/theme.json (palette/contrast source of truth), and citech://guides/hmi-design (index). Follow this step sequence:");
            text.AppendLine("1. inspect_graphics_page and inspect EVERY layout_diagnostics v2 key: object_overlaps, text_overlaps, occupancy_coverage_pct, card_emptiness, pipe_endpoints_unattached, off_palette_colors, contrast_issues, out_of_bounds, clipped_objects (plus canvas_width/canvas_height, canvas_coverage_pct, content_bounds, active_theme). Fix every issue in a follow-up mutate_graphics_page batch and re-inspect until clean.");
            text.AppendLine("2. preview_graphics_page(mode: \"full\") screenshot review: theme tokens, hierarchy, pipes touching ports, alarm colours absent when idle, Z-order correct.");
            text.AppendLine("3. Score the 10-criterion 20-point Design Acceptance Rubric (0-2 each; ship >= 16/20 with zero `0` scores; require Independent Visual Review by a reviewer given only the rubric + PNGs, never the author's narrative):");
            AppendRubric(text);
            text.AppendLine("4. Know Builder vs Runtime differences: Symbol Sets, PolyLineV2/pipe fills, fill levels, MovementHorizontal pointers, and trend curves only fully render at Runtime; judge DPI scaling at Runtime proportions.");
            text.AppendLine("5. Run the mandatory 2-state live Runtime verification loop: state 1 Builder clean, state 2 compile (pack_project then compile_project, 0 errors) and live Runtime proof (states change, fills render, trends plot, alarms flash only when unacknowledged, pointers move, data-quality cues show on bad comms).");
            text.AppendLine("6. Repeat fix -> inspect -> preview -> Runtime until both states pass AND the rubric scores >= 16/20 with zero `0` scores; never hand off before the loop passes.");
            return text.ToString();
        }

        private static void AppendRubric(StringBuilder text)
        {
            text.AppendLine("   1. Hierarchy & Navigation (L1 Overview -> L2 Unit -> L3 Faceplate, header/footer bands)");
            text.AppendLine("   2. Alignment & Grid (8px/24px envelope x: 24..1896, y: 24..1056, layout_grid rectangles)");
            text.AppendLine("   3. Colour & Contrast (theme.json tokens only; WCAG >= 4.5:1 text / >= 3:1 graphics)");
            text.AppendLine("   4. Typography & Readouts (Probe-1 text_align centering, ###.# formats, units, 4-8px label->value proximity)");
            text.AppendLine("   5. Equipment State Colour (muted normal state per theme; saturated colour only for real state/alarm)");
            text.AppendLine("   6. Pipe Connectivity & Flow (PolyLineV2 static runs, endpoints within <= 16px, 90-degree bends)");
            text.AppendLine("   7. Alarm Presentation (ISA-18.2 priority colour + shape, flash=unacknowledged/steady=acknowledged, Data Quality cue)");
            text.AppendLine("   8. Trend Legibility (full-width auto-fit, TREND.DBF pens pen_1..pen_4, Y-axis + time-span + adjacent legend)");
            text.AppendLine("   9. Safe Controls & Feedback (separate START/STOP, confirmation, privilege via access, interlock, commanded-vs-actual)");
            text.AppendLine("   10. Density & Occupancy (occupancy_coverage_pct + card_emptiness honest; no empty cards, no overlaps)");
            text.AppendLine("   Ship only at >= 16/20 with zero `0` scores.");
        }

        private static string Arg(IDictionary<string, string> arguments, string name, string fallback)
        {
            string value;
            if (arguments != null && arguments.TryGetValue(name, out value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }

            return fallback;
        }

        private static string JoinNames()
        {
            var names = new List<string>();
            foreach (McpPromptDefinition prompt in Prompts) names.Add(prompt.Name);
            return string.Join(", ", names.ToArray());
        }
    }
}
