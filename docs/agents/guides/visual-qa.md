# Visual QA Guide — LayoutDiagnostics v2, 20-Point Rubric, Full Preview, Builder vs Runtime

Served over MCP as `citech://guides/visual-qa`. Read last, before every
handoff. Index: `citech://guides/hmi-design`. Layout/theme rules:
`citech://guides/hmi-layout-theme`; P&ID rules `citech://guides/pid-graphics`;
palette/contrast source of truth: `citech://guides/theme.json`.

## 1. Read every `inspect_graphics_page.layout_diagnostics` v2 key first

Every `inspect_graphics_page` call returns a deterministic
`layout_diagnostics` object (v2, ADR-0023) computed from already-read
geometry — zero extra Builder round-trips. Read it before looking at
any screenshot. **Inspect every key; a key you did not read is a defect
you shipped blind.** Remediation for each field:

| Field | Meaning | Remediation when non-empty / wrong |
|---|---|---|
| `object_overlaps` | Text colliding with ANY foreground object (Symbol, Symbol Set, arc/`CircleV2`, `Pipe`, `Trend`, `PolyLineV2`, bitmap, group) — deliberate card/button containment excluded. | Move the Text, shrink/move the foreground object, or re-layer (text front-most). Re-inspect until empty; this catches the pump-over-header and arc-over-label defects that `text_overlaps` alone missed. |
| `text_overlaps` | Unintended Text↔Text (and non-centered Text↔Button) collisions (glyph-aware bounds, so tight 4–8px label→unit spacing is not a false positive). | Separate the texts or enlarge the card; do not inflate gaps to 20–70px to appease stale extents — glyph bounds are honest now. |
| `occupancy_coverage_pct` | Honest density on a 32px foreground grid (cards excluded) — replaces gameable single-bounding-box luck. | Low value = dead space: enlarge cards/content, fill the `layout_grid` body rectangles, or remove empty cards (§2 rubric). Backwards-compatible `canvas_coverage_pct` and `content_bounds` stay for reference. |
| `card_emptiness` | Per-card `empty_area_pct` on a 16px interior grid (large `SquareV3` containers). | Populate or shrink the named card; an empty card is wasted operator scan time. |
| `pipe_endpoints_unattached` | `Pipe`/`PolyLineV2` endpoints >16px from any symbol, vessel, or connecting run. | Extend/adjust the run endpoints onto the equipment nozzle named in the entry (use returned `bounds:`); re-check until every endpoint attaches within ≤16px. |
| `off_palette_colors` | Colours not in the active `theme.json` theme (`active_theme` inferred from page background); entries name the hex + owning ANs. | Replace each hex with the correct `citech://guides/theme.json` token for the page theme (or deliberately change the page theme). Never add a one-off hex. |
| `contrast_issues` | Text/background pairs below WCAG (text < 4.5:1, incl. flashing fills). | Fix the token pair: dark `#0F172A` text on `#FACC15`/`#F59E0B`, `#F8FAFC` on `#DC2626`; never white on yellow. Re-inspect until empty. |
| `out_of_bounds` | Objects partly or wholly outside the canvas (or negative position). Must be empty — a clipped card at Runtime is a missing card. | Move/resize into `x: 24..1896, y: 24..1056`; check `anchor: "top_left"` scaling side-effects. |
| `clipped_objects` | Objects cut by the canvas edge. Must be empty. | Same as `out_of_bounds`; content belongs in the body `y=112..984` between header/footer bars. |
| `canvas_width` / `canvas_height` / `canvas_coverage_pct` / `content_bounds` / `active_theme` | Page coordinate space (1920x1080 full-screen), bounding-box coverage, content extent, inferred theme. | Wrong canvas → fix the page (`standard.blank` + SetEx for dark, SA template for light), not the layout. `active_theme` must match the intended `theme.json` theme. |

**Fix every issue in a follow-up batch:** address objects by the ANs /
`refs` from the previous `mutate_graphics_page` response, re-inspect,
and confirm `layout_diagnostics` is clean (0 `object_overlaps`, 0
`text_overlaps`, 0 `pipe_endpoints_unattached`, 0 `off_palette_colors`,
0 `contrast_issues`, 0 out-of-bounds, 0 clipped, healthy
`occupancy_coverage_pct` / `card_emptiness`) before capturing pixels.
Never hand off a page whose diagnostics you have not read.

## 2. 10-Criterion, 20-Point Design Acceptance Rubric (ship gate)

Score every criterion 0–2 (0 = absent/defective, 1 = partial, 2 =
operator-grade). **Ship only at `>= 16/20` with zero `0` scores** — a
single `0` blocks handoff regardless of total:

