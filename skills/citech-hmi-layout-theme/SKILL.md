---
name: citech-hmi-layout-theme
description: Use when laying out or theming a 1920x1080 Graphics Page (grid, header/footer bars, theme.json palette choice, centered text, flat dark buttons, safe START/STOP faceplates) and you need exact rectangles and JSON recipes instead of improvising coordinates.
---

# Playbook: Lay Out & Theme a Graphics Page

Canonical reference: `citech://guides/hmi-layout-theme` · Palette:
`citech://guides/theme.json` · Exact rectangles: MCP Prompt
`layout_grid` · Index: `citech://guides/hmi-design` · Golden
showcase: `examples/operator-hmi-v34/`

## Workflow (step-by-step)

1. Call **`layout_grid`** (`prompts/get`) with `archetype`
   (`overview|unit|trend|faceplate`), `theme`
   (`isa101_dark|isa101_light|vivid_dark`), optional `card_count`.
   Use its rectangles verbatim — never improvise coordinates.
2. Envelope: `x: 24..1896, y: 24..1056`, all edges multiples of 8px,
   16px gutters. **72px Header Bar** `x=24, y=24, w=1872, h=72`
   (title, live clock, active alarm banner, navigation); **56px
   Footer Bar** `x=24, y=1000, w=1872, h=56`; body `y=112..984`.
3. Pick exactly one `theme.json` theme (`isa101_dark` default quiet:
   canvas `#0F172A`, card `#1E293B`, border `#334155`, text `#F8FAFC`,
   muted `#94A3B8`, running `#E2E8F0`, fluid `#0E7490`, alarm_high
   `#DC2626`; `isa101_light` canvas `#D4D8DC`; `vivid_dark` running
   `#22C55E`, fluid `#06B6D4`). Dark pages: `standard.blank` clean
   creation; light pages: `situational_awareness.blank@-HD1080`.
4. `set_page_properties` first, then one `mutate_graphics_page` batch:
   cards → content → text → controls (`$ref` + inline `properties`).
5. Typography: `Segoe UI`, bold titles/values only, `###.#`
   `display_format` + muted unit at 4–8px label→value proximity.
   Single-line text is left-anchored at `AttributeX` — centered/right
   text uses `text_align: "center"`/`"right"` + explicit box `width`
   (bridge computes `ExtentX-X` + `PositionAt`); multiline justifies
   per-line within the widest line. Keep alignment consistent inside
   a card (shared left edges for KPI tiles).
6. Dark controls: flat `SquareV3` (`fill_color: "#334155"`,
   `line_color: "#475569"`, `corner_radius: 6`, **no `effect_3d`**)
   + `touch` + centered `#F8FAFC` bold `Text`. Native `Button` only on
   light themes with a `fonts.DBF` logical font (`SA_Button`).
7. Hierarchy L1 Overview → L2 Unit → L3 Faceplate. Critical commands:
   separate **START** / **STOP** flat buttons + confirmation step +
   Citect privilege via `access` + interlock/permissive indicator +
   commanded-vs-actual feedback. **Never single-click `"TOGGLE BURNER"`**.
8. WCAG: text `>= 4.5:1`, graphics `>= 3:1`; `#0F172A` dark text on
   `#FACC15`/`#F59E0B`, never white on yellow.
9. Verify with `citech-visual-qa` skill (LayoutDiagnostics v2 clean +
   rubric `>= 16/20`).

### Copy-paste recipes — Header Bar, flat button, safe START/STOP

