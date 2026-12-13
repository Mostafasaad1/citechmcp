using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>mutate_graphics_page</c>: fail-fast batch mutation of one
    /// Graphics Page (place Genies/Symbols/Primitives, set allow-listed
    /// properties, delete by AN) with a pre-batch Snapshot Backup,
    /// rollback on any failure, and non-blocking wiring warnings.
    /// </summary>
    public static class MutateGraphicsPageTool
    {
        public const string ToolName = "mutate_graphics_page";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Mutate one Graphics Page through the Graphics Builder bridge as a fail-fast batch with a pre-batch Snapshot Backup and rollback on any failure. "
                + "Arguments: project_name, page_name, operations (required non-empty array). Operation kinds (closed allow-list; unknown kinds/primitives/properties fail pre-validation with zero Builder calls): "
                + "place_genie {library_name, genie_name, x, y, substitutions{param:value}, optional library_project_name (source project for LibraryObjectPlaceEx + probing; must name a registered/existing Project, validated before any bridge call; defaults to the resolved/probed source)} (substitutions validated against the probed Genie schema); "
                + "place_symbol {library_name, symbol_name, x, y, optional library_project_name (same source-project semantics)}; "
                + "place_symbol_set {x, y, mode: on_off|multistate|array|animated, expressions (1 expression for on_off/array/animated, 1..5 for multistate), symbols:[{state_index, library_name, symbol_name}]} (0-based state_index bounds per ADR-0020 §3: on_off 0..1, multistate 0..31, array/animated 0..255; every symbol is pre-validated offline against the Project's cached Include-chain catalog (library stem .ctl suffix optional) and fails validation_failed with closest suggestions before any Builder call); "
                + "place_primitive {primitive_type: line_pipe|rectangle|ellipse|text|button|number_display, x, y, width?, height?, text?} (text only for text/button/number_display; primitives default to 100x50, line_pipe 100x0, button 100x30); "
                + "place_pipe {points: [{x, y}, ...]} (multi-vertex process pipe, at least 2 Int16 vertices in -32768..32767; DrawPipeStart/Section/End); "
                + "place_polygon {points: [{x, y}, ...], closed?} (closed defaults true and requires at least 3 vertices, open polyline closed:false requires at least 2; DrawPolygonStart/Line/End + AttributePolygonOpen 0=closed/1=open; class PolyLineV2); "
                + "place_trend {x, y, width? (default 300), height? (default 150), samples? (1..32767, default width clamped; 0/-1 rejected offline because COM silently remaps them), pixels_per_sample? (1..32, default 1; 0 rejected offline because it crashes Graphics Builder 0x800706BE), pens? [{expression, color?}] (1..8 pens, non-empty expressions, TrueColor #RRGGBB/flashing colors, vivid defaults when color omitted; DrawTrend + 26-arg PropertiesTrendPutEx)}; "
                + "import_image {file_path, x?, y?} (rooted absolute path to an existing regular file, extension allow-list .bmp/.jpg/.jpeg only — .png rejected citing ADR-0021 §6 PageImport modal hazard, convert to .bmp/.jpg first — and 16 MB size cap, all validated offline with zero Builder calls; PageImport verified by changed AN + Bitmap class, PositionAt applied when x/y supplied); "
                + "set_properties {an, properties{...}} with properties limited to x, y, fill_color, line_color, text_color (legacy palette integer 0-255, \"#RRGGBB\" TrueColor string, or {color:\"#RRGGBB\", flash_color:\"#RRGGBB\"} object with off_color accepted as a flash alias; flashing needs flash != color), text, visibility, display_value (+ optional display_value_type), touch_cicode (legacy shorthand for touch.down), alarm_indicator, alarm_indicator_enabled; structured V3.1 animation keys: symbol_set {mode, expressions, symbols} (Set-class only with offline Symbol pre-validation), fill_color_animation {mode: on_off|multistate|array|threshold|gradient, expressions:[...], range_enabled?, range_min?, range_max?, states:[{index, color, limit?, operator? (<|>|<=|>=, threshold only)}]} (index bounds on_off 0-1, multistate 0-31, array 0-255, threshold 0-64, gradient 0-1), fill_level {expression, range_enabled?, range_min?, range_max?, offset_min?, offset_max?, direction?: up|down|left|right, background_color?} (rejected on Text/Button/Line), display_states {mode: on_off|multistate, expressions:[...], states:[{index, text}]} (Text-class only; mutually exclusive with display_value), movement {horizontal?,vertical?} / scaling {horizontal?,vertical?} (axes: expression, range_enabled?, range_min?, range_max?, offset_min?, offset_max?, centre fields on scaling), rotation (single centre axis), slider {horizontal?,vertical?,rotational?} (continuous_update?, range/offset, centre on rotational), touch {down?,up?,repeat?} ({expression, log_message?, repeat_rate 1-32000?}; mutually exclusive with touch_cicode in the same operation), access {name?,description?,tooltip?,area?,privilege?,log_device?,disable?{expression,insufficient_privilege?,style embossed|grayed|hidden}}, trend {samples? (1..32767), pixels_per_sample? (1..32; 0 crashes Builder), pens? [{expression, color?}]} (live Trend Object block, Trend-class objects only; explicit trend:null clears all pens to empty expressions, omitting samples/pixels_per_sample/pens preserves existing values); explicit null on any animation key (or nested axis/action/disable) clears it (omitting preserves it); "
                + "delete_objects {ans:[...]}. "
                + "Batch ergonomics (ticket #51, ADR-0021): any placement (place_genie/place_symbol/place_symbol_set/place_primitive/place_pipe/place_polygon/place_trend/import_image) may define a unique intra-batch symbolic handle ref (^[A-Za-z_][A-Za-z0-9_-]{0,63}$, case-insensitively unique) and later operations may target it as an: \"$ref_name\" (set_properties) or ans: [\"$ref_name\", ...] (delete_objects); duplicate, forward, self, malformed, or unknown $ref targets fail validation_failed with zero Builder calls. Placement operations also accept optional inline properties (the exact set_properties allow-list above, including explicit-null animation clears and non-blocking wiring warnings; x/y inside inline properties, symbol_set inside place_symbol_set inline properties, and trend inside place_trend inline properties are rejected) applied to the newly placed object immediately after placement. Success data adds refs: {\"<name>\": <an>} when at least one ref was defined (existing envelope fields are unchanged when no refs are used). "
                + "width/height on place_genie/place_symbol/set_properties are rejected at validation (no evidenced COM resize member, ADR 0008); Super Genie placement is rejected at validation (ADR 0007, V2). "
                + "System Projects are blocked; the per-Project write lock is held and the .ctg is backed up first (operation_id/backup_id returned). On any op failure the page is restored from the backup and errors carry applied_then_rolled_back indexes plus the failure diagnostic. "
                + "Returns applied operations with AN handles and non-blocking warnings[] for unresolved tag/Equipment references in display_value/touch_cicode/alarm_indicator, Genie substitutions, and all V3.1 animation expressions (valid Cicode calls, literals, and macros never warn).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "operations", new Dictionary<string, object> { { "type", "array" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "page_name", "operations" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsMutationService(context).MutateGraphicsPage(arguments);
                });
        }
    }
}
