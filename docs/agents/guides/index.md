# CitechMCP Guide Library — Router / Index (ISA-101)

This is the backwards-compatible index served over MCP as
`citech://guides/hmi-design` ("CitechMCP HMI Design Guide",
`text/markdown`). It is a **thin router**, not the monolith it replaced:
read only the focused guide your current step needs, in the order below.

| Guide Resource | Read it when |
|---|---|
| `citech://guides/scada-bootstrap` | Starting or wiring a **Project**: Starter Styles, standalone Topology, MODNET30/CDAB PLC wiring, Equipment, Variable Tags, Alarm Categories & Alarms, Trend Tags, Cicode Files, logical button fonts, startup page, `pack_project` → `compile_project`, Computer Setup. |
| `citech://guides/hmi-layout-theme` | Laying out or theming any Graphics Page: true `1920x1080` canvas coordinates, grid/margin/gutter math, ISA-101 dark/light palettes, typography and `AttributeX` centering, dark-theme flat buttons. |
| `citech://guides/pid-graphics` | Drawing a P&ID: library Symbols, bottom-anchor scaling, port-to-port `place_pipe` routing, closed `place_polygon` fills, Symbol Sets, tank `fill_level`, Z-order, `$ref` batches. |
| `citech://guides/instrumentation-trends-alarms` | Adding live instruments: segmented `CircleV2` arc gauges, live Trend Objects bound to Trend Tags, `TREND.DBF` setup, setpoint `slider`s, flashing alarm indicators. |
| `citech://guides/visual-qa` | Before declaring any page done: `layout_diagnostics`, uncropped preview, Graphics Builder vs Runtime differences, and the mandatory fix-and-recheck loop. |

Typical sequence: **scada-bootstrap → hmi-layout-theme → pid-graphics →
instrumentation-trends-alarms → visual-qa**. The `bootstrap_scada_project`,
`design_hmi_page`, `wire_pid_and_animations`, and `qa_graphics_page` MCP
Prompts walk exactly this sequence.

## Per-Project override precedence

Per-Project `hmi-guidelines.md` files (resource
`citech://projects/{project_name}/hmi-guidelines`) **override** or
complement these built-in guides for that Project — house style, naming,
and approved exceptions live there. Never edit this built-in library per
Project; put Project specifics in its `hmi-guidelines.md` and let it win
on conflict. When nothing Project-specific applies, these guides rule.

## Quick rules (the whole library in nine lines)

1. Author on the true `1920x1080` canvas (content `x: 24..1896`,
   `y: 20..1060`). The old `1536x864` cap is wrong: at 125% Windows DPI
   Runtime scales `1920x1080` by `0.8x` into `1536x864`, so a page
   authored only to the old cap leaves a dead right/bottom margin.
2. 8px grid discipline: `24px` outer margins, `16px` gutters, fixed
   header/content/footer bands, **zero-overlap rule** for anything not
   deliberately layered (label on its card, pipe behind a symbol).
3. Colour is state, not decoration (ISA-101). Dark-Slate canvas
   `#0F172A`, cards `#1E293B`, borders `#334155`, primary text `#F8FAFC`,
   muted text `#94A3B8`. Light Situational Awareness: `#D4D8DC` canvas,
   `#E5E9EC` cards, `#9AA3AB` borders, `#1E293B` text, `#5B6770` muted.
   Semantic status: stopped `#64748B`, running `#22C55E`, fill/flow
   `#06B6D4`, warning `#F59E0B`, alarm flashing `#EF4444`/`#FACC15`.
4. Typography does the navigation: `Segoe UI` point sizes, bold only for
   titles and live values, every numeric readout with an explicit Citect
   `display_format` (e.g. `###.#`, never a C printf-style decimal format)
   plus a muted units label.
5. Button fonts are logical `fonts.DBF` names (`SA_Button`) via
   `PGBUTTON.DBF` — never OS font face names. On dark themes prefer the
   flat `SquareV3` + `touch` + centered `Text` button (see
   `hmi-layout-theme`); native `Button` face fills render bright grey.
6. Pipes run port-to-port with clean 90° multi-bend `place_pipe` point
   lists; Symbols are bottom-anchored and aspect-preserved; check real
   `width`/`height` with `inspect_graphics_page` before snapping pipes.
7. One atomic `mutate_graphics_page` batch per screen: `set_page_properties`
   first, then cards → pipes → equipment → text → controls, using `$ref`
   handles and inline `properties`. Z-order is placement order.
8. Trend Object pens bind **Trend Tag** names from `TREND.DBF`
   (e.g. `Tr_SteamPressure`), never raw Variable Tags
   (`SB_SteamPressure`) — Variable Tag pens render blank at Runtime.
9. No page is done until Visual QA passes: `inspect_graphics_page`
   `layout_diagnostics` shows zero overlaps / out-of-bounds, and
   `preview_graphics_page(mode: "full")` plus a live Runtime check look
   right. Fix, re-inspect, repeat — never hand off before the loop.

Design goal (unchanged): operator-grade, situational-awareness screens an
operator can scan in under 5 seconds — abnormal stands out, normal
recedes. Muted greys for background and still equipment; saturated colour
reserved only for abnormal/emergency state and the few controls that
matter.
