# P&ID Graphics Guide — Symbols, Ports & PolyLineV2 Runs, Fills, Symbol Sets

Served over MCP as `citech://guides/pid-graphics`. Read after
`citech://guides/hmi-layout-theme` (canvas/theme) and before
`citech://guides/instrumentation-trends-alarms` (gauges/trends/alarms).
Index: `citech://guides/hmi-design`. Palette: `citech://guides/theme.json`.

## 1. Discover real library Symbols first

Never guess a symbol name from memory — a wrong name fails at placement
time after you've built the batch around it.

1. `search_graphics_library` with the equipment keyword (e.g. `pump`,
   `tank`, `valve`) on the target Project; use only names it returns.
2. Page shell by theme (ADR-0023 Probe 3): dark themes
   (`isa101_dark` / `vivid_dark`) create from `template_name:
   "standard.blank"` (`PageNew("Include","Standard","blank",2,true,true)`)
   + `set_page_properties(width: 1920, height: 1080, background_color:
   "#0F172A")` for zero 150px empty SA header band; `isa101_light`
   pairs with **`situational_awareness.blank@-HD1080`**.
3. Place a probe symbol, then `inspect_graphics_page` it: the reported
   `width`/`height` at `scale_x`/`scale_y` = 1 is the symbol's true
   native size — every scaling and port calculation below starts there.

## 2. Symbol anchors & aspect-preserving scaling (ADR-0023 Probe 3)

`place_symbol` and `place_symbol_set` support
**`anchor: "top_left"` (the default)** — the placement point is the
symbol's top-left corner, so symbols never climb upward into card
headers. `anchor: "bottom_left"` is the explicit legacy mode only.
Both placements return the rendered **`bounds: { x, y, width, height }`**
— compute every port/nozzle point from those returned bounds (and
`inspect_graphics_page`), never from the library header alone.

- Scale uniformly: `scale_x` and `scale_y` by the **same** factor.
  Aspect-preserved `scale_x`/`scale_y` math:
  `rendered_width = native_width * scale_x`,
  `rendered_height = native_height * scale_y`, with `scale_x == scale_y`.
  A stretched pump is a modelling error operators notice.
- Prefer integer-friendly scales (0.5, 1, 1.5, 2) so placed width/height
  land on whole pixels of the 8px grid.
- Snap pipes cleanly onto nozzles: pipe endpoints within **≤ 16px** of
  the equipment port (verified by `layout_diagnostics.
  pipe_endpoints_unattached`), equipment baselines sharing `y`,
  columns sharing `x`.

## 3. Static coloured runs: `PolyLineV2` — static `Pipe` is black (Probe 2)

**ADR-0023 Probe 2 pipe truth:** static `Pipe` renders `(0,0,0)` black
in Builder **and** Runtime under every static colour lane tested
(TrueColor fill/line, legacy palette, `line_width` 1..20, with or
without `effect_3d`). The renderer ignores the stored static colours —
`effect_3d` on a pipe merely makes the always-black pipe thicker.

- **Static coloured process runs:** use
  **`place_polygon(closed: false)` (`PolyLineV2`)** with `line_width` +
  `line_color` for port-to-port 90° multi-bend runs (horizontal/
  vertical segments only, flow left-to-right, top-to-bottom for gravity
  feeds). `PolyLineV2` renders exact colours in Builder and Runtime.
- **`place_pipe` ONLY when driven by dynamic `fill_color_animation`**
  (flow/fill animation, never static colour), and **never with
  `effect_3d`**. A static-colour `place_pipe` ships a black pipe.
- Endpoints: start exactly on the source port (from returned
  `bounds:`), one bend per direction change, end exactly on the
  destination port — within ≤ 16px or `pipe_endpoints_unattached`
  flags it. A run stopping a few pixels short reads as disconnected
  at Runtime — **ports must touch**.
- **Auto-fill:** closed shapes are auto-filled on TrueColor / fill
  animation — when you give a closed polygon a TrueColor `fill_color`
  or a `fill_color_animation`, the bridge enables `AttributeSetFill`
  itself; **no explicit `filled: true` is needed** (passing
  `filled: false` explicitly still wins).

## 4. Closed `place_polygon` flow arrows, flames & baffles

- Use closed `place_polygon` shapes for flow-direction arrows, burner
  flames, and baffle plates: a closed point list with TrueColor fill —
  closed polygons are likewise auto-filled on TrueColor/fill animation.
- Open polylines (`place_polygon(closed: false)`) are *not* filled; if
  a shape must read as a solid arrow/flame/baffle at Runtime, it must
  be closed. Keep arrowheads small, on the flow path, in the theme's
  fluid token (`#0E7490` isa101_dark / `#06B6D4` vivid_dark — see
  `theme.json`); flames in warm tokens only when actually firing.

