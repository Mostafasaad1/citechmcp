# CitechMCP V3.3 Specification — Modular Skill Library, Visual QA Diagnostics & Runtime Fidelity

**Status**: `ready-for-agent`

## Problem Statement

With V1–V3.2 shipped (**55 tools**, 1,374 passing offline tests, and live dark-theme SCADA showcases proven in `WaterPlantV32` and `SteamBoilerV32`), **CitechMCP** can author, animate, compile, and run complete Citect SCADA 2018 R2 **Projects**. However, deep codebase inspection and visual review of our live Runtime screenshots exposed **six concrete authoring, visual QA, and runtime-fidelity defects** that hold generated screens back from true commercial-grade polish:

1. **Monolithic design doc, zero MCP Prompts, zero modular skills**: A single 194-line `docs/agents/hmi-design-guide.md` (`citech://guides/hmi-design`) tries to cover everything loosely, while non-graphics workflows (Starter Styles, MODNET30/CDAB PLC wiring, Alarms, **Trend Tags**, Cicode, **Computer Setup**, Pack/Compile pitfalls) have no skill guidance at all, and `McpStdioServer` does not advertise MCP **Prompts** (`prompts/list` / `prompts/get`) or ship repo-installable `skills/` packs.
2. **Blank Runtime Trend Objects caused by Variable-Tag-vs-Trend-Tag confusion**: In Citect SCADA (`PGTREND.DBF`), **Trend Object** pens must reference **Trend Tag** names from `TREND.DBF` (e.g. `Tr_SteamPressure`), not raw **Variable Tags** (`SB_SteamPressure`). Currently `GraphicsMutationService` validates `place_trend` / `set_properties.trend` pen expressions against `VARIABLE.DBF`, silently emitting zero warnings when an agent passes a **Variable Tag**—producing a blank chart at **Runtime**.
3. **20% dead canvas margin & cropped Builder previews**: `docs/agents/hmi-design-guide.md` instructs agents to cap layouts at `1536×864`, even though Citect **Runtime** on 125% Windows DPI scales a full `1920×1080` **Graphics Page** down by `0.8×` into `1536×864` (leaving 20% empty right/bottom space when authored to `1500×830`). Meanwhile `preview_graphics_page(mode: "full")` captures the unzoomed Builder client window (`1536×780`), cropping the bottom row of cards during visual QA.
4. **Zero automated Layout Diagnostics in `inspect_graphics_page`**: `inspect_graphics_page` already reads object geometry (`x, y, width, height`) and `page_appearance` (`width, height`), yet reports no coverage ratio, out-of-bounds/clipped objects, or unintended text/label overlaps—forcing agents to discover layout collisions and disconnected pipes only after capturing screenshots.
5. **Undocumented Citect visual quirks baked into generated screens**: Native `Button` face fills (`PropertiesButtonPutEx`) are write-only and render glaring bright-grey Win32 boxes on dark `#0F172A` themes (whereas rounded dark `SquareV3` + `touch` + centered `Text` renders sleek flat dark buttons); `CircleV2` arc angles run **clockwise from 12 o'clock** (`270°..90°` = top semicircle); and `Text` `text_align: "center"` centers around `AttributeX` rather than `x + width/2`.
6. **Startup page wiring friction & reactive `pg*.dbf` index fixes**: Agents expect `create_graphics_page(set_as_startup: true)` to wire `[Page]Startup` (and `[MultiMonitors]StartupPageScreen1` for Situational Awareness **Projects**) without manual two-key parameter calls, and `ProjectIndexHelper` has been patched reactively one table at a time (`pgdynobj`, `pgbutton`, `pgtouch`, `pgtrend`) instead of auditing all vendor `pg*.dbf` tables systematically.

## Solution

**CitechMCP V3.3** delivers a modular single-source skill/guide architecture plus five targeted engineering, visual-QA, and runtime-fidelity upgrades while keeping the **55-tool** surface unchanged and 100% V1–V3.2 backwards-compatible (ADR-0022):

