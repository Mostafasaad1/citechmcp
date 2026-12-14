# CitechMCP Guide Library — Router / Index (ISA-101)

This is the backwards-compatible index served over MCP as
`citech://guides/hmi-design` ("CitechMCP HMI Design Guide",
`text/markdown`). It is a **thin router**, not the monolith it replaced:
read only the focused guide your current step needs, in the order below.
Machine-readable palette: `citech://guides/theme.json`
(`application/json`) — the single source of truth for every hex token
in this library. If a guide, skill, or prompt cites a hex that is not
in `citech://guides/theme.json`, the guide is wrong.

## Router table

| Guide / Prompt Resource | Read or call it when |
|---|---|
| `citech://guides/scada-bootstrap` | Starting or wiring a **Project**: Starter Styles, standalone Topology, MODNET30/CDAB PLC wiring, Equipment, Variable Tags, Alarm Categories & Alarms, Trend Tags, Cicode Files, logical button fonts, startup page, `pack_project` → `compile_project`, Computer Setup; V4.0 `import_io_list` (`dry_run` Canonical I/O Map), `audit_project` / `find_tag_references` static audit, and portable `.ctz` `export_project_archive` / `import_project_archive` (brand-new Project only). |
| `citech://guides/hmi-layout-theme` | Laying out or theming any Graphics Page: true `1920x1080` canvas coordinates, exact 8px/24px grid math, 72px Header Bar / 56px Footer Bar, 12-column archetypes, the 3 `theme.json` palettes, Probe-1 `text_align` centering, dark-theme flat buttons, ISA-101 L1–L3 hierarchy and safe controls. |
| `citech://guides/pid-graphics` | Drawing a P&ID: library Symbols, `anchor: "top_left"` placement with rendered `bounds:`, `PolyLineV2` static colored runs, `place_pipe` only with dynamic fill animation, closed `place_polygon` fills, Symbol Sets, tank `fill_level`, Z-order, `$ref` batches. |
| `citech://guides/instrumentation-trends-alarms` | Adding live instruments: muted static arc geometry, ISA-101 Linear Analog `MovementHorizontal` pointers (PV + SP tick + limits + deviation), full-width Trend Objects bound to Trend Tags, setpoint `slider`s, ISA-18.2 alarm priority shapes and data-quality cues; V4.0 Runtime Commissioning with read-only `runtime_list_alarms` / `runtime_query_trends` (8-arg `TRNQUERY`), gated `runtime_alarm_action`, and declarative `runtime_run_fat` FAT suites (auto-restore, out-of-Project reports). |
| `citech://guides/visual-qa` | Before declaring any page done: every `LayoutDiagnostics v2` field with remediation, the 10-criterion 20-Point Design Acceptance Rubric, Independent Visual Review, uncropped preview, Graphics Builder vs Runtime differences, and the mandatory fix-and-recheck loop. |
| `citech://guides/theme.json` (`application/json`) | Choosing any colour: exact tokens for `isa101_dark` (default quiet), `isa101_light`, and `vivid_dark` (opt-in) — surfaces, text, equipment, alarms, pens, WCAG minimums. Never invent a hex. |
| MCP Prompt `bootstrap_scada_project` | Step-by-step Project bootstrap walkthrough (delegates to `scada-bootstrap`). |
| MCP Prompt `design_hmi_page` | Step-by-step single-page HMI design (delegates to `hmi-layout-theme` + `theme.json`). |
| MCP Prompt `layout_grid` | Exact deterministic 12-column `1920x1080` rectangles for an archetype (`overview` \| `unit` \| `trend` \| `faceplate`) and theme — call it before placing anything; never improvise coordinates. |
| MCP Prompt `wire_pid_and_animations` | Step-by-step P&ID wiring (delegates to `pid-graphics` + `instrumentation-trends-alarms`). |
| MCP Prompt `qa_graphics_page` | Step-by-step QA with every diagnostics key and the 20-point rubric (delegates to `visual-qa`). |

Typical sequence: **scada-bootstrap → layout_grid prompt → hmi-layout-theme →
pid-graphics → instrumentation-trends-alarms → visual-qa**. The five MCP
Prompts (`bootstrap_scada_project`, `design_hmi_page`, `layout_grid`,
`wire_pid_and_animations`, `qa_graphics_page`) walk exactly this sequence.

## Per-Project override precedence

