---
name: citech-pid-graphics
description: Draw a Citect P&ID page: library Symbol discovery, bottom-anchor scaling, port-to-port 90-degree place_pipe routing, closed place_polygon fills, Symbol Sets, tank fill_level, Z-order, and single-batch $ref authoring.
---
# P&ID Graphics Guide — Symbols, Ports & Pipes, Fills, Symbol Sets

Served over MCP as `citech://guides/pid-graphics`. Read after
`citech://guides/hmi-layout-theme` (canvas/theme) and before
`citech://guides/instrumentation-trends-alarms` (gauges/trends/alarms).
Index: `citech://guides/hmi-design`.

## 1. Discover real library Symbols first

Never guess a symbol name from memory — a wrong name fails at placement
time after you've built the batch around it.

1. `search_graphics_library` with the equipment keyword (e.g. `pump`,
   `tank`, `valve`) on the target Project; use only names it returns.
2. For a Situational Awareness page shell, start from the template
   **`situational_awareness.blank@-HD1080`** (the blank `-HD1080`
   Situational Awareness template): correct 1920x1080 canvas, header/
   footer furniture, and theme tokens already applied.
3. Place a probe symbol, then `inspect_graphics_page` it: the reported
   `width`/`height` at `scale_x`/`scale_y` = 1 is the symbol's true
   native size — every scaling and port calculation below starts there.

## 2. Bottom-anchor & aspect-preserving scaling math

Library Symbols and Symbol Sets are **bottom-anchored**: the object's
bottom edge local origin is its anchor, so space symbols by their
*bottom* edge, not their top. Two symbols sharing a baseline share the
identical bottom `y`; columns share the identical `x`.

- Scale uniformly: `scale_x` and `scale_y` by the **same** factor.
  Aspect-preserved `scale_x`/`scale_y` math:
  `rendered_width = native_width * scale_x`,
  `rendered_height = native_height * scale_y`, with `scale_x == scale_y`.
  A stretched pump is a modelling error operators notice.
- Prefer integer-friendly scales (0.5, 1, 1.5, 2) so placed width/height
  land on whole pixels of the 8px grid.
- **Check actual `width`/`height` via `inspect_graphics_page`** after
  the first placement — do not trust the library header. Then compute
  each port/nozzle point from the *inspected* box (bottom-anchor: port
  Y = bottom − port offset in native units × scale) and **snap pipes
  cleanly onto nozzles**: pipe endpoints exactly on the inspected port
  points, equipment baselines sharing `y`, columns sharing `x`.

## 3. Port-to-port 90° multi-bend `place_pipe`

- Draw every process line as a multi-bend `place_pipe` point list:
  start exactly on the source symbol's port point, one bend per
  direction change (horizontal/vertical segments only, clean **90°**
  bends), end exactly on the destination port point. A pipe that stops
  a few pixels short of a vessel reads as disconnected at Runtime —
  **ports must touch**.
- Order the points left-to-right/top-to-bottom in flow direction; keep
  flow left-to-right (top-to-bottom for gravity feeds) page-wide. If a
  pipe must run right-to-left, flip the equipment — don't hide the
  reversal in piping.
- **Auto-fill:** `place_pipe` is auto-filled on TrueColor / fill
  animation — when you give a pipe a TrueColor `fill_color` or a
  `fill_color_animation`, the bridge enables `AttributeSetFill` itself;
  **no explicit `filled: true` is needed** (passing `filled: false`
  explicitly still wins and leaves the pipe unfilled, which is almost
  never what a process pipe wants).

## 4. Closed `place_polygon` flow arrows, flames & baffles

- Use closed `place_polygon` shapes for flow-direction arrows, burner
  flames, and baffle plates: a closed point list (first point repeated
  conceptually by closure) with TrueColor fill — closed polygons are
  likewise auto-filled on TrueColor/fill animation.
- Open polylines are *not* filled; if a shape must read as a solid
  arrow/flame/baffle at Runtime, it must be closed. Keep arrowheads
  small, on the flow path, in the flow token (`#06B6D4`); flames in the
  warning/alarm-adjacent warm tokens only when actually firing.