1. **Modular 5+1 Guide Resource Library, MCP Prompts & Repo Skill Packs**:
   - Refactor `citech://guides/hmi-design` into a backwards-compatible **thin router/index** pointing to five focused **Guide Resources** embedded from single-source markdown (`docs/agents/guides/*.md`):
     1. `citech://guides/scada-bootstrap` — Starter Styles, standalone **Topology**, MODNET30/CDAB PLC wiring, **Alarms**, **Trend Tags**, **Cicode Files**, `PGBUTTON.FONT` logical fonts, **Pack**/Compile, and **Computer Setup**.
     2. `citech://guides/hmi-layout-theme` — True `1920×1080` canvas coordinates vs 125% DPI scaling, 8px/16px grid math, ISA-101 dark/light colour tokens, `AttributeX` text centering, and the **dark-theme flat-button recipe** (`SquareV3` rounded card + `touch` + centered `Text`).
     3. `citech://guides/pid-graphics` — Library **Symbol** search, bottom-anchor & scaling math, port-to-port 90° multi-bend `place_pipe` routing, closed `place_polygon` fills, **Symbol Sets**, and tank `fill_level`.
     4. `citech://guides/instrumentation-trends-alarms` — Live-proven clockwise-from-12° `CircleV2` arc gauge angles (`270°..90°`), `TREND.DBF` **Trend Tag** pen setup for live Runtime **Trend Objects**, interactive `slider` rails, and ISA-101 flashing alarm hierarchy.
     5. `citech://guides/visual-qa` — Using `inspect_graphics_page.layout_diagnostics`, uncropped `preview_graphics_page`, Builder-vs-**Runtime** visual differences, and the iterative critique/fix QA loop.
   - Enable `PromptsCapability` in `McpStdioServer` serving **4 MCP Prompts** (`bootstrap_scada_project`, `design_hmi_page`, `wire_pid_and_animations`, `qa_graphics_page`) referencing the modular guides.
   - Ship mirrored repo **Skill Packs** in `skills/citech-*/SKILL.md` (with a unit test verifying drift-free alignment against the single-source embedded guides).
2. **`TREND.DBF` Pen Validation on `place_trend` / `set_properties.trend` (ADR-0004 aligned)**:
   - Check **Trend Object** pen expressions against `TREND.DBF` across the **Project** + **Include** chain as non-blocking warnings.
   - When a pen does not match any **Trend Tag** in `TREND.DBF` but matches a **Variable Tag** in `VARIABLE.DBF`, emit an actionable warning—and if a `TREND.DBF` record has `EXPR == <variable_tag>`, explicitly suggest that exact **Trend Tag** name.
3. **Default Deterministic `layout_diagnostics` in `inspect_graphics_page`**:
   - Compute and emit a compact `layout_diagnostics` object on every `inspect_graphics_page` call using already-read object bounds (`x, y, width, height`) and `page_appearance` (`width, height`) with **zero extra COM calls**: `canvas_width`, `canvas_height`, `content_bounds`, `canvas_coverage_pct`, `out_of_bounds[]`, `clipped_objects[]`, and `text_overlaps[]` (ignoring intentional layering such as text inside a background card or pipes behind symbols).
4. **Uncropped Full-Canvas `preview_graphics_page(mode: "full")` & Complete `pg*.dbf` Index Audit (Phase-0 Spike gated)**:
   - Run a **Phase-0 COM & Vendor Spike** probing `PageThumbnailToClipboard` at higher pixel sizes (e.g. `1920`), any `View`/`Zoom`/export Graphics Builder COM members, live **Runtime** `place_trend` curve rendering with real `TREND.DBF` **Trend Tags**, and every `pg*.dbf` table in an installed Citect project against vendor `ReIndex.exe`.
   - Implement the Spike-locked uncropped full-canvas preview capture lane (with metadata reporting actual capture dimensions/zoom/cropped status) and complete `ProjectIndexHelper` `pg*.dbf` coverage so `pack_project` never leaves an unindexed page table (`F4019`).
