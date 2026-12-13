# CitechMCP V3.2 Specification — Graphics Builder Design & Visual Authoring

**Status**: `ready-for-agent`

## Problem Statement

With V1–V3.1 complete (55 tools), **CitechMCP** can engineer full Citect SCADA 2018 R2 **Projects**, discover real industrial **Symbols** and **Templates**, wire all 10 runtime **Animation** families, configure **Computer Setup**, and prove live animated **Runtime** screens. However, Graphics Builder design quality and layout ergonomics still have major gaps that make generated pages look like basic wireframes:

1. **No typography or styled buttons**: Text and numeric readouts are stuck at default font/size/alignment with no bold headings, centered KPI values, or numeric format strings; buttons are stuck as plain grey boxes with no custom up/down colours or symbol icons.
2. **No modern shape styling**: Rectangles, cards, and vessels lack rounded corners, gradients, border width/style (including borderless cards), explicit fill toggle, 3D raised/sunken panels, and full **Alarm Indicator** styling.
3. **No real P&ID piping, polygons, live Trend Objects, or image import**: `line_pipe` only draws a single straight segment (no multi-bend process pipes), there are no polygons/polylines or arc/pie sectors, no live embedded multi-pen **Trend Objects**, and no image/logo import.
4. **No Z-order layering, orientation, grouping, or scaling**: Agents cannot bring labels in front of cards, send backgrounds behind symbols, flip/rotate symbols to match flow direction, combine objects into a **Group**, or scale small library **Symbols**/**Symbol Sets** cleanly.
5. **No page-level canvas appearance or events**: Pages stay stuck on the default light background with no way to set dark industrial canvases (`#0F172A`), canvas dimensions, page title/scan time/navigation, or page lifecycle events.
6. **Multi-round-trip authoring friction & no built-in HMI design guide**: Placing and styling objects requires separate place → inspect ANs → mutate round-trips, and agents have no built-in ISA-101 / SCADA visual design guide available over MCP.

## Solution

**CitechMCP V3.2** upgrades Graphics Builder into a full visual SCADA authoring engine on top of the existing 32-bit (`x86`) `.NET Framework 4.8` server with **zero new top-level tools** (staying at **55 tools**), 100% V1–V3.1 backwards compatibility, and one new built-in MCP Resource (ADR-0021):

1. **Typography & Styled Buttons**: Add `font`, `font_size`, `text_style`, `text_align`, `display_format`, and `button` styling (`text`, `font`, `library_name`, `symbol_name`, `fill_color_up`, `fill_color_down`) to `mutate_graphics_page` and `inspect_graphics_page`.
2. **Shape Styling, Effects & Full Alarm Indicator**: Add `corner_radius`, `gradient` (`mode`, `color`, `flash_color`), `line_width`, `line_style`, `filled`, `effect_3d`, ellipse `start_angle`/`end_angle`/`ellipse_style`, and full `alarm_indicator` visual styling (`frame_color`, `border_width`, `border_padding`, `border_is_inside`, `flag_enabled`, `flag_location`, `equip_hierarchy`, `include`).
3. **Real P&ID Geometry, Live Trend Objects & Image Import**: Add `place_pipe` (multi-vertex `points[]`), `place_polygon` (`points[]`, `closed`), `place_trend` (up to 8 TrueColor pens with sample count & pixel spacing), and `import_image` (validated absolute path, Spike-verified extension allow-list, `<= 16 MB` cap).
4. **Layout, Z-Order, Orientation, Grouping & Scaling**: Add `arrange_objects` (`z_order`, `rotate_90`, `mirror_horizontal`, `mirror_vertical`, `lock`/`unlock`), `group_objects` / `ungroup_object`, and Spike-verified high-level `scale_x` / `scale_y` (and `rotate_deg`) anchored at `(x, y)` via `AttributeTransformationMatrixPut`.
5. **Merge-Safe Page Canvas & Events (`set_page_properties`)**: Add `set_page_properties` inside `mutate_graphics_page` (reading `PageAppearanceGetEx` / `PageEventsGetEx` first and merging only caller-supplied fields so linked **Templates** and unrelated settings are never wiped) plus page appearance/metadata read-back in `inspect_graphics_page`.
6. **Single-Batch Ergonomics & Built-In HMI Design Guide**: Support optional inline `properties` directly on placement operations, intra-batch symbolic `$ref` handles (`ref: "card"` → `an: "$card"` / `ans: ["$card", "$title"]` with `refs` map in response), and expose an ISA-101 / Situational Awareness HMI design guide as MCP Resource `citech://guides/hmi-design` (plus companion agent design doc).

## User Stories

### Typography, Buttons & Shape Styling
1. As an AI agent, I want to style Text and Number objects with `font`, `font_size`, `text_style` (bold/italic/underline), `text_align` (left/center/right), and numeric `display_format`, so that SCADA screens have clear visual hierarchy and legible KPI readouts.
2. As an AI agent, I want to style buttons with custom `fill_color_up` / `fill_color_down` TrueColor, `font`, or library **Symbol** icons (`PropertiesButtonPutEx`), so that operator controls match the HMI palette instead of plain grey boxes.
3. As an AI agent, I want to configure `corner_radius`, `gradient` fills, `line_width`, `line_style` (including `"none"` for borderless cards), `filled`, `effect_3d`, ellipse arc angles, and full `alarm_indicator` frame/border/flag styling, so that panels, vessels, and indicators look clean and modern.

### P&ID Geometry, Live Trend Objects & Image Import
4. As an AI agent, I want to draw multi-bend process pipes (`place_pipe` with `points[]`) and custom polygons/polylines (`place_polygon` with `points[]`, `closed`), so that pumps, valves, and tanks connect with authentic P&ID piping, arrows, and hoppers.
5. As an AI agent, I want to place and configure live embedded multi-pen **Trend Objects** (`place_trend` + `set_properties.trend` with up to 8 TrueColor pens, `samples`, and `pixels_per_sample`), so that operators see real-time scrolling process curves right on the overview page.
6. As an AI agent, I want to import validated plant logos or diagram images (`import_image` with path/extension/size guards), so that SCADA screens can include brand assets or P&ID backgrounds safely.

### Layout, Layering, Orientation, Scaling & Grouping
7. As an AI agent, I want to control Z-order (`front`/`back`/`forward`/`backward`), rotate/mirror objects (`rotate_90`, `mirror_horizontal`, `mirror_vertical`), and lock/unlock objects (`arrange_objects`), so that background cards stay behind labels and process symbols align with pipe flow direction.
8. As an AI agent, I want to group and ungroup objects (`group_objects`, `ungroup_object`) and scale objects cleanly around their `(x, y)` anchor (`scale_x`, `scale_y` on Spike-verified classes), so that small industrial **Symbols** and **Symbol Sets** fit proportionally on HD1080 layouts.

### Page Canvas, Batch Ergonomics & Built-In Design Guide
9. As an AI agent, I want `set_page_properties` to merge-safely set page `background_color` (TrueColor/flashing), dimensions, `title`, `description`, `area`, `scan_time`, `previous_page`/`next_page`, `cluster`, and `page_events` inside the same atomic `mutate_graphics_page` batch without losing the page's **Template**.
10. As an AI agent, I want inline `properties` on `place_*` ops and intra-batch symbolic `$ref` handles (`"ref": "tank_card"` → `"an": "$tank_card"`), so I can design, style, layer, and group an entire SCADA screen in a single atomic batch with one **Snapshot Backup**.
11. As an AI agent, I want `inspect_graphics_page` to return compact, additive `page_appearance` and V3.2 object styling / **Trend Object** read-back (omitting default/zero values) so I can verify and refine layouts cleanly.
12. As an AI agent, I want a built-in ISA-101 / Situational Awareness HMI design guide exposed as an MCP Resource (`citech://guides/hmi-design`) and repo doc, so every agent driving **CitechMCP** follows consistent grid, palette, typography, P&ID alignment, and visual QA practices.

## Implementation Decisions

- **Zero New Top-Level Tools (55 Tools Preserved, ADR-0021)**: All V3.2 design operations extend `mutate_graphics_page` (`place_pipe`, `place_polygon`, `place_trend`, `import_image`, `arrange_objects`, `group_objects`, `ungroup_object`, `set_page_properties`, plus inline `properties` and `$ref` handles) and all read-backs extend `inspect_graphics_page`.
- **Single-Batch `$ref` Resolution & Inline Placement Styling**:
  - Pre-validation enforces `ref` syntax (`^[A-Za-z_][A-Za-z0-9_-]{0,63}$`), uniqueness, and strict backward-only `$ref` resolution (duplicate, forward, self, or unknown `$ref` fails `validation_failed` with zero Builder calls).
  - Inline `properties` on placements reuses the exact `set_properties` parser, validator, compatibility matrix, and ADR-0004 `PlainTokenReference` warnings (rejecting duplicate `x`/`y` inside inline `properties`).
- **Merge-Safe Page Properties & Image Guard**:
  - `set_page_properties` reads `PageAppearanceGetEx` / `PageEventsGetEx` first and merges only caller-supplied fields before calling `PageAppearanceSetEx` / `PageEventsPutEx`.
  - `import_image` validates an existing absolute file path, Spike-verified extension allow-list, and `<= 16 MB` size cap offline before contacting Graphics Builder.
- **Built-In MCP Resource (`citech://guides/hmi-design`)**: Served directly through the existing MCP `resources/list` and `resources/read` handlers (already advertised in server capabilities) alongside a readable repo guide in `docs/agents/hmi-design-guide.md`.
- **Mandatory Phase-0 Design COM Spike First**: Lock all raw enum codes (`AttributeTextStyle`, `AttributeTextJustification`, `AttributeLineStyle`, `AttributeGradientMode`, `Attribute3dEffects`, `AttributeEllipseStyle`, `AttributePolygonOpen`, `AlarmIndicator*`), `PropertiesButtonPutEx`, multi-vertex `DrawPipe*`/`DrawPolygon*`, 26-arg `PropertiesTrendPutEx`/`GetEx`, `PageImport`, `Position*` Z-order/mirror/rotate, `PageGroupSelectedObjects` AN/class behavior, `AttributeTransformationMatrixPut` anchor-preserving scaling math & class support, and `PageAppearanceSetEx`/`PageEventsPutEx` template-preservation behavior in an ADR-0021 addendum before writing production code.

## Testing Decisions

- **Reuse Existing Highest Seams (Zero New Seams)**:
  1. **Core & MCP Dispatch Seam (`IGraphicsBuilderBridge` via `ToolRegistry.Dispatch` + MCP Resource Registry)**: Offline tests for `$ref` validation/resolution (duplicate/forward/self/unknown rejection), inline placement `properties`, all new placement & styling schemas, `import_image` path/extension/size guards, `set_page_properties` validation, non-blocking ADR-0004 expression warnings (including **Trend Object** pen expressions and page events), and `citech://guides/hmi-design` resource read.
  2. **COM Bridge Seam (`IComInvoker` with scripted fake)**: Exact COM call sequences for typography, `PropertiesButtonPutEx`, corners/gradients/borders/3D/alarm-indicator styling, multi-vertex `DrawPipe*`/`DrawPolygon*`, 26-arg `PropertiesTrendPutEx`/`GetEx`, `PageImport`, Z-order/rotate/mirror/group/ungroup/lock, anchor-preserving `AttributeTransformationMatrixPut`, merge-safe `PageAppearanceGetEx`→`SetEx` and `PageEventsGetEx`→`PutEx`, RPC session-loss rethrow, and compact gated `inspect_graphics_page` read-back.
  3. **Live Visual Done Gate (opt-in `[LiveFact]` against Citect SCADA 2018 R2 + live Modbus TCP in isolated temp `--user-root`)**: Author a modern dark-theme ISA-101 / P&ID SCADA page using the built-in design guide (dark `#0F172A` canvas, rounded gradient cards, bold typography hierarchy, 3D multi-bend pipes connecting scaled industrial **Symbol Sets**, styled custom-color buttons, live multi-pen **Trend Object**, Z-order layering, and V3.1 animations), verify `inspect_graphics_page` round-trip, 0-error compile, and live Runtime screenshots visually proving production-grade HMI design.

## Out of Scope (Deferred)

- Authoring new custom **Genies**, **Super Genies**, or **Templates** (`PageNewTemplate`, `PageSaveAsEx` library authoring).
- Keyboard shortcut tables (`PropertiesInputKeyboardPutEx`, `PageKeyboardCommandsPut`) and `DrawCicodeObject` / ActiveX / Process Analyst controls.
- **V4 Roadmap**: **Equipment Types** & Equipment Update engine, operational/security tables (**Devices**, **Events**, **Labels**, **Users/Roles**), live CtAPI active alarm & historical trend queries, `.ctz` archive backup/restore packaging, and cross-reference project auditing (`audit_project`).

## Further Notes

- Companion domain documentation: `GLOSSARY.md` (**Trend Object**, **Group**), ADR-0021 (extending ADR-0008 and ADR-0020), and `docs/agents/hmi-design-guide.md` (mirrored via MCP Resource `citech://guides/hmi-design`).
- All existing safety invariants (**System Project** write block, **Studio Lockout**, **Runtime Lockout**, **Runtime Write Gate**, per-**Project** locks, `.ctg` **Snapshot Backups**, atomic rollback) apply unchanged.
