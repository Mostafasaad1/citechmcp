---
name: citech-visual-qa
description: QA a Citect Graphics Page: inspect_graphics_page layout_diagnostics, uncropped full preview, Graphics Builder vs Runtime differences, and the 2-state live Runtime verification loop.
---
# Visual QA Guide — Layout Diagnostics, Full Preview, Builder vs Runtime

Served over MCP as `citech://guides/visual-qa`. Read last, before every
handoff. Index: `citech://guides/hmi-design`. Layout/theme rules:
`citech://guides/hmi-layout-theme`; P&ID rules:
`citech://guides/pid-graphics`.

## 1. Read `inspect_graphics_page.layout_diagnostics` first

Every `inspect_graphics_page` call returns a deterministic
`layout_diagnostics` object computed from already-read geometry — zero
extra Builder round-trips. Read it before looking at any screenshot:

- `canvas_width` / `canvas_height` — the page's real coordinate space
  (1920x1080 for a full-screen page). If it reports a smaller canvas,
  the page — not the layout — is wrong.
- `canvas_coverage_pct` — how much of the canvas placed content spans.
  A full-screen page authored to the old `1536x864` cap reports a low
  coverage with a dead right/bottom margin (see `hmi-layout-theme` §1);
  fix by authoring across `x: 24..1896, y: 20..1060`.
- `content_bounds` — the bounding box of everything placed; compare
  against the 24px margins and the header/content/footer bands.
- `out_of_bounds[]` — objects partly or wholly outside the canvas.
  Must be empty: a clipped card at Runtime is a missing card.
- `clipped_objects[]` — objects cut by the canvas edge or by a parent
  card. Must be empty.
- `text_overlaps[]` — unintended Text-vs-Text (and label-vs-control)
  collisions. Deliberate layering is ignored (text inside its card,
  pipes behind symbols); anything listed is a real defect to fix.

**Fix every issue in a follow-up batch:** address objects by the ANs /
`refs` from the previous `mutate_graphics_page` response, re-inspect,
and confirm `layout_diagnostics` is clean (0 out-of-bounds, 0 clipped,
0 text overlaps, expected coverage) before capturing pixels. Never
hand off a page whose diagnostics you have not read.

## 2. `preview_graphics_page(mode: "full")` inspection checklist

Capture `preview_graphics_page(mode: "full")` (uncropped full-canvas
capture — judge the whole 1920x1080 page, not a window crop) and check,
in order:

- [ ] Theme correct for the whole page (one theme only): dark canvases
      read `#0F172A` with `#1E293B` cards, no grey Win32 boxes except
      deliberate native buttons on light themes.
- [ ] Grid discipline visible: 24px outer margins, even 16px gutters,
      header/content/footer bands intact, no dead right/bottom margin.
- [ ] Hierarchy legible at arm's length: titles `Segoe UI` bold,
      KPI values `###.#`-formatted with muted units, nothing bare.
- [ ] Pipes touch both ports with clean 90° runs; equipment baselines
      share `y`, columns share `x`; Z-order right (text above cards and
      pipes, controls front-most and clickable).
- [ ] Alarm colours absent when nothing is in alarm: no `#EF4444`/
      `#FACC15` flashing, no stray `#F59E0B`; stopped `#64748B`, running
      `#22C55E`, fill `#06B6D4` only where the state is real.

If any box fails, fix it in a follow-up `mutate_graphics_page` batch
and repeat §1 + §2 — the loop is the QA, not bureaucracy.

## 3. Graphics Builder vs live Runtime rendering differences

The Builder canvas is a design surface, not the operator's screen.
Expect, and verify at Runtime, differences in:

- **Symbol Sets / multistate** — Builder shows the authored frame;
  Runtime swaps frames by state expression. A wrong `on_off` binding
  looks fine in Builder and is stuck at Runtime.
- **Pipes and TrueColor fills** — Builder draws pipe geometry; Runtime
  shows the auto-filled TrueColor/fill animation. A pipe with
  `filled: false` looks identical in Builder and is hollow at Runtime.
- **Fill levels** — tank `fill_level` renders its percentage only at
  Runtime; Builder shows the vessel outline. An unbound `fill_level`
  is invisible until someone opens Runtime.
- **Trends** — Builder draws the Trend Object box and axes; the plotted
  curve (pens bound to `TREND.DBF` Trend Tags, `samples` /
  `pixels_per_sample` honoured) exists only at Runtime. A Variable-Tag
  pen shows an empty box in both — Runtime is where you catch it.
- **DPI scaling** — Builder works in page coordinates; Runtime on a
  125% DPI display scales 1920x1080 by 0.8x into 1536x864 physical
  pixels. Judge dead margins at Runtime proportions, not Builder ones.

## 4. Mandatory 2-state live Runtime verification loop

No page is done on Builder evidence alone. Run the **2-state** loop —
state 1 (Builder) then state 2 (live Runtime) — and repeat until both
pass:

1. **State 1 — Builder:** `inspect_graphics_page` diagnostics clean
   (§1), then `preview_graphics_page(mode: "full")` checklist (§2).
2. **State 2 — Runtime:** compile clean (`pack_project` →
   `compile_project`, 0 errors), launch Runtime, and confirm live:
   Symbol Sets change state, pipes/fills render filled, tank
   `fill_level` tracks its tag, trend pens plot curves, sliders move
   their tags, alarms flash `#EF4444`/`#FACC15` only when truly in
   alarm, and the full 1920x1080 page fills the screen at 125% DPI
   with zero dead margin.

Any failure in either state goes back into a follow-up
`mutate_graphics_page` batch (addressed by `refs`/ANs), then §1 → §2 →
state 2 again. Do not hand off a page that has not passed the 2-state
live Runtime verification loop.