5. **Scoped ADR-0018 Amendment — `create_graphics_page(set_as_startup: true)`**:
   - Add optional `set_as_startup` boolean (default `false`) on `create_graphics_page`.
   - `set_as_startup: false` (default) preserves exact V1–V3.2 behavior (no **Studio Lockout**, no `param.dbf` write).
   - `set_as_startup: true` enforces **Studio Lockout** and **Runtime Lockout** upfront (before touching Graphics Builder or `param.dbf`), creates the **Graphics Page** via standalone COM (`CtDraw32.exe`), and atomically upserts `[Page]Startup` — plus `[MultiMonitors]StartupPageScreen1` when the **Project** inherits `SA_Include` or already has `[MultiMonitors]` rows — into `param.dbf` with a **Snapshot Backup** under the per-**Project** write lock.

## User Stories

### Modular Skill Library, Guide Resources & MCP Prompts
1. As an AI agent connected over MCP, I want `resources/list` to advertise `citech://guides/hmi-design` (thin router/index) plus five focused `citech://guides/*` **Guide Resources**, so I can load only the exact SCADA engineering, layout, P&ID, instrumentation, or QA rules needed for my current step without drowning in a single monolithic doc.
2. As an AI agent or human using an MCP client, I want `prompts/list` and `prompts/get` to offer 4 structured workflow prompts (`bootstrap_scada_project`, `design_hmi_page`, `wire_pid_and_animations`, `qa_graphics_page`), so I can start complex SCADA workflows with proven step sequences and guide references.
3. As a coding agent working in the repo (Codex, Claude Code, Antigravity, OpenCode), I want mirrored `skills/citech-*/SKILL.md` packs checked for consistency with the embedded guides, so local agent sessions inherit the exact same visual design & Citect SCADA recipes.

### Runtime Trend Fidelity & Complete `pg*.dbf` Reindexing
4. As an AI agent authoring a live **Trend Object**, I want `mutate_graphics_page` to check `place_trend` / `set_properties.trend` pens against `TREND.DBF` and warn me with the exact matching **Trend Tag** name if I accidentally pass a **Variable Tag**, so embedded trends actually plot live curves at **Runtime** instead of rendering blank boxes.
5. As an AI agent running `pack_project` → `compile_project` after repeated page edits, I want `ProjectIndexHelper` to cover every Spike-verified vendor-indexed `pg*.dbf` table so compile never fails with surprise `F4019 File not indexed` errors.

### Visual QA Diagnostics & Uncropped Previews
6. As an AI agent inspecting a **Graphics Page**, I want `inspect_graphics_page` to automatically return `layout_diagnostics` (canvas bounds, coverage %, out-of-bounds/clipped objects, and unintended text/label overlaps) with zero extra COM overhead, so I can detect and fix overlaps or dead margins programmatically before capturing screenshots.
7. As an AI agent visually reviewing a `1920×1080` **Graphics Page**, I want `preview_graphics_page(mode: "full")` to capture the entire page uncropped (via the Spike-proven lane) and report explicit capture/crop metadata, so bottom cards are never silently cut off on 125%-DPI displays.

### Ergonomic Startup Page Wiring
8. As an AI agent creating a **Project**'s main screen while Studio and **Runtime** are closed, I want `create_graphics_page(..., set_as_startup: true)` to create the page and atomically wire `[Page]Startup` (and `[MultiMonitors]StartupPageScreen1` on Situational Awareness **Projects**) into `param.dbf` with **Snapshot Backup** and strict **Studio Lockout** / **Runtime Lockout** protection.

## Implementation Decisions

