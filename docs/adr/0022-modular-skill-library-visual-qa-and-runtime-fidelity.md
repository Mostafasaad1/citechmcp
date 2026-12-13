# Modular Skill Library, Visual QA Diagnostics, and Runtime Fidelity (V3.3)

CitechMCP V3.3 replaces the single monolithic HMI design document (`docs/agents/hmi-design-guide.md`) with a **modular 5+1 Guide Resource & Skill Library** backed by single-source markdown, adds **MCP Prompts** (`prompts/list`, `prompts/get`) and mirrored repo **Skill Packs** (`skills/citech-*/SKILL.md`), and fixes five live-evidenced authoring and runtime defects discovered during V3.2 live showcases (`WaterPlantV32` and `SteamBoilerV32`):

1. **Modular 5+1 Guide Library + MCP Prompts + Repo Skill Packs (zero new tools — tool count stays 55):**
   - `citech://guides/hmi-design` remains advertised and backwards-compatible as a **thin router/index** pointing to five focused, composable **Guide Resources**:
     - `citech://guides/scada-bootstrap` — Starter Styles, standalone Topology, MODNET30/CDAB PLC wiring, Alarms, Trend Tags, Cicode, `PGBUTTON.FONT` logical fonts, `Pack`/Compile, and Computer Setup.
     - `citech://guides/hmi-layout-theme` — Real `1920×1080` page coordinate space vs 125% DPI scaling (eliminating the 20% right/bottom dead zone), grid math, ISA-101 dark/light tokens, typography centering around `AttributeX`, and the **dark-theme flat-button recipe** (`SquareV3` rounded card + `touch` + centered `Text` instead of Citect's write-only light-grey native `Button` face).
     - `citech://guides/pid-graphics` — Library Symbol lookup, bottom-anchor/scaling math, port-to-port 90° multi-bend `place_pipe` routing, closed `place_polygon` fills, Symbol Sets, and tank `fill_level`.
     - `citech://guides/instrumentation-trends-alarms` — Live-proven **clockwise-from-12°** `CircleV2` arc gauge convention (`270°..90°` = top semicircle), `TREND.DBF` **Trend Tag** pen rules for `place_trend`, interactive `slider` tracks, and ISA-101 flashing alarm hierarchy.
     - `citech://guides/visual-qa` — Using `inspect_graphics_page.layout_diagnostics`, uncropped `preview_graphics_page`, Builder-vs-Runtime visual differences, and the iterative critique/fix loop.
   - `McpStdioServer` enables `PromptsCapability` and serves **4 MCP Prompts** (`bootstrap_scada_project`, `design_hmi_page`, `wire_pid_and_animations`, `qa_graphics_page`) referencing those guides.
   - Repo-level `skills/citech-*/SKILL.md` files mirror the exact same single-source guide markdown so coding agents (Codex, Claude Code, Antigravity, OpenCode) can load them natively outside MCP resource discovery.
2. **Trend Object `TREND.DBF` Pen Validation (ADR-0004 aligned):**
   - `place_trend` and `set_properties.trend` validate pen expressions against `TREND.DBF` across the **Include** chain as **non-blocking ADR-0004 warnings**.
   - When a pen matches a **Variable Tag** in `VARIABLE.DBF` (not a **Trend Tag**) and a `TREND.DBF` record has `EXPR == <tag>`, the warning explicitly names the matching **Trend Tag** (e.g., `pen 'SB_SteamPressure' is a Variable Tag, not a Trend Tag; did you mean Trend Tag 'Tr_SteamPressure'?`). This prevents blank Runtime **Trend Objects** caused by wiring Variable Tags instead of Trend Tags.
3. **Deterministic `layout_diagnostics` on `inspect_graphics_page` (zero extra COM calls):**
   - `inspect_graphics_page` emits a compact `layout_diagnostics` object by default, computed purely from already-read object bounds (`x, y, width, height`) and `page_appearance` (`width, height`): `canvas_width`, `canvas_height`, `content_bounds`, `canvas_coverage_pct`, `out_of_bounds[]`, `clipped_objects[]`, and `text_overlaps[]` (ignoring deliberate layering such as text inside a background card or pipes behind equipment).
4. **Uncropped Full-Canvas `preview_graphics_page(mode: "full")` (Phase-0 Spike gated):**
   - A **Phase-0 COM & Vendor Spike** probes Graphics Builder (`PageThumbnailToClipboard` at higher sizes such as `1920`, `View`/`Zoom`/export COM members, and live `place_trend` plotting with real `TREND.DBF` Trend Tags) plus audits every installed `pg*.dbf` table in `ProjectIndexHelper` (eliminating reactive `F4019` compile misses) before implementation locks the uncropped preview lane.
5. **Scoped Amendment to ADR-0018 — Optional `set_as_startup: true` on `create_graphics_page`:**
   - _Reopens ADR-0018's rejection of `set_as_startup` on `create_graphics_page`._
   - `create_graphics_page` gains an optional `set_as_startup` boolean (default `false`).
   - When `set_as_startup: false` (default): V1–V3.2 behavior is **100% unchanged** (no Studio Lockout, no `param.dbf` touch).
   - When `set_as_startup: true`: `create_graphics_page` enforces **Studio Lockout** and **Runtime Lockout** upfront (failing `studio_running` / `runtime_running` before touching Graphics Builder or `param.dbf`), creates the **Graphics Page** via standalone COM (`CtDraw32.exe`), and atomically upserts `[Page]Startup` — plus `[MultiMonitors]StartupPageScreen1` when the **Project** inherits Situational Awareness (`SA_Include`) or already carries `[MultiMonitors]` — into `param.dbf` with a **Snapshot Backup** under the same per-**Project** write lock. **Studio Lockout** and **Runtime Lockout** on `param.dbf` remain strictly unbroken.

## Considered Options

- **Keep a single monolithic `citech://guides/hmi-design` resource (V3.2 status quo)**: Rejected because 194 lines cannot hold concrete coordinate math, dark flat-button recipes, arc-angle tables, `TREND.DBF` rules, and full PLC/MODNET30 bootstrap guidance without diluting attention or omitting domain workflows.
- **Move `startup_page` onto `configure_computer_setup` instead of reopening ADR-0018**: Considered to avoid touching `create_graphics_page`'s Studio-Lockout-free path; rejected by user preference in favor of conditional Studio+Runtime Lockout on `create_graphics_page(set_as_startup: true)`, which matches how agents naturally wire a startup page at page-creation time while keeping `param.dbf` strictly protected.
- **Hard-fail `place_trend` offline if a pen is not in `TREND.DBF`**: Rejected because it contradicts ADR-0004's non-blocking wiring warning philosophy and breaks valid Cicode-expression trend pens or pages authored before `TREND.DBF` records are created.
- **Opt-in `include_layout_diagnostics: true` flag on `inspect_graphics_page`**: Rejected because default emission costs zero extra COM calls and gives every agent immediate overlap/bounds feedback during its normal inspect pass.

## Consequences

- Agents receive task-focused, high-signal design and engineering guidance via **Guide Resources**, **MCP Prompts**, and repo **Skill Packs** without bloating the 55-tool MCP surface.
- `place_trend` Variable-Tag-vs-Trend-Tag mistakes are caught immediately with actionable suggestions, and live Runtime trend rendering is proven in the V3.3 live gate.
- `inspect_graphics_page` automatically surfaces layout defects (dead canvas space, clipped cards, overlapping labels) before the user ever sees a screenshot.
- `create_graphics_page(set_as_startup: true)` eliminates manual two-key SA startup parameter wiring while preserving unconditional **Studio Lockout** and **Runtime Lockout** on `param.dbf`.
- A **Phase-0 Spike** is required before implementing the uncropped preview lane and `pg*.dbf` index audit; its verbatim COM/vendor evidence will be appended to this ADR.