## 5. Symbol Sets (`on_off` / `multistate`) and tank `fill_level`

- **Symbol Sets:** place multi-state equipment with `place_symbol_set`
  (`anchor: "top_left"` default, §2) in `on_off` mode (two states:
  stopped / running in the active theme's tokens — `isa101_dark`
  stopped `#475569` / running `#E2E8F0`; `vivid_dark` stopped
  `#64748B` / running `#22C55E`) or `multistate` mode (N indexed
  states), each state bound to a discovered library symbol (§1) and an
  expression over its Variable Tag. State colour goes on the symbol
  frame — status colour belongs on equipment state, not whole cards.
- **Tank `fill_level`:** vessels fill with the theme fluid token
  (`#0E7490` isa101_dark / isa101_light, `#06B6D4` vivid_dark) animated
  by `fill_level` from the level Variable Tag; the **vessel
  empty-portion outline must remain visible** (`#334155` or `#475569`
  border on the `#1E293B` card — never dark-on-dark invisible, never
  status-coloured). Verify scaled vessel height via the returned
  `bounds:` so level % maps to real pixels.

## 6. Z-order stack (back → front)

Author in this order — placement order *is* initial Z-order:

1. Page canvas / background
2. Background cards & panels
3. Pipes / PolyLineV2 runs (behind equipment, ports touching nozzles)
4. Symbols / vessels / equipment
5. Readouts, labels, KPI text
6. Interactive controls (buttons, sliders) — always front-most

Cards → runs → equipment → text → interactive controls. Use later
`arrange_objects` only to correct mistakes. A legend is the one
deliberate exception to "text last": build it with `group_objects`
(§7) so the whole legend moves as one.

## 7. Single-batch `$ref` + inline `properties` recipe

Author the whole P&ID in **one** atomic `mutate_graphics_page` batch —
one Snapshot Backup, one save, one rollback domain:

1. `set_page_properties` first (theme canvas, title, dimensions).
2. Place background cards, each with `"ref": "tank_card"` and inline
   `properties` (fill/border colours) — no follow-up styling round-trip.
3. Place runs (`place_polygon(closed: false)` PolyLineV2), then
   equipment (`place_symbol` / `place_symbol_set` with
   `anchor: "top_left"`), each with a `ref` (`"ref": "pump_101"`) and
   inline `properties` for static styling and animation bindings.
   Inline `properties` reuse the exact `set_properties` allow-list;
   never put `x`/`y` inside inline properties — coordinates belong on
   the placement itself.
4. Place readouts/labels with inline `display_value` (+ `display_format`
   where supported); place buttons/sliders last.
5. Later in-batch touches use `"$ref_name"` targets
   (`set_properties` `an: "$pump_101"`, `delete_objects`
   `ans: ["$old_card"]`). Refs are backward-only, unique
   (case-insensitive), resolved by the bridge — no
   place → inspect → mutate round-trips. Response `refs` maps every
   name to its AN for the next batch, and each placement returns
   rendered `bounds:` for port math in the next batch.
6. `group_objects` the legend (and any repeated instrument cluster)
   inside the same batch with a `ref`, so QA can move/verify it as one
   unit and the next batch can address it via `"$legend"`.

## 8. Safe `.bmp`/`.jpg` `import_image`

- `import_image` accepts only raster `.bmp`/`.jpg` images. Import a
  scanned vendor drawing or site photo as background evidence only —
  redraw process geometry with native runs/symbols on top; never ship
  a picture-of-a-P&ID as the live screen.
- Keep imported images behind everything (Z-order step 2), check their
  inspected `width`/`height` against the canvas with
  `inspect_graphics_page`, and size them to the 8px grid. PNG/GIF
  imports are rejected — convert to `.bmp` or `.jpg` first.

## 9. P&ID checklist

- [ ] Every symbol name came from `search_graphics_library`; shell by
      theme (`standard.blank` dark / SA template light).
- [ ] `anchor: "top_left"` (default); port math from returned
      `bounds:`; `scale_x == scale_y`.
- [ ] Static coloured runs are `PolyLineV2` (`place_polygon(closed:
      false)`); `place_pipe` only with dynamic `fill_color_animation`,
      never `effect_3d`; every endpoint within ≤ 16px of its port.
- [ ] Arrows/flames/baffles are closed `place_polygon`, auto-filled.
- [ ] Symbol Sets `on_off`/`multistate`; tank `fill_level` animated
      with a visible empty-portion outline.
- [ ] Z-order: cards → runs → equipment → text → controls; legend grouped.
- [ ] One `$ref` + inline `properties` batch; QA via `visual-qa`
      (`pipe_endpoints_unattached` must be empty).