- **Zero New Top-Level Tools (55 Tools Preserved, ADR-0022)**: All V3.3 capabilities extend existing tools (`inspect_graphics_page`, `mutate_graphics_page`, `preview_graphics_page`, `create_graphics_page`, `pack_project`), existing `resources/*` handlers, and the standard MCP `prompts/*` protocol capability.
- **Single-Source Guide Markdown & Drift Prevention**:
  - Canonical markdown files live under `docs/agents/guides/` (`index.md` backing `citech://guides/hmi-design`, plus `scada-bootstrap.md`, `hmi-layout-theme.md`, `pid-graphics.md`, `instrumentation-trends-alarms.md`, `visual-qa.md`), embedded into `CitechMcp.Core.dll` via `<EmbeddedResource>`.
  - `docs/agents/hmi-design-guide.md` either becomes the index source or points cleanly to `docs/agents/guides/index.md` (single source of truth; zero duplicated prose).
  - `skills/citech-*/SKILL.md` packs carry valid agent-skill YAML frontmatter plus the mirrored guide body, guarded by an offline unit test that fails if any skill pack drifts from its embedded guide source.
- **MCP Prompts (`McpStdioServer.cs`)**:
  - Advertise `Prompts = new PromptsCapability()` alongside `Tools` and `Resources`.
  - Wire `ListPromptsHandler` and `GetPromptHandler` through a pure Core `McpPromptCatalog` class (testable offline without stdio).
  - Unknown prompt names return standard MCP `InvalidParams` error.
- **Pure Geometry `LayoutDiagnosticsAnalyzer` in Core**:
  - Deterministic, side-effect-free analyzer consuming `(IReadOnlyList<GraphicsPageObject>, PageAppearanceInfo)` and returning a compact `layout_diagnostics` dictionary.
  - Overlap detection targets **Text-vs-Text** (and label-vs-button/control text) collisions using positive intersection area (with a small 1px tolerance for adjacent borders) while explicitly ignoring deliberate parent-child containment (e.g., Text inside a larger `SquareV3`/`CircleV2` card, pipes behind symbols/vessels).
  - Coverage % computes the union/bounding-box span of placed content against `(canvas_width × canvas_height)` (omitting `layout_diagnostics` canvas-relative fields gracefully when `page_appearance` dimensions are unavailable).
- **`TREND.DBF` Pen Resolution (ADR-0004)**:
  - `GraphicsMutationService` loads `TREND.DBF` (`NAME`, `EXPR`) across the **Project** + **Include** chain when any operation in the batch is `place_trend` or sets `trend` properties.
  - Pen matching is case-insensitive against `TREND.DBF` `NAME`; unresolved pens check `VARIABLE.DBF` and `TREND.DBF` `EXPR` to emit targeted suggestions (`did you mean Trend Tag '...'?`) without blocking the write.
- **Scoped ADR-0018 Amendment (`create_graphics_page` `set_as_startup`)**:
  - Pre-check Studio Lockout + Runtime Lockout **before** acquiring Graphics Builder COM when `set_as_startup: true` (so a running Studio never leaves a half-created page without startup wiring).
  - Backup `param.dbf` alongside `PAGES.DBF` under the same `operation_id` and write `[Page]Startup` (+ `[MultiMonitors]StartupPageScreen1` when `SA_Include` is in the **Include** chain or `[MultiMonitors]` already exists in `param.dbf`).
- **Mandatory Phase-0 Spike First**:
  - Before implementing uncropped preview capture, `pg*.dbf` index expansion, or live trend verification, run an isolated Phase-0 Spike against Citect SCADA 2018 R2 recording verbatim evidence in an ADR-0022 addendum:
    1. `PageThumbnailToClipboard(1920)` vs `PrintWindow` vs any `View`/`Zoom` COM member on a full `1920×1080` page (measuring output resolution, clipping, and visual fidelity).
    2. Complete scan of all `pg*.dbf` files in an installed Citect project against vendor `ReIndex.exe` (recording exact working key column or unindexed status for each).
    3. Live Runtime proof of a `place_trend` **Trend Object** bound to real `TREND.DBF` **Trend Tags** (`Tr_*`) verifying visible live plotted curves at Runtime.

## Testing Decisions

