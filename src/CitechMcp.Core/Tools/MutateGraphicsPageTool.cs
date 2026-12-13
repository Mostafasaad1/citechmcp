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
                + "place_trend {x, y, width? (default 300), height? (default 150), samples? (1..32767, default width clamped), pixels_per_sample? (1..32, default 1; 0 crashes Graphics Builder), pens? [{expression, color?}] (1..8 pens, TrueColor #RRGGBB/flashing; DrawTrend + 26-arg PropertiesTrendPutEx)}; "
                + "import_image {file_path, x?, y?} (rooted absolute path to an existing regular .bmp/.jpg/.jpeg file <= 16 MB — .png rejected citing ADR-0021 §6 modal hazard); "
                + "set_properties {an, properties{...}} with properties limited to x, y, fill_color, line_color, text_color, text, visibility, display_value (+ optional display_value_type), touch_cicode (legacy shorthand for touch.down), alarm_indicator, alarm_indicator_enabled, scale_x (0.05..20), scale_y (0.05..20), rotate_deg (-360..360; anchor-preserving AttributeTransformationMatrixPut per ADR-0021 §8), and structured V3.1/V3.2 keys: symbol_set, fill_color_animation, fill_level, display_states, movement, scaling, rotation, slider, touch, access, trend (Trend-class only; explicit null clears); "
                + "delete_objects {ans:[...]}; "
                + "arrange_objects {an|ans, z_order: front|back|forward|backward, rotate_90: 1..3, mirror_horizontal?, mirror_vertical?, lock?} (lock:true is one-way via COM and emits a warning; lock:false fails validation_failed); "
                + "group_objects {ans:[2+ distinct an|\"$ref\"], ref?, properties?} (returns new Group AN); "
                + "ungroup_object {an (int or \"$ref\")} (Group-class only); "
                + "set_page_properties {background_color?, width?, height?, titlebar?, resolution?, title?, description?, area?, scan_time?, log_device?, previous_page?, next_page?, cluster?, cluster_inherit?, page_events?} (merge-safe via PageAppearanceGetEx->SetEx and PageEventsGetEx->PutEx preserving linked style/template). "
                + "Batch ergonomics (ticket #51, ADR-0021): placements and group_objects may define a unique ref (^[A-Za-z_][A-Za-z0-9_-]{0,63}$) targeted later via \"$ref_name\"; placements and group_objects accept optional inline properties; success data adds refs: {\"<name>\": <an>} when refs were defined. "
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