```json
{
  "tool": "mutate_graphics_page",
  "arguments": {
    "project_name": "<Project>",
    "page_name": "Overview",
    "operations": [
      { "op": "set_page_properties", "properties": { "width": 1920, "height": 1080, "background_color": "#0F172A" } },
      { "op": "place_primitive", "ref": "header_bar", "primitive_type": "rectangle", "x": 24, "y": 24, "width": 1872, "height": 72, "properties": { "fill_color": "#1E293B", "line_color": "#334155" } },
      { "op": "place_text", "ref": "header_title", "text": "Boiler House — Overview", "x": 48, "y": 40, "width": 640, "properties": { "font": "Segoe UI", "font_size": 20, "bold": true, "text_color": "#F8FAFC", "text_align": "left" } },
      { "op": "place_primitive", "ref": "start_btn", "primitive_type": "rectangle", "x": 536, "y": 680, "width": 416, "height": 72, "properties": { "fill_color": "#334155", "line_color": "#475569", "corner_radius": 6, "touch": { "down": { "expression": "Pump01_Start_Confirm" } } } },
      { "op": "place_text", "text": "START", "x": 536, "y": 696, "width": 416, "properties": { "font": "Segoe UI", "font_size": 16, "bold": true, "text_color": "#F8FAFC", "text_align": "center" } },
      { "op": "place_primitive", "ref": "stop_btn", "primitive_type": "rectangle", "x": 968, "y": 680, "width": 416, "height": 72, "properties": { "fill_color": "#334155", "line_color": "#475569", "corner_radius": 6, "touch": { "down": { "expression": "Pump01_Stop_Confirm" } } } },
      { "op": "place_text", "text": "STOP", "x": 968, "y": 696, "width": 416, "properties": { "font": "Segoe UI", "font_size": 16, "bold": true, "text_color": "#F8FAFC", "text_align": "center" } }
    ]
  }
}
```

Notes: centered labels carry a real box `width` with
`text_align: "center"` (Probe-1 centering). The START/STOP pair above
sits inside the `layout_grid` faceplate rectangles; wire
`Pump01_Start_Confirm` to a confirmation step + `access` privilege +
interlock indicator + commanded-vs-actual readouts (guide §6).

## Decision Tree — If you see X, do Y

- **If you see** centered text hugging the left edge → **do** give the
  Text a box `width` + `text_align: "center"` (single-line text is
  left-anchored at `AttributeX`; centering is bridge arithmetic).
- **If you see** white/grey bevels around dark cards → **do** remove
  `effect_3d`; flat `SquareV3` `#1E293B` + `#334155` 1px border only.
- **If you see** a grey Win32 button on a dark canvas → **do** replace
  it with the flat `SquareV3` + `touch` + centered `Text` recipe.
- **If you see** white text on a yellow banner → **do** switch to
  `#0F172A` text on `#FACC15` (white-on-yellow fails ~1.46:1).
- **If you see** a one-button toggle on critical equipment → **do**
  split into START/STOP with confirmation, privilege, interlock and
  commanded-vs-actual feedback.
- **If you see** ragged card edges → **do** re-call `layout_grid` and
  snap every rectangle to its exact `x/y/w/h`.

## Anti-Pattern Table (Bad vs Good)

| BAD — anti-pattern | Why it fails | GOOD — do this instead |
|---|---|---|
| BAD: grey Win32 native buttons on dark canvas | `PropertiesButtonPutEx` face is write-only; renders light grey | Flat `SquareV3` `#334155`/`#475569` + `touch` + centered `#F8FAFC` Text |
| BAD: `effect_3d: raised` bevels on dark cards | 2px white/grey Win32 bevel outside the rect (Probe 2) | Flat card, no `effect_3d` — 1px `#334155` hairline |
| BAD: white-on-yellow alarm text (1.46:1 contrast example) | WCAG failure; unreadable at distance | `#0F172A` text on `#FACC15`/`#F59E0B`; `#F8FAFC` on `#DC2626` |
| BAD: single-click TOGGLE BURNER on an overview | Hides commanded-vs-actual; accidental start/stop | Separate START/STOP + confirm + `access` privilege + interlock + feedback |
| BAD: off-grid `y` edges inside margins | Cards misalign; 8px rhythm broken | Envelope `x: 24..1896, y: 24..1056`; `layout_grid` rectangles verbatim |
| BAD: value units 40px from the value | Operator misreads pairing | 4–8px label→value proximity, inline units |

Match the golden page in `examples/operator-hmi-v34/` (72px header,
flat dark buttons, safe START/STOP faceplate) before inventing variants.