- **Reuse Existing Seams (Zero New Seams)**:
  1. **Guide, Prompt & Skill Drift Tests (`McpStdioServer` / `McpPromptCatalog` / `GuideCatalog`)**: Offline tests asserting `resources/list` advertises all 6 `citech://guides/*` URIs + per-project overrides, `resources/read` returns non-empty markdown for each, `prompts/list` returns all 4 prompts, `prompts/get` returns valid prompt messages (and rejects unknown names), `skills/citech-*/SKILL.md` matches single-source markdown, and MCP tool count remains **55**.
  2. **Core Service & Analyzer Seam (`ToolRegistry.Dispatch` + `FakeGraphicsBuilderBridge`)**:
     - `LayoutDiagnosticsAnalyzer` unit tests: clean 1920×1080 layout (0 issues, high coverage), 20% dead-zone low-coverage warning, out-of-bounds/clipped objects, Text-vs-Text overlap detection, intentional Text-inside-card non-overlap, missing `page_appearance` graceful handling.
     - `place_trend` / `set_properties.trend` `TREND.DBF` warning tests: valid **Trend Tag** (own & inherited) → 0 warnings; **Variable Tag** with matching `TREND.DBF` `EXPR` → actionable suggestion warning; unknown pen → unresolved Trend Tag warning.
     - `create_graphics_page(set_as_startup: true)` tests: Studio running → `studio_running` (0 Builder calls, 0 `param.dbf` writes); Runtime running → `runtime_running`; clean closed run on SA project → creates page + writes `[Page]Startup` AND `[MultiMonitors]StartupPageScreen1` with `param.dbf` Snapshot Backup; clean closed run on non-SA project → writes `[Page]Startup` only; `set_as_startup: false` (default) → runs with Studio open unchanged.
     - `PackCompileToolTests`: regression tests for every Spike-verified `pg*.dbf` table added to `ProjectIndexHelper`.
  3. **Bridge COM Seam (`IComInvoker` with scripted fake)**: Tests for the Spike-locked uncropped `preview_graphics_page(mode: "full")` lane, fallback chain, and capture/crop metadata fields.
  4. **Live V3.3 Done Gate (opt-in `[LiveFact]` in isolated temp `--user-root`)**: Follow the new modular `citech://guides/*` + MCP Prompts to build a full `1920×1080` dark-theme SCADA screen using `create_graphics_page(set_as_startup: true)`, flat dark `SquareV3`+`touch`+`Text` buttons, real `TREND.DBF` **Trend Tag** pens, `layout_diagnostics` asserting **0 overlaps / 0 out-of-bounds / full-canvas coverage**, uncropped `preview_graphics_page(mode: "full")` capturing all cards, 0-error compile across repeated pack/recreate cycles, and live **Runtime** proof showing visible plotted trend curves + zero dead canvas margin.

## Out of Scope (Deferred)

- Authoring new custom **Genies**, **Super Genies**, or **Templates** (`PageNewTemplate`, `PageSaveAsEx` library authoring).
- Adding new top-level MCP tools (tool count remains strictly **55**).
- Reading raw symbol pixel bounds directly from binary `.ctl` geometry blobs (deferred; agents use `inspect_graphics_page` bounds + `pid-graphics` guide conventions).
- **V4 Roadmap**: **Equipment Types** & Equipment Update engine, operational/security tables (**Devices**, **Events**, **Labels**, **Users/Roles**), live CtAPI active alarm & historical trend queries, `.ctz` archive backup/restore packaging, and cross-reference project auditing (`audit_project`).

## Further Notes

- Companion domain documentation: `GLOSSARY.md` (**Guide Resource**, **Layout Diagnostics**), [ADR-0022](file:///D:/CitechMcp_project_/docs/adr/0022-modular-skill-library-visual-qa-and-runtime-fidelity.md) (with scoped amendment to [ADR-0018](file:///D:/CitechMcp_project_/docs/adr/0018-standalone-computer-setup-and-project-parameters.md)).
- All existing safety invariants (**System Project** write block, **Studio Lockout**, **Runtime Lockout**, **Runtime Write Gate**, per-**Project** locks, **Snapshot Backups**, atomic rollback) remain strictly enforced.
