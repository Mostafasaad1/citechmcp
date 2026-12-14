---
name: citech-visual-qa
description: Use when QA-ing a Citect Graphics Page before handoff (LayoutDiagnostics v2 triage, full-preview review, 20-point rubric scoring, live Runtime verification) and you need the fix loop and ship gate, not just a screenshot glance.
---

# Playbook: QA a Page to the 20-Point Ship Gate

Canonical reference: `citech://guides/visual-qa` · Palette/contrast:
`citech://guides/theme.json` · Layout: `citech://guides/hmi-layout-theme` ·
Golden showcase: `examples/operator-hmi-v34/`

## Workflow (step-by-step)

1. `inspect_graphics_page` — read **every** `layout_diagnostics` v2
   key before looking at pixels: `object_overlaps`, `text_overlaps`,
   `occupancy_coverage_pct`, `card_emptiness`,
   `pipe_endpoints_unattached`, `off_palette_colors`,
   `contrast_issues`, `out_of_bounds`, `clipped_objects` (plus canvas,
   coverage, bounds, `active_theme`).
2. Fix in a follow-up `mutate_graphics_page` batch addressed by the
   previous response `refs`/ANs (recipe below); re-inspect until all
   defect lists are empty and occupancy/emptiness are healthy.
3. `preview_graphics_page(mode: "full")` — judge the whole uncropped
   1920x1080 page: one `theme.json` theme, flat dark cards (no
   `effect_3d`, no grey Win32 chrome), 72px header / 56px footer /
   body `y=112..984`, runs touching ports, alarm colours absent when
   nothing is unacknowledged.
4. Score the **20-Point Design Acceptance Rubric** (§ scorecard below).
   Ship only at `>= 16/20` with zero `0` scores.
5. **Independent Visual Review:** a non-author reviewer scores from
   only rubric + PNGs (never your narrative) and must also reach
   `>= 16/20`, zero `0`s. Any `0`/shortfall → fix batch → re-score.
6. Live Runtime loop: `pack_project` → `compile_project` (0 errors) →
   Runtime proof (states flip, `PolyLineV2` runs/fills render,
   `MovementHorizontal` pointers move ±1px, trends plot after several
   `SAMPLEPER` waits, alarms flash unacknowledged / steady
   acknowledged, Data Quality cues on bad comms, 125% DPI full-bleed).
7. Repeat 1–6 until Builder **and** Runtime **and** rubric all pass.
   Never hand off on Builder evidence alone.

### Copy-paste recipe — fix batch from diagnostics ANs

```json
{
  "tool": "mutate_graphics_page",
  "arguments": {
    "project_name": "<Project>",
    "page_name": "Overview",
    "operations": [
      { "op": "set_properties", "an": 42, "properties": { "fill_color": "#1E293B", "line_color": "#334155" } },
      { "op": "set_properties", "an": 57, "properties": { "text_color": "#0F172A" } },
      { "op": "place_polygon", "ref": "run_fix", "closed": false, "points": [ { "x": 360, "y": 424 }, { "x": 640, "y": 424 }, { "x": 640, "y": 520 } ], "properties": { "line_width": 6, "line_color": "#0E7490" } }
    ]
  }
}
```

Use the actual ANs/`refs` and hexes from your diagnostics entries
(off-palette → `theme.json` token; contrast → dark-on-amber or
`#F8FAFC`-on-`#DC2626` pairs; unattached → endpoint from `bounds:`).

## 20-Point Design Acceptance Rubric Scorecard

