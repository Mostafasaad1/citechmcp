---
name: citech-pid-graphics
description: Use when drawing a Citect P&ID page (library Symbols/Symbol Sets, vessel fill_level, process runs between equipment ports) and you need anchor/bounds placement plus PolyLineV2 runs that render coloured at Runtime.
---

# Playbook: Wire a P&ID Page That Renders Coloured at Runtime

Canonical reference: `citech://guides/pid-graphics` · Palette:
`citech://guides/theme.json` · Layout/theme: `citech://guides/hmi-layout-theme` ·
Golden showcase: `examples/operator-hmi-v34/`

## Workflow (step-by-step)

1. `search_graphics_library` for every symbol (`pump`, `tank`,
   `valve`…) — never guess a name. Probe-place one symbol and read its
   native size with `inspect_graphics_page`.
2. Page shell by theme: dark → `template_name: "standard.blank"`
   (`PageNew("Include","Standard","blank",2,true,true)`) +
   `set_page_properties(width: 1920, height: 1080, background_color: "#0F172A")`;
   `isa101_light` → `situational_awareness.blank@-HD1080`.
3. Place equipment with **`anchor: "top_left"`** (default on
   `place_symbol` / `place_symbol_set`) and uniform `scale_x == scale_y`.
   Record the returned rendered **`bounds: { x, y, width, height }`** —
   all port math comes from bounds, so symbols never climb into card
   headers.
4. Route static coloured process runs as
   **`place_polygon(closed: false)` (`PolyLineV2`)** with `line_width`
   + `line_color`: 90° bends only, flow left-to-right, endpoints
   within ≤16px of the nozzles taken from `bounds:`. Static `Pipe`
   renders `(0,0,0)` black in Builder **and** Runtime (Probe 2) — use
   `place_pipe` **only** when driven by dynamic
   `fill_color_animation`, never with `effect_3d`.
5. Closed `place_polygon` for flow arrows/flames/baffles (auto-filled
   on TrueColor/animation; open polylines are not filled).
6. Symbol Sets `on_off`/`multistate` over Variable Tags; tank
   `fill_level` over the level tag with a **visible empty-portion
   outline** (`#334155`/`#475569` border on `#1E293B` card).
7. One atomic `mutate_graphics_page` batch (`$ref` + inline
   `properties`, Z-order cards → runs → equipment → text → controls);
   `group_objects` legends. `import_image` only `.bmp`/`.jpg` backing
   evidence behind native geometry.
8. Verify: `layout_diagnostics.pipe_endpoints_unattached` empty +
   `citech-visual-qa` rubric pass.

### Copy-paste recipe — anchored pump + PolyLineV2 coloured run

```json
{
  "tool": "mutate_graphics_page",
  "arguments": {
    "project_name": "<Project>",
    "page_name": "BoilerPip",
    "operations": [
      { "op": "place_primitive", "ref": "tank_card", "primitive_type": "rectangle", "x": 24, "y": 112, "width": 1240, "height": 560, "properties": { "fill_color": "#1E293B", "line_color": "#334155" } },
      { "op": "place_symbol", "ref": "pump_101", "library": "<library-from-search>", "symbol": "<symbol-from-search>", "x": 240, "y": 360, "scale_x": 1.5, "scale_y": 1.5, "properties": { "anchor": "top_left" } },
      { "op": "place_polygon", "ref": "run_pump_tank", "closed": false, "points": [ { "x": 360, "y": 424 }, { "x": 640, "y": 424 }, { "x": 640, "y": 520 }, { "x": 880, "y": 520 } ], "properties": { "line_width": 6, "line_color": "#0E7490" } },
      { "op": "place_symbol_set", "ref": "tank_101", "x": 880, "y": 360, "properties": { "anchor": "top_left", "fill_level": { "expression": "Tank101_Level" } } }
    ]
  }
}
```

Recompute the run endpoints from the returned `bounds:` of each
placement in your real project (nozzle = bounds edge point), keeping
every endpoint within ≤16px of its port.

## Decision Tree — If you see X, do Y

- **If you see** a black process run at Runtime → **do** replace static
  `place_pipe` with `place_polygon(closed: false)` (`PolyLineV2`)
  `line_width` + `line_color`; reserve `place_pipe` for dynamic
  `fill_color_animation` only.
- **If you see** a symbol overlapping the card header above it →
  **do** place with `anchor: "top_left"` and re-read `bounds:`.
- **If you see** `pipe_endpoints_unattached` entries → **do** extend
  the named endpoint onto the nozzle (≤16px) from the returned
  `bounds:` and re-inspect.
- **If you see** an invisible vessel outline → **do** set the empty-
  portion border to `#334155`/`#475569` on the `#1E293B` card.
- **If you see** a stretched pump → **do** set `scale_x == scale_y`
  (aspect-preserved) and re-derive ports from `bounds:`.

## Anti-Pattern Table (Bad vs Good)

| BAD — anti-pattern | Why it fails | GOOD — do this instead |
|---|---|---|
| BAD: black static Pipe run (`place_pipe` + static colour) | Pipe renderer ignores static colours — `(0,0,0)` in Builder & Runtime | BAD example fixed: `PolyLineV2` run with `line_width` + `line_color` |
| BAD: `effect_3d` on pipes/cards | Thickens the black pipe; white Win32 bevels on dark cards | No `effect_3d` on dark themes; flat `#334155` hairlines |
| BAD: floating disconnected valves | Endpoints >16px from nozzles fail `pipe_endpoints_unattached` | Snap endpoints onto `bounds:` ports, verify ≤16px |
| BAD: bottom-anchored symbols climbing into headers | Legacy anchor grows upward from `y` | `anchor: "top_left"` (default) + returned `bounds:` |
| BAD: picture-of-a-P&ID via `import_image` as the screen | Dead pixels, no live state/animation | `.bmp`/`.jpg` evidence only, redrawn with native geometry on top |
| BAD: dark-on-dark invisible vessel outline | Empty portion vanishes into the card | `#334155`/`#475569` border, always visible |

Copy the connected, coloured layout of `examples/operator-hmi-v34/`
before inventing routing styles.
