# CitechMCP HMI Design Guide — ISA-101 / Situational Awareness for Citect SCADA 2018

A concise, practical visual design guide for AI agents authoring Graphics Pages
with CitechMCP `mutate_graphics_page` (ADR-0021). This file is the source of
truth; the same content is served over MCP as the built-in resource
`citech://guides/hmi-design` ("CitechMCP HMI Design Guide", `text/markdown`).
Per-Project `hmi-guidelines.md` files (resource
`citech://projects/{project_name}/hmi-guidelines`) override or complement this
guide for a specific Project — never edit this built-in guide per Project.

Design goal: operator-grade, situational-awareness screens an operator can
scan in under 5 seconds — abnormal stands out, normal recedes. Follow
ISA-101 style high-performance HMI practice: muted greys for background and
still equipment, saturated colour reserved only for abnormal/emergency state
and the few controls that matter.

## 1. Canvas & Grid Discipline

- Design at **1920×1080** (or the page's configured resolution); keep all
  content inside the safe area (roughly **1536×864** top-left region on a
  1920×1080 page when title bars/docking are present — verify against the
  Template's usable area with `inspect_graphics_page` first).
- Page margins: **16px** minimum outer margin, **24px** preferred on
  1920×1080. Align every card edge and label to a shared 8px grid inside the
  margin so nothing floats.
- Card gutters: **16px** between cards (24px for hero KPI cards). Consistent
  gutters read as one system; ragged gutters read as clutter.
- **Zero-overlap layout rule**: background cards, vessels, symbols, pipes,
  readouts and labels must never overlap except by deliberate layering
  (label *on* its card, symbol *on* its background panel). Before saving,
  mentally (and with QA below) check every object's bounding box against its
  neighbours — overlapping text is the most common agent-authored defect.
- Reserve a fixed header band (page title + plant area + clock/details) and a
  fixed footer/navigation band; content cards live between them and never
  intrude.

## 2. Colour Tokens

Use only these tokens. Colour is state, not decoration: if everything is
coloured, nothing is an alarm.

### Dark-Slate Modern SCADA (default for new pages)

| Role | Token |
|---|---|
| Canvas background | `#0F172A` |
| Card / panel fill | `#1E293B` |
| Border / rail / header band | `#334155` |
| Primary text | `#F8FAFC` |
| Muted text / units / labels | `#94A3B8` |

### ISA-101 Light Situational Awareness (light theme / legacy Templates)

| Role | Token |
|---|---|
| Canvas background | `#D4D8DC` |
| Card / panel fill | `#E5E9EC` |
| Border / rail | `#9AA3AB` (neutral grey, matched to Template) |
| Primary text | `#1E293B` |
| Muted text / units / labels | `#5B6770` |

Pick exactly one theme per page and set it with `set_page_properties`
(`background_color` as a TrueColor `#0F172A` canvas on dark themes). Never
mix dark cards onto a light canvas or vice versa.

### Semantic Status Colours (both themes)

| State | Token | Use |
|---|---|---|
| Stopped / standby / still | `#64748B` | Equipment at rest — desaturated grey-blue |
| Running / open / healthy | `#22C55E` | Running equipment, open valve, in-limit value |
| Fill / level / flow | `#06B6D4` | Liquid fill level, active flow path |
| Warning | `#F59E0B` | Pre-alarm, deviation approaching limit |
| Alarm (flashing) | `#EF4444` with `#FACC15` flash | Active alarm only — must flash, must be rare |

Status colour belongs on the *equipment state* (Symbol Set frame, fill,
indicator), not on whole cards. Alarm flashing (`#EF4444`/`#FACC15`) is the
only flashing element allowed on a page.

## 3. Typography Hierarchy

Citect Graphics Builder text is sized in points; hierarchy does the
navigation work a legend cannot.

- **Page title**: 20–24pt bold, primary text colour, top-left of the header
  band.
- **Section / card headers**: 13–14pt bold, primary text colour, card
  top-left. One header per card, sentence case, verb-led where useful
  ("Tank 101 Level").
- **KPI values**: 18–22pt bold, centered in their card, numeric. Always set
  an explicit `display_format` using Citect numeric format syntax (e.g.
  `###.#` or `####.##`, plus units as the Template dictates) via the numeric
  display binding so decimals never jitter at runtime.
- **Buttons (`button.font`)**: Citect compiles `PGBUTTON.DBF FONT` against
  project-defined logical font names in `fonts.DBF` (e.g. `SA_Button`,
  `ButtonFont`, `System`), **not** raw OS font face names like `"Segoe UI"`
  (which fail `compile_project` with `E2026 Invalid font name`). Omit
  `button.font` or pass a logical font from `fonts.DBF`; reserve OS font
  face names (`Segoe UI`, `Arial`, `Consolas`) for `Text` objects (`font`).
- **Units & labels**: 10–11pt, muted colour (`#94A3B8` dark / `#5B6770`
  light), directly beneath or beside the value it describes ("kPa", "%",
  "m³/h"). A value without a unit label is a defect.
- Left-align prose/labels, center-align KPI values and card titles. Never
  mix alignments inside one card. Bold is for titles and live values only —
  it is not emphasis punctuation.

## 4. P&ID Piping & Symbol Alignment

- Draw process pipes as multi-bend `place_pipe` point lists: start exactly
  on the source symbol's port point, one bend per direction change
  (horizontal/vertical segments only, 90° bends), end exactly on the
  destination port point. A pipe that stops 5px short of a vessel reads as
  disconnected at runtime — ports must touch.
- Alignment snaps: vessel/symbol bottoms that share a baseline share the
  identical `y`; columns share the identical `x`. Symbol Set objects are
  bottom-anchored — space them by their bottom edge, not their top.
- Scale library Symbols/Symbol Sets cleanly: keep aspect ratio (scale `x`
  and `y` by the same factor) and prefer integer-friendly sizes that land
  ports on the pipe grid above. A stretched pump is a modelling error
  operators notice.
- Keep flow left-to-right (and top-to-bottom for gravity feeds) everywhere
  on the page. If a pipe must run right-to-left, the P&ID has changed —
  flip the equipment, don't hide the reversal in piping.
- Vessel fill uses the fill token (`#06B6D4` dark / muted blue-grey light)
  animated by `fill_level`; the vessel outline stays neutral
  (`#334155`/grey), never status-coloured.

### Z-Order Stack (back → front)

1. Page canvas / background
2. Background cards & panels
3. Pipes
4. Symbols / vessels / equipment
5. Readouts, labels, KPI text
6. Interactive controls (buttons, sliders) — always front-most

Author in that order in one batch wherever possible (see recipe below): the
order objects are placed *is* their initial Z-order, so cards first, pipes
second, equipment third, text fourth, controls last. Use later
`arrange_objects` only to correct mistakes.

## 5. Single-Batch Authoring Recipe (`$ref` + Inline `properties`)

Author a whole screen in **one** atomic `mutate_graphics_page` batch — one
Snapshot Backup, one save, one rollback domain:

1. `set_page_properties` first: theme canvas (`background_color`), title,
   dimensions.
2. Place background cards (`place_primitive` rectangles) each with a
   `"ref": "tank_card"` handle and inline `properties` (fill/border
   colours) — no follow-up styling round-trip.
3. Place pipes, then equipment (symbols/Symbol Sets/Genies), each with a
   `ref` (`"ref": "pump_101"`) and inline `properties` for its static
   styling/animation bindings.
4. Place readouts/labels with inline `display_value` (+ `display_format`
   where supported) and typography styling; place buttons/sliders last.
5. Use `"$ref_name"` targets for any later in-batch touch
   (`set_properties` `an: "$pump_101"`, `delete_objects`
   `ans: ["$old_card"]`). Refs are backward-only, unique
   (case-insensitive), and resolved by the bridge — no
   place → inspect → mutate round-trips.
6. Response `refs: { "<name>": <an>, ... }` gives you every placed AN for
   the next batch.

Inline `properties` reuse the exact `set_properties` allow-list (colours,
visibility, display value, touch, animations). Never put `x`/`y` inside
inline properties — coordinates belong on the placement itself.

## 6. Mandatory Visual QA Checklist

Before declaring a page done, every item must pass:

- [ ] `inspect_graphics_page` round-trips the intended objects, refs
      resolved to the expected ANs, no orphan/duplicate objects; check
      bounding boxes for **zero unintended overlaps**.
- [ ] `preview_graphics_page(mode: "full")` screenshot reviewed visually:
      theme colours correct, hierarchy legible at arm's length, alarm
      colours absent when nothing is in alarm.
- [ ] Grid discipline: margins 16px/24px, card edges aligned, gutters an
      even 16px, header/footer bands intact.
- [ ] Pipes touch both ports with clean 90° multi-bend runs; equipment
      baselines share `y`, columns share `x`.
- [ ] Every numeric KPI has units at 10–11pt muted and an explicit
      `display_format`; no bare values.
- [ ] Project compiles with 0 errors (`compile_project`), and the page
      renders live: running equipment shows `#22C55E`, fill shows `#06B6D4`,
      stopped shows `#64748B`, warnings `#F59E0B`, alarms flashing
      `#EF4444`/`#FACC15` only when actually in alarm.
- [ ] Z-order verified on the screenshot: labels/readouts above cards and
      pipes, controls front-most and clickable.

If any check fails, fix it in a follow-up `mutate_graphics_page` batch
(using the `refs`/ANs from the previous response) and repeat the QA loop —
do not hand off a page that has not passed the preview screenshot.
