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
                + "set_properties {an, properties{...}} with properties limited to x, y, fill_color, line_color, text_color (legacy palette integer 0-255, \"#RRGGBB\" TrueColor string, or {color:\"#RRGGBB\", flash_color:\"#RRGGBB\"} object with off_color accepted as a flash alias; flashing needs flash != color), text, visibility, display_value (+ optional display_value_type), touch_cicode (legacy shorthand for touch.down), alarm_indicator, alarm_indicator_enabled; structured V3.1 animation keys: symbol_set {mode, expressions, symbols} (Set-class only with offline Symbol pre-validation), fill_color_animation {mode: on_off|multistate|array|threshold|gradient, expressions:[...], range_enabled?, range_min?, range_max?, states:[{index, color, limit?, operator? (<|>|<=|>=, threshold only)}]} (index bounds on_off 0-1, multistate 0-31, array 0-255, threshold 0-64, gradient 0-1), fill_level {expression, range_enabled?, range_min?, range_max?, offset_min?, offset_max?, direction?: up|down|left|right, background_color?} (rejected on Text/Button/Line), display_states {mode: on_off|multistate, expressions:[...], states:[{index, text}]} (Text-class only; mutually exclusive with display_value), movement {horizontal?,vertical?} / scaling {horizontal?,vertical?} (axes: expression, range_enabled?, range_min?, range_max?, offset_min?, offset_max?, centre fields on scaling), rotation (single centre axis), slider {horizontal?,vertical?,rotational?} (continuous_update?, range/offset, centre on rotational), touch {down?,up?,repeat?} ({expression, log_message?, repeat_rate 1-32000?}; mutually exclusive with touch_cicode in the same operation), access {name?,description?,tooltip?,area?,privilege?,log_device?,disable?{expression,insufficient_privilege?,style embossed|grayed|hidden}}; explicit null on any animation key (or nested axis/action/disable) clears it (omitting preserves it); "
                + "delete_objects {ans:[...]}. "
                + "Batch ergonomics (ticket #51, ADR-0021): any placement (place_genie/place_symbol/place_symbol_set/place_primitive) may define a unique intra-batch symbolic handle ref (^[A-Za-z_][A-Za-z0-9_-]{0,63}$, case-insensitively unique) and later operations may target it as an: \"$ref_name\" (set_properties) or ans: [\"$ref_name\", ...] (delete_objects); duplicate, forward, self, malformed, or unknown $ref targets fail validation_failed with zero Builder calls. Placement operations also accept optional inline properties (the exact set_properties allow-list above, including explicit-null animation clears and non-blocking wiring warnings; x/y inside inline properties and symbol_set inside place_symbol_set inline properties are rejected) applied to the newly placed object immediately after placement. Success data adds refs: {\"<name>\": <an>} when at least one ref was defined (existing envelope fields are unchanged when no refs are used). "
                + "Visual design styling (ticket #52, ADR-0021 §§1–5; usable in set_properties and inline placement properties, all spike-locked and validated offline with zero Builder calls on failure): typography (Text-class only) font (non-empty), font_size 1-255, text_style bitmask 0-15 or [bold|italic|underline|strikeout] array, text_align left|right|center, display_format string; styled button (Button-class only) button{type: text|border_3d_target|border_target|target|symbol|xp_text|xp_symbol (codes 0-6, default text, or symbol when library_name/symbol_name supplied), text?, font?, library_name?, symbol_name?, fill_color_up?, fill_color_down?} via PropertiesButtonPutEx (symbol buttons pre-validated offline against the cached Include-chain catalog with suggestions); shape styling line_width 1-32 (0 rejected; no width-0 borderless path), line_style solid|dashed|dot|dash_dot|dash_dot_dot (no none), rectangle_style none|border|extra_line|border_extra_line or borderless:true shorthand (mutually exclusive; SquareV3 only), filled bool, corner_radius 0-32 (SquareV3 only), gradient{mode: off|left_to_right|right_to_left|top_to_bottom|bottom_to_top|horizontal_edge_to_middle|middle_to_horizontal_edge|vertical_edge_to_middle|middle_to_vertical_edge, color? TrueColor} (SquareV3/CircleV2 only; gradient:null resets mode 0), effect_3d{style: none|raised|lowered|shadowed|embossed, depth 1-32?, shadow_color?, highlight_color?, lowlight_color?} (effect_3d:null resets effects 0), ellipse_style normal|pie|arc + start_angle/end_angle 0-360 (CircleV2 only, negatives rejected offline); full alarm_indicator_style{frame_color? TrueColor, border_width 1-20?, border_padding 0-100?, border_is_inside?, flag_enabled?, flag_location 0-7|top_left|center_left|bottom_left|top_center|bottom_center|top_right|center_right|bottom_right, equip_hierarchy 0-2|equipment_and_children|equipment_only|children_only, include?} alongside the legacy alarm_indicator/alarm_indicator_enabled properties. "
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
