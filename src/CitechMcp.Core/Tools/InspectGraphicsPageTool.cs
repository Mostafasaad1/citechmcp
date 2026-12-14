using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>inspect_graphics_page</c>: one Graphics Page's objects by AN
    /// plus its identity block.
    /// </summary>
    public static class InspectGraphicsPageTool
    {
        public const string ToolName = "inspect_graphics_page";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Inspect a Graphics Page's objects by AN (Animation Number) through the Graphics Builder bridge. "
                + "Arguments: project_name, page_name (required). "
                + "The page must exist (live PAGES row or .ctg file in the Project or its Include chain, resolved own-Project-first) or the call fails not_found before Builder is attached. "
                + "Returns page_name, page identity block (name, source_project, has_file, has_pages_row, orphan_file, missing_file, template, title, alias), "
                + "objects (an/animation_number, object_type, class), object_count. "
                + "Objects also carry class-gated rich read-back when the Builder read succeeds (ADR 0015 Lane C): all classes x/y/width/height/fill_color/line_color; SquareV3/CircleV2 fill_on_color_ex/fill_off_color_ex and line_on_color_ex/line_off_color_ex; structured TrueColor hex read-back fill_color_hex/fill_flash_color_hex, line_color_hex/line_flash_color_hex, text_color_hex/text_flash_color_hex (\"#RRGGBB\"; flash hex only when flashing; legacy -1 palette sentinel is omitted, never surfaced as a colour); non-Genie visibility, alarm_indicator{enabled,expr,frame_color,border_width,border_padding,border_is_inside,flag_enabled,flag_location,equip_hierarchy,include}, touch{action,expression,log_message,repeat_rate (omitted when 0), down/up/repeat multi-action sub-blocks when configured}, access_general{name,description,tooltip,area,privilege,log_device}, movement/scaling{horizontal,vertical axes}/rotation/slider{horizontal,vertical,rotational} transformation read-back (only axes with non-empty expressions; range_enabled or continuous_update, range_min/range_max, offset_min/offset_max, centre fields where applicable), access{name,description,tooltip,area,privilege,log_device,disable{expression,insufficient_privilege,style}} (omitted when default-empty); "
                + "Text-class only (exact class 'Text'; never probed on other classes) text/text_color/text_font/text_font_size/text_on_color_ex/text_off_color_ex and display_value{type,values}; "
                + "gated V3.1 animation read-back: fill_color_animation{mode,expressions,range_enabled,range_min,range_max,states[{index,color,limit?,operator?}]} (omitted when un-animated), fill_level{expression,range_enabled,range_min,range_max,offset_min,offset_max,direction,direction_code,background_color?} (compatible classes only), display_states{mode,expressions,states[{index,text}]} (Text-class only, only for display type on_off/multistate with a non-empty expression); "
                + "Button-class only button{type,text,text_font,library,symbol_name,custom_fill_color}; Genie-class only genie_library/genie_name/genie_kind; "
                + "Set-class only symbol_set{type,type_code,mode,expressions,symbols:[{state_index,library_name,symbol_name,project_name/project}]} emitted only when at least one expression or assigned frame exists (cleared/non-Set objects omit it); "
                + "ticket #52 compact visual styling (non-Genie, class-gated in the bridge; defaults omitted): Text-class text_style, text_align, display_format; line_width, line_style, rectangle_style + corner_radius (SquareV3), filled, gradient{mode,color} (SquareV3/CircleV2), effect_3d{style,depth,shadow/highlight/lowlight colors}, ellipse_style/start_angle/end_angle (CircleV2); "
                + "ticket #53 (ADR-0021 §6) Pipe/PolyLineV2 points:[{x,y}] (PolyLineV2 also closed) and Trend-class trend{samples,pixels_per_sample,pens:[{index,expression,color}]}; "
                + "ticket #54 (ADR-0021 §9) compact additive page_appearance{background_color/hex,width,height,resolution,titlebar,style,template,non-empty metadata/page_events}; "
                + "ticket #59 (ADR-0022) default deterministic layout_diagnostics{object_count,content_bounds,min_x/min_y/max_x/max_y when any object has geometry,text_overlaps[{an_a,an_b,overlap_width,overlap_height,text_a?,text_b?}] with text_overlap_count (Text-vs-Text and non-centered Text-vs-Button collisions only; Text inside SquareV3/CircleV2 cards is ignored), and when page_appearance width/height are known canvas_width/canvas_height/canvas_coverage_pct/out_of_bounds/clipped_objects} computed from already-read geometry with zero extra Builder calls; "
                + "issue #64 (ADR-0023) layout_diagnostics v2 adds object_overlaps[{an_text,an_other,other_type,overlap_width,overlap_height,text?}] with object_overlap_count (Text vs foreground Set/Symbol/Genie/Pipe/PolyLineV2/Trend/Bitmap/Group and unfilled/arc CircleV2, using glyph-aware text bounds; deliberate card/button containment excluded), occupancy_coverage_pct (32px foreground grid, cards excluded) and card_emptiness[{an,x,y,width,height,empty_area_pct}] (16px interior grid), pipe_endpoints_unattached[{an,endpoint,x,y,nearest_distance_px?}] (16px attach tolerance), active_theme inferred from page background plus off_palette_colors[{hex,in_other_theme,animation_numbers}] against citech://guides/theme.json, and contrast_issues[{an,text?,text_color,background_color,contrast_ratio,min_required,flash?}] for WCAG text contrast below 4.5:1 including flashing fills. "
                + "Unreadable per-field values are omitted, never invented; Super Genie placement remains ruled out (ADR 0015 Lane D). "
                + "Builder project-mismatch and modal-dialog errors propagate, and an RPC session loss mid-inspection fails internal_error with the session marked unverified.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "page_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).InspectGraphicsPage(arguments);
                });
        }
    }
}