Per-Project `hmi-guidelines.md` files (resource
`citech://projects/{project_name}/hmi-guidelines`) **override** or
complement these built-in guides for that Project — house style, naming,
and approved exceptions live there. Never edit this built-in library per
Project; put Project specifics in its `hmi-guidelines.md` and let it win
on conflict. When nothing Project-specific applies, these guides rule.

## Themes (one per page, from `citech://guides/theme.json`)

Pick exactly one explicit theme per page — there is no ambiguous
"saturated colour only for abnormal" rule; each theme states exactly
what is muted and what is saturated:

- **`isa101_dark`** (default, quiet ISA-101 dark): canvas `#0F172A`,
  card `#1E293B`, border `#334155`, stopped `#475569`, running
  `#E2E8F0`, fluid `#0E7490`; saturated colour reserved for ISA-18.2
  alarm priorities (High `#DC2626`, Medium `#F59E0B`, Low `#38BDF8`).
- **`isa101_light`** (paired with native SA templates): canvas
  `#D4D8DC`, card `#E5E9EC`, border `#9AA3AB`, text `#1E293B`, muted
  text `#475569`, stopped `#64748B`, running `#FFFFFF`, fluid `#0E7490`.
- **`vivid_dark`** (opt-in modern vivid dark): same `#0F172A` / `#1E293B`
  / `#334155` surfaces as `isa101_dark`, with running `#22C55E` and fluid
  `#06B6D4` — still zero Win32 bevels, grey buttons, permanent red gauge
  bands, or contrast violations.

## Quick rules (the whole library in nine lines)

1. Author on the true `1920x1080` canvas (content `x: 24..1896`,
   `y: 24..1056`, strictly multiples of 8px). The old `1536x864` cap is
   wrong: at 125% Windows DPI Runtime scales `1920x1080` by `0.8x` into
   `1536x864`, so a page authored only to the old cap leaves a dead
   right/bottom margin. Header `y=24..96` (72px), footer
   `y=1000..1056` (56px), body `y=112..984` — get exact rectangles from
   the `layout_grid` prompt.
2. 8px grid discipline: `24px` outer margins, `16px` gutters, fixed
   header/content/footer bands, **zero-overlap rule** for anything not
   deliberately layered (label on its card, pipe behind a symbol).
3. Colour is state, not decoration: use only `theme.json` tokens for
   the page's one theme (see Themes above). WCAG: `>= 4.5:1` for text,
   `>= 3:1` for graphics — `#0F172A` dark text on `#FACC15` / `#F59E0B`,
   never white on yellow.
4. Typography does the navigation: `Segoe UI` point sizes, bold only for
   titles and live values, every numeric readout with an explicit Citect
   `display_format` (e.g. `###.#`, never a C printf-style decimal format)
   plus a muted units label. Single-line text is left-anchored at
   `AttributeX`; centering uses `text_align: "center"` + box `width`
   (post-typography `ExtentX-X` + `PositionAt`).
5. Button fonts are logical `fonts.DBF` names (`SA_Button`) via
   `PGBUTTON.DBF` — never OS font face names. On dark themes prefer the
   flat `SquareV3` + `touch` + centered `Text` button (no `effect_3d`);
   native `Button` face fills render bright grey.
6. Static colored process runs are `place_polygon(closed: false)`
   (`PolyLineV2`) — static `Pipe` renders `(0,0,0)` black. Symbols use
   `anchor: "top_left"` and returned `bounds:`; pipes connect within
   `<= 16px` of nozzles.
7. One atomic `mutate_graphics_page` batch per screen: `set_page_properties`
   first, then cards → pipes → equipment → text → controls, using `$ref`
   handles and inline `properties`. Z-order is placement order.
8. Trend Object pens bind **Trend Tag** names from `TREND.DBF`
   (e.g. `Tr_SteamPressure`), never raw Variable Tags
   (`SB_SteamPressure`) — Variable Tag pens render blank at Runtime.
   Live analog pointers are `MovementHorizontal` markers, never
   `Rotation` needles on `PolyLineV2` (they do not move at Runtime).
9. No page is done until Visual QA passes: `inspect_graphics_page`
   `layout_diagnostics` shows zero overlaps / out-of-bounds /
   unattached pipe ends / off-palette colours / contrast issues, the
   20-Point Rubric scores `>= 16/20` with zero `0` scores, and
   `preview_graphics_page(mode: "full")` plus a live Runtime check look
   right. Fix, re-inspect, repeat — never hand off before the loop.

Design goal (unchanged): operator-grade, situational-awareness screens an
operator can scan in under 5 seconds — abnormal stands out, normal
recedes, under whichever explicit `theme.json` theme the page declares.
