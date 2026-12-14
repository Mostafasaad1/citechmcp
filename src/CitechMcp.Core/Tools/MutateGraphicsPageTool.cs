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
                + "place_symbol {library_name, symbol_name, x, y, optional library_project_name (same source-project semantics), anchor: top_left|bottom_left (default top_left)}; "
                + "place_symbol_set {x, y, anchor: top_left|bottom_left (default top_left, shifted after binding so the rendered top-left lands on x,y), mode: on_off|multistate|array|animated, expressions (1 expression for on_off/array/animated, 1..5 for multistate), symbols:[{state_index, library_name, symbol_name}]} (0-based state_index bounds per ADR-0020 §3: on_off 0..1, multistate 0..31, array/animated 0..255; every symbol is pre-validated offline against the Project's cached Include-chain catalog (library stem .ctl suffix optional) and fails validation_failed with closest suggestions before any Builder call); "
                + "place_primitive {primitive_type: line_pipe|rectangle|ellipse|text|button|number_display, x, y, width?, height?, text?} (text only for text/button/number_display; primitives default to 100x50, line_pipe 100x0, button 100x30); "
                + "place_pipe {points: [{x, y}, ...]} (multi-vertex process pipe, >=2 Int16 vertices); "
                + "place_polygon {points: [{x, y}, ...], closed?} (closed>=3 / open>=2 vertices; class PolyLineV2); "
                + "place_trend {x, y, width?, height?, samples? (1..32767), pixels_per_sample? (1..32; 0 crashes Builder), fit_width? (default true when width is supplied without samples/pixels_per_sample: samples x pixels_per_sample auto-fits the box width), pens? [{expression, color?}] (1..8 TrueColor pens)}; "
                + "import_image {file_path, x?, y?} (existing regular .bmp/.jpg/.jpeg <= 16 MB; .png rejected per ADR-0021 §6); "
                + "set_properties {an, properties{...}} supporting static colours (palette 0-255, \"#RRGGBB\", or {color, flash_color}), text, visibility, display_value, touch_cicode, alarm_indicator, alarm_indicator_enabled, V3.1 animations (symbol_set, fill_color_animation, fill_level, display_states, movement, scaling, rotation, slider, touch, access), and V3.2 visual design (font, font_size 1-255, text_style 0-15|[bold|italic|underline|strikeout], text_align left|right|center, display_format, button{type,text,font,library_name,symbol_name,fill_color_up,fill_color_down}, line_width 1-32, line_style solid|dashed|dot|dash_dot|dash_dot_dot, rectangle_style/borderless, filled, corner_radius 0-32, gradient{mode,color}, effect_3d{style,depth,shadow/highlight/lowlight colors}, ellipse_style/start_angle/end_angle 0-360, alarm_indicator_style, trend, scale_x 0.05..20, scale_y 0.05..20, rotate_deg -360..360); explicit null clears animations/gradient/effect_3d/trend; "
                + "delete_objects {ans:[...]}; "
                + "arrange_objects {an|ans, z_order: front|back|forward|backward, rotate_90: 1..3, mirror_horizontal?, mirror_vertical?, lock?} (lock:true calls COM LockObject one-way with warning — unlocking requires UI Break-Lock-Mode; lock:false rejected); "
                + "group_objects {ans:[2+ distinct an|\"$ref\"], ref?, properties?}; "
                + "ungroup_object {an (int or \"$ref\")} (Group-class only); "
                + "set_page_properties {background_color?, width?, height?, titlebar?, resolution?, title?, description?, area?, scan_time?, log_device?, previous_page?, next_page?, cluster?, cluster_inherit?, page_events?} (merge-safe via PageAppearanceGetEx->SetEx & PageEventsGetEx->PutEx). "
                + "Batch ergonomics (#51): placements and group_objects accept unique ref (targeted later via \"$ref\") and inline properties; response includes refs map when refs are defined. "
                + "width/height on place_genie/place_symbol/set_properties are rejected at validation (no evidenced COM resize member, ADR 0008); Super Genie placement is rejected at validation (ADR 0007, V2). "
                + "System Projects are blocked; the per-Project write lock is held and the .ctg is backed up first (operation_id/backup_id returned). On any op failure the page is restored from the backup and errors carry applied_then_rolled_back indexes plus the failure diagnostic. "
                + "Returns applied operations with AN handles, rendered bounds {x,y,width,height} per placement when readable, and non-blocking warnings[] for unresolved tag/Equipment references in display_value/touch_cicode/alarm_indicator, Genie substitutions, all V3.1 animation expressions (valid Cicode calls, literals, and macros never warn), static Pipe colours (renderer-black), and dark-theme effect_3d bevels.",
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