| # | Criterion | 2 = operator-grade looks like |
|---|---|---|
| 1 | Hierarchy & Navigation | L1 Overview → L2 Unit → L3 Faceplate path obvious; 72px Header Bar (title/clock/alarm banner/nav) + 56px Footer Bar populated; scan in <5s. |
| 2 | Alignment & Grid | Exact 8px grid, `x: 24..1896, y: 24..1056`, `layout_grid` rectangles, 16px gutters, shared edges; zero overlaps. |
| 3 | Colour & Contrast | One `theme.json` theme only; WCAG ≥4.5:1 text / ≥3:1 graphics; zero `off_palette_colors`/`contrast_issues`. |
| 4 | Typography & Readouts | Probe-1 centering (`text_align` + `width`/`ExtentX-X`/`PositionAt`); `###.#` + units at 4–8px proximity; consistent alignment per card. |
| 5 | Equipment State Colour | Muted normal state per theme; saturated colour only for real state/alarm; Symbol Set frames + tank fills correct. |
| 6 | Pipe Connectivity & Flow | `PolyLineV2` static runs + dynamic-only `place_pipe`; endpoints ≤16px (`pipe_endpoints_unattached` empty); 90° bends, flow direction clear. |
| 7 | Alarm Presentation | ISA-18.2 priority colour + shape; flash = unacknowledged, steady = acknowledged; acknowledge works; Data Quality `#C084FC` + `?`/`BAD` on bad comms. |
| 8 | Trend Legibility | Full-width auto-fit `place_trend`; TREND.DBF pens `pen_1..pen_4`; Y-axis min/max, time-span, adjacent legend in-card; curves plot. |
| 9 | Safe Controls & Feedback | Separate START/STOP (never TOGGLE), confirmation on critical, privilege via `access`, interlock indicator, commanded-vs-actual feedback. |
| 10 | Density & Occupancy | `occupancy_coverage_pct` healthy, every `card_emptiness` populated; no empty cards, no dead margins, no grey Win32 chrome. |

**Independent Visual Review (mandatory):** a reviewer who is not the
author scores the page (or the V3.4 golden showcase
`examples/operator-hmi-v34/`) from **only** this rubric and the
`preview_graphics_page(mode: "full")` PNGs — never from the author's
narrative, code, or intentions. Ship only when the independent review
also reaches `>= 16/20` with zero `0` scores. Record per-criterion
scores; any `0` or total < 16 goes back to a fix batch, then re-score.

## 3. `preview_graphics_page(mode: "full")` inspection checklist

Capture `preview_graphics_page(mode: "full")` (uncropped full-canvas
capture — judge the whole 1920x1080 page, not a window crop) and check,
in order:

- [ ] Theme correct for the whole page (one `theme.json` theme only):
      dark canvases read `#0F172A` with `#1E293B` flat cards (no
      `effect_3d` bevels, no grey Win32 boxes except deliberate native
      buttons on light themes).
- [ ] Grid discipline visible: 24px outer margins, even 16px gutters,
      72px/56px header/footer bars + body `y=112..984` intact, no dead
      right/bottom margin.
- [ ] Hierarchy legible at arm's length: titles `Segoe UI` bold,
      KPI values `###.#`-formatted with muted units, nothing bare.
- [ ] Runs touch both ports (≤16px) with clean 90° runs; equipment
      baselines share `y`, columns share `x`; Z-order right (text
      above cards and runs, controls front-most and clickable).
- [ ] Alarm colours absent when nothing is unacknowledged: no
      `#DC2626`/`#FACC15` flashing idle, no stray `#F59E0B`; muted
      stopped/running/fluid tokens only where the state is real.

If any box fails, fix it in a follow-up `mutate_graphics_page` batch
and repeat §1 + §2 — the loop is the QA, not bureaucracy.

## 4. Graphics Builder vs live Runtime rendering differences

The Builder canvas is a design surface, not the operator's screen.
Expect, and verify at Runtime, differences in:

- **Symbol Sets / multistate** — Builder shows the authored frame;
  Runtime swaps frames by state expression. A wrong `on_off` binding
  looks fine in Builder and is stuck at Runtime.
- **Static `Pipe` vs `PolyLineV2`** — static `Pipe` renders `(0,0,0)`
  black in **both** Builder and Runtime (Probe 2); coloured static
  runs must be `PolyLineV2`. Dynamic `fill_color_animation` pipes show
  flow only at Runtime.
- **Fill levels** — tank `fill_level` renders its percentage only at
  Runtime; Builder shows the vessel outline. An unbound `fill_level`
  is invisible until someone opens Runtime.
- **Analog pointers** — `MovementHorizontal` markers move ±1px at
  Runtime; `Rotation` needles on `PolyLineV2` never move (Probe 4) —
  judge pointers only at Runtime.
- **Trends** — Builder draws the Trend Object box and axes; the plotted
  curve (pens bound to `TREND.DBF` Trend Tags, auto-fit sizing) exists
  only at Runtime, after several `SAMPLEPER` intervals. A Variable-Tag
  pen shows an empty box in both — Runtime is where you catch it.
- **DPI scaling** — Builder works in page coordinates; Runtime on a
  125% DPI display scales 1920x1080 by 0.8x into 1536x864 physical
  pixels. Judge dead margins at Runtime proportions, not Builder ones.

## 5. Mandatory 2-state live Runtime verification loop

No page is done on Builder evidence alone. Run the **2-state** loop —
state 1 (Builder) then state 2 (live Runtime) — and repeat until both
pass:

1. **State 1 — Builder:** `inspect_graphics_page` diagnostics clean
   (§1, every v2 key), then `preview_graphics_page(mode: "full")`
   checklist (§3) and a rubric self-score (§2).
2. **State 2 — Runtime:** compile clean (`pack_project` →
   `compile_project`, 0 errors), launch Runtime, and confirm live:
   Symbol Sets change state, PolyLineV2 runs/fills render coloured,
   tank `fill_level` tracks its tag, `MovementHorizontal` pointers
   move and SP ticks/deviation agree, trend pens plot curves, sliders
   move their tags, alarms flash only when unacknowledged (steady
   when acknowledged) and show Data Quality cues on bad comms, and
   the full 1920x1080 page fills the screen at 125% DPI with zero
   dead margin.

Any failure in either state goes back into a follow-up
`mutate_graphics_page` batch (addressed by `refs`/ANs), then §1 → §3 →
state 2 again, plus a fresh Independent Visual Review (§2). Do not
hand off a page that has not passed the 2-state live Runtime
verification loop **and** the `>= 16/20`, zero-`0` rubric gate.
