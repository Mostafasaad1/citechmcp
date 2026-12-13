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
    /// <c>prompts/get</c> stdio handlers (issue #58, ADR-0022): four
    /// structured workflow prompts referencing the modular
    /// <see cref="GuideCatalog"/> guides. Kept in Core (no SDK dependency)
    /// so it is testable offline without stdio; the Server transport maps
    /// these definitions/results onto the SDK protocol types and throws
    /// MCP <c>InvalidParams</c> for unknown prompt names. Zero new tools:
    /// tool count stays 55.
    /// </summary>
    public static class McpPromptCatalog
    {
        public const string BootstrapScadaProject = "bootstrap_scada_project";
        public const string DesignHmiPage = "design_hmi_page";
        public const string WirePidAndAnimations = "wire_pid_and_animations";
        public const string QaGraphicsPage = "qa_graphics_page";

        private static readonly McpPromptDefinition[] Prompts =
        {
            new McpPromptDefinition(
                BootstrapScadaProject,
                "Bootstrap a complete Citect SCADA Project: starter style, standalone topology, MODNET30/CDAB PLC wiring, Equipment and tags, alarms, Trend Tags, Cicode, startup page, pack/compile, and Computer Setup.",
                new[]
                {
                    new McpPromptArgumentDefinition("project_name", "Name of the Project to create or wire (optional; ask the user if omitted).", false),
                    new McpPromptArgumentDefinition("starter_style", "Starter Style: situational_awareness or tab_style (optional).", false),
                    new McpPromptArgumentDefinition("plc_protocol", "PLC protocol/driver pair, e.g. MODNET30/CDAB (optional).", false)
                }),
            new McpPromptDefinition(
                DesignHmiPage,
                "Design one ISA-101 Graphics Page on the true 1920x1080 canvas: theme tokens, grid math, typography, AttributeX centering, and dark-theme flat buttons.",
                new[]
                {
                    new McpPromptArgumentDefinition("project_name", "Name of the Project that owns the page (optional).", false),
                    new McpPromptArgumentDefinition("page_name", "Name of the Graphics Page to design (optional).", false),
                    new McpPromptArgumentDefinition("theme", "Page theme: dark (Dark-Slate) or light (ISA-101 Situational Awareness) (optional).", false),
                    new McpPromptArgumentDefinition("process_domain", "Process domain of the page, e.g. steam boiler, water treatment (optional).", false)
                }),
            new McpPromptDefinition(
                WirePidAndAnimations,
                "Wire a P&ID page: library Symbols, port-to-port pipes, closed polygons, Symbol Sets, tank fill_level, gauges, live trends, sliders, and alarm animations.",
                new[]
                {
                    new McpPromptArgumentDefinition("project_name", "Name of the Project that owns the page (optional).", false),
                    new McpPromptArgumentDefinition("page_name", "Name of the P&ID Graphics Page to wire (optional).", false)
                }),
            new McpPromptDefinition(
                QaGraphicsPage,
                "QA one Graphics Page: layout_diagnostics, uncropped full preview, Graphics Builder vs Runtime differences, and the mandatory 2-state live Runtime verification loop.",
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
            string plcProtocol = Arg(arguments, "plc_protocol", "MODNET30/CDAB");

            var text = new StringBuilder();
            text.AppendLine("Bootstrap a complete Citect SCADA Project named '" + projectName + "' using starter style '" + starterStyle + "' and PLC protocol '" + plcProtocol + "'.");
            text.AppendLine();
            text.AppendLine("Read first: citech://guides/scada-bootstrap (full recipe) and citech://guides/hmi-design (index). Follow this step sequence:");
            text.AppendLine("1. diagnose_environment, then list_starter_styles; confirm situational_awareness vs tab_style before create_project.");
            text.AppendLine("2. create_project with starter_style '" + starterStyle + "' (omit/ask if the user did not choose).");
            text.AppendLine("3. Declare standalone Topology: Cluster1 with IO Server, Alarm Server, Trend Server, and Report Server.");
            text.AppendLine("4. Wire the PLC via " + plcProtocol + ": explicit byte order, address formats 00001 (discrete) and 40011 (holding registers); verify one known register pair.");
            text.AppendLine("5. Build the Equipment hierarchy, then Variable Tags for every signal graphics/alarms/trends/Cicode will use.");
            text.AppendLine("6. Define Alarm Categories, then Alarms per Variable Tag; upsert TREND.DBF Trend Tags (Tr_*) for every signal that must trend.");
            text.AppendLine("7. Add Cicode Files (one per equipment unit); remember the PGBUTTON.FONT logical-font rule: fonts.DBF names like SA_Button, never OS font names.");
            text.AppendLine("8. Create the startup page with create_graphics_page(set_as_startup: true) (Studio/Runtime Lockout: Studio and Runtime closed), or bulk_upsert_parameters Page/Startup + MultiMonitors/StartupPageScreen1.");
            text.AppendLine("9. pack_project, then compile_project to 0 errors.");
            text.AppendLine("10. configure_computer_setup (startup mode/page, server roles), then hand the startup page to the visual-qa guide loop: citech://guides/visual-qa.");
            return text.ToString();
        }

        private static string RenderDesign(IDictionary<string, string> arguments)
        {
            string projectName = Arg(arguments, "project_name", "<project_name>");
            string pageName = Arg(arguments, "page_name", "<page_name>");
            string theme = Arg(arguments, "theme", "dark");
            string domain = Arg(arguments, "process_domain", "<process_domain>");

            var text = new StringBuilder();
            text.AppendLine("Design Graphics Page '" + pageName + "' in Project '" + projectName + "' (" + theme + " theme, process domain: " + domain + ").");
            text.AppendLine();
            text.AppendLine("Read first: citech://guides/hmi-layout-theme (canvas, tokens, typography, flat buttons) and citech://guides/hmi-design (index). Follow this step sequence:");
            text.AppendLine("1. inspect_graphics_page for page_appearance; confirm the true 1920x1080 canvas (never cap at 1536x864: at 125% DPI Runtime scales 1920x1080 by 0.8x).");
            text.AppendLine("2. set_page_properties: one ISA-101 theme only (dark #0F172A or light #D4D8DC canvas), title, dimensions.");
            text.AppendLine("3. Lay out on the 8px/16px grid: 24px outer margins (x: 24..1896, y: 20..1060), 16px gutters, fixed header/content/footer bands, zero overlap.");
            text.AppendLine("4. Typography: Segoe UI point sizes, bold for titles/values only, every KPI with ###.# display_format plus a muted unit label; center text at x = card_x + card_width / 2 (AttributeX rule).");
            text.AppendLine("5. Dark-theme controls: flat SquareV3 + touch + centered Text buttons, not native Button (PropertiesButtonPutEx face fills render grey). Native Button only with a fonts.DBF logical font (SA_Button).");
            text.AppendLine("6. Author in one mutate_graphics_page batch ($ref + inline properties): cards, then content, then controls last.");
            text.AppendLine("7. Finish with citech://guides/visual-qa: clean layout_diagnostics, then preview_graphics_page(mode: \"full\") review.");
            return text.ToString();
        }

        private static string RenderWirePid(IDictionary<string, string> arguments)
        {
            string projectName = Arg(arguments, "project_name", "<project_name>");
            string pageName = Arg(arguments, "page_name", "<page_name>");

            var text = new StringBuilder();
            text.AppendLine("Wire the P&ID Graphics Page '" + pageName + "' in Project '" + projectName + "': Symbols, pipes, fills, gauges, trends, sliders, and alarm animations.");
            text.AppendLine();
            text.AppendLine("Read first: citech://guides/pid-graphics (Symbols, ports, pipes) and citech://guides/instrumentation-trends-alarms (gauges, trends, alarms); index: citech://guides/hmi-design. Follow this step sequence:");
            text.AppendLine("1. search_graphics_library for every equipment symbol (never guess names); start Situational Awareness shells from situational_awareness.blank@-HD1080.");
            text.AppendLine("2. Place with aspect-preserved scale_x/scale_y (bottom-anchored); check real width/height via inspect_graphics_page and snap pipes onto nozzles.");
            text.AppendLine("3. Route port-to-port 90-degree multi-bend place_pipe runs; closed place_polygon arrows/flames/baffles; TrueColor/fill animation auto-fills (no explicit filled: true needed).");
            text.AppendLine("4. Animate equipment: Symbol Sets on_off/multistate over Variable Tags; tank fill_level over the level tag.");
            text.AppendLine("5. Instruments: CircleV2 ellipse_style arc gauges (clockwise from 12 o'clock, top semicircle 270..90); place_trend pens bound to TREND.DBF Trend Tags (Tr_SteamPressure, never SB_SteamPressure; samples 1..32767, pixels_per_sample 1..32, never 0).");
            text.AppendLine("6. Setpoint sliders: rail + thumb + slider.horizontal range/offset + live numeric readout; ISA-101 indicators: display_states paired with fill_color_animation, flashing #EF4444/#FACC15 only for active alarms.");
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
            text.AppendLine("Read first: citech://guides/visual-qa (full QA loop) and citech://guides/hmi-design (index). Follow this step sequence:");
            text.AppendLine("1. inspect_graphics_page and read layout_diagnostics: canvas_coverage_pct (full 1920x1080 coverage, no dead margin), out_of_bounds, clipped_objects, text_overlaps. Fix every issue in a follow-up mutate_graphics_page batch and re-inspect until clean.");
            text.AppendLine("2. preview_graphics_page(mode: \"full\") screenshot review: theme tokens, hierarchy, pipes touching ports, alarm colours absent when idle, Z-order correct.");
            text.AppendLine("3. Know Builder vs Runtime differences: Symbol Sets, pipe fills, fill levels, and trend curves only fully render at Runtime; judge DPI scaling at Runtime proportions.");
            text.AppendLine("4. Run the mandatory 2-state live Runtime verification loop: state 1 Builder clean, state 2 compile (pack_project then compile_project, 0 errors) and live Runtime proof (states change, fills render, trends plot, alarms flash only when active).");
            text.AppendLine("5. Repeat fix -> inspect -> preview -> Runtime until both states pass; never hand off before the loop passes.");
            return text.ToString();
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