## 5. Symbol Sets (`on_off` / `multistate`) and tank `fill_level`

- **Symbol Sets:** place multi-state equipment with `place_symbol_set`
  in `on_off` mode (two states: stopped `#64748B` / running `#22C55E`)
  or `multistate` mode (N indexed states for multi-speed / multi-mode
  equipment), each state bound to a discovered library symbol (§1) and
  an expression over its Variable Tag. State colour goes on the symbol
  frame — status colour belongs on equipment state, not whole cards.
- **Tank `fill_level`:** vessels fill with the fill token (`#06B6D4`
  dark / muted blue-grey light) animated by `fill_level` from the level
  Variable Tag; the vessel outline stays neutral (`#334155` dark /
  `#9AA3AB` light), never status-coloured. Verify scaled vessel height
  via `inspect_graphics_page` (§2) so level % maps to real pixels.

## 6. Z-order stack (back → front)

Author in this order — placement order *is* initial Z-order:

1. Page canvas / background
2. Background cards & panels
3. Pipes (behind equipment, ports touching nozzles)
4. Symbols / vessels / equipment
5. Readouts, labels, KPI text
6. Interactive controls (buttons, sliders) — always front-most

Cards → pipes → equipment → text → interactive controls. Use later
`arrange_objects` only to correct mistakes. A legend is the one
deliberate exception to "text last": build it with `group_objects`
(§7) so the whole legend moves as one.

## 7. Single-batch `$ref` + inline `properties` recipe

Author the whole P&ID in **one** atomic `mutate_graphics_page` batch —
one Snapshot Backup, one save, one rollback domain:

1. `set_page_properties` first (theme canvas, title, dimensions).
2. Place background cards, each with `"ref": "tank_card"` and inline
   `properties` (fill/border colours) — no follow-up styling round-trip.
3. Place pipes, then equipment (symbols/Symbol Sets), each with a `ref`
   (`"ref": "pump_101"`) and inline `properties` for static styling and
   animation bindings. Inline `properties` reuse the exact
   `set_properties` allow-list; never put `x`/`y` inside inline
   properties — coordinates belong on the placement itself.
4. Place readouts/labels with inline `display_value` (+ `display_format`
   where supported); place buttons/sliders last.
5. Later in-batch touches use `"$ref_name"` targets
   (`set_properties` `an: "$pump_101"`, `delete_objects`
   `ans: ["$old_card"]`). Refs are backward-only, unique
   (case-insensitive), resolved by the bridge — no
   place → inspect → mutate round-trips. Response `refs` maps every
   name to its AN for the next batch.
6. `group_objects` the legend (and any repeated instrument cluster)
   inside the same batch with a `ref`, so QA can move/verify it as one
   unit and the next batch can address it via `"$legend"`.

## 8. Safe `.bmp`/`.jpg` `import_image`

- `import_image` accepts only raster `.bmp`/`.jpg` images. Import a
  scanned vendor drawing or site photo as background evidence only —
  redraw process geometry with native pipes/symbols on top; never ship
  a picture-of-a-P&ID as the live screen.
- Keep imported images behind everything (Z-order step 2), check their
  inspected `width`/`height` against the canvas with
  `inspect_graphics_page`, and size them to the 8px grid. PNG/GIF
  imports are rejected — convert to `.bmp` or `.jpg` first.

## 9. P&ID checklist

- [ ] Every symbol name came from `search_graphics_library`; shell from
      `situational_awareness.blank@-HD1080` where SA applies.
- [ ] `scale_x == scale_y`; inspected `width`/`height` used for port math.
- [ ] Every `place_pipe` touches both ports; 90° bends only.
- [ ] Arrows/flames/baffles are closed `place_polygon`, auto-filled.
- [ ] Symbol Sets `on_off`/`multistate`; tank `fill_level` animated.
- [ ] Z-order: cards → pipes → equipment → text → controls; legend grouped.
- [ ] One `$ref` + inline `properties` batch; QA via `visual-qa`.