Score each criterion 0–2 (0 = absent/defective, 1 = partial,
2 = operator-grade). **Ship `>= 16/20`, zero `0` scores.** Record the
per-criterion scores from the Independent Visual Reviewer (rubric +
PNGs only, never the author's narrative):

| # | Criterion | Score 0–2 | Evidence (diagnostics key / PNG region) |
|---|---|---|---|
| 1 | Hierarchy & Navigation (L1→L2→L3, header/footer bars) | __/2 | Header bar, drill-down path |
| 2 | Alignment & Grid (8px envelope, `layout_grid` rects) | __/2 | `out_of_bounds`, `clipped_objects` empty |
| 3 | Colour & Contrast (theme.json only, WCAG) | __/2 | `off_palette_colors`, `contrast_issues` empty |
| 4 | Typography & Readouts (Probe-1 centering, units) | __/2 | `text_overlaps` empty, 4–8px label→value |
| 5 | Equipment State Colour (muted normal state) | __/2 | Symbol Set frames, tank fills correct |
| 6 | Pipe Connectivity & Flow (PolyLineV2, ≤16px ends) | __/2 | `pipe_endpoints_unattached` empty, `object_overlaps` empty |
| 7 | Alarm Presentation (ISA-18.2 shapes, flash/steady, Data Quality) | __/2 | Flash=unack, steady=ack, `#C084FC` BAD cue works |
| 8 | Trend Legibility (auto-fit, axes/time-span/legend) | __/2 | Curves plot, `pen_1..pen_4`, Y labels present |
| 9 | Safe Controls & Feedback (START/STOP, confirm, privilege) | __/2 | Separate START/STOP, `access`, interlock, cmd-vs-actual |
| 10 | Density & Occupancy (honest occupancy, no empty cards) | __/2 | `occupancy_coverage_pct`, `card_emptiness` healthy |
| | **Total** | **__/20** | Ship only `>= 16/20` **and** zero `0` scores |

## Decision Tree — If you see X, do Y

- **If you see** `object_overlaps` (pump over header, arc over label) →
  **do** move the foreground object or the text and re-inspect; do not
  hide it under a card.
- **If you see** `pipe_endpoints_unattached` → **do** extend the run
  onto the nozzle from `bounds:` (≤16px) and re-inspect.
- **If you see** `off_palette_colors` / `contrast_issues` → **do**
  swap to the exact `theme.json` token pair (dark text on amber/yellow;
  `#F8FAFC` on `#DC2626`).
- **If you see** low `occupancy_coverage_pct` / high `card_emptiness`
  → **do** populate or shrink the named card to its `layout_grid`
  rectangle; delete decorative empty cards.
- **If you see** Builder-clean but Runtime-wrong (black run, frozen
  pointer, blank trend) → **do** apply Probe 2/3/4 fixes (`PolyLineV2`,
  `MovementHorizontal`, Trend Tag pens) and re-run the Runtime loop.
- **If you see** any rubric criterion at 0 → **do** stop: fix, then
  get a fresh Independent Visual Review; totals cannot rescue a `0`.

## Anti-Pattern Table (Bad vs Good)

| BAD — anti-pattern | Why it fails | GOOD — do this instead |
|---|---|---|
| BAD: shipping on compile-clean + screenshot glance | Overlaps, black pipes, frozen needles pass plumbing checks | Full v2 diagnostics + 20-point rubric + live Runtime loop |
| BAD: author self-review only | Author sees intentions, not pixels | Independent Visual Review (rubric + PNGs only), `>= 16/20`, zero `0`s |
| BAD: inflating gaps to appease overlap flags | 20–70px voids from stale extents (Goodhart) | Trust glyph-aware bounds; tight 4–8px label→value is correct |
| BAD: judging at Builder size/DPI | Run/pointer/trend defects hide until Runtime | Runtime proportions (125% DPI 0.8x), live 2-state loop |
| BAD: grey Win32 buttons / `effect_3d` bevels passing QA | Visual debt ships as "done" | Flat dark recipe; rubric criterion 10/3 score it down |
| BAD: single-click TOGGLE BURNER passing review | Unsafe control + no feedback | START/STOP split + confirm + privilege + feedback (criterion 9) |

Benchmark against `examples/operator-hmi-v34/` — if your page would
not score `>= 16/20` next to it under Independent Visual Review, it
is not done.
