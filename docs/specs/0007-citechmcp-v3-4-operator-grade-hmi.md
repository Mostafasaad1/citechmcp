# CitechMCP V3.4 Specification — Operator-Grade HMI Geometry, Honest Visual QA & Procedural Skills

**Status**: `ready-for-agent`

## Problem Statement

A senior HMI / control-room design review (ISA-101, ISA-18.2, EEMUA 201) of V3.2 and V3.3 live screenshots, guides, skills, and geometry code proved that while **CitechMCP**'s SCADA plumbing is solid (**55 tools**, live Modbus TCP, live trends, 0-error compile, uncropped `1920×1080` previews), its visual design outputs remain at **demo level rather than operator level** due to five root causes:

1. **Broken visual primitives & placement traps**:
   - `text_align: "center"` renders text left-anchored at `x` (misaligning `"PUMP ON"`, `"Tank 101"`, and KPI readouts), and the V3.3 guide codified a broken `AttributeX` workaround instead of fixing it.
   - `effect_3d: raised` creates bright classic Win32 bevels around dark cards and turned the V3.3 pipe black (`line_width: 6` + `effect_3d` over default black outline).
   - Bottom-anchored library **Symbols** and **Symbol Sets** grow upward from `y` into card headers because `place_symbol` / `place_symbol_set` expose no top-left anchor conversion.
   - `place_trend` shrinks right-anchored to `samples × pixels_per_sample`, pushing authors toward narrow postage-stamp charts instead of filling their card.
   - Dark-theme pages built on `situational_awareness.blank@-HD1080` inherit an empty 150 px top band meant for light SA header furniture.
2. **Dishonest `LayoutDiagnosticsAnalyzer` metrics**:
   - `text_overlaps` checks only `Text↔Text` and `Text↔Button`, completely missing the pump **Symbol Set** covering `"Pump P-101"` and the gauge arc slicing through `"LEVEL"`.
   - Inaccurate text extents caused false-positive overlaps on tight label→unit spacing, driving authors to inflate gaps to 20–70 px (Goodhart's law).
   - Single-bounding-box `canvas_coverage_pct` reports 82.3% coverage even when half a card is empty.
   - No check detects disconnected pipes (`pipe_endpoints_unattached`), off-palette colours (`#38BDF8`), or WCAG contrast failures (white text on `#FACC15` yellow at 1.6:1).
3. **Internal contradictions & factual errors in `docs/agents/guides/*.md`**:
   - Guides claim saturated colour is reserved for abnormal states while specifying bright `#22C55E` running pumps, `#06B6D4` tanks, and permanent red gauge arcs in normal state; say never mix alignments inside one card while prescribing left labels + centered KPIs; claim `40011` is the first holding register (it is `40001`), call `CDAB` a device (it is a word order), tell agents to animate gauge needles with `movement` instead of rotation, and mix `20` into an 8 px / 24 px grid.
4. **Verbatim-copy skills & missing operator-grade patterns**:
   - `skills/citech-*/SKILL.md` are word-for-word copies of `docs/agents/guides/*.md`, adding zero procedural playbooks, decision trees, copy-paste JSON batches, golden reference links, or anti-pattern galleries.
   - Missing ISA-101 L1–L3 display hierarchy, safe operator controls (Start/Stop split, confirmation, privilege, commanded-vs-actual feedback—never one-click `"TOGGLE BURNER"`), ISA-18.2 alarm priority shapes (unack-flash / ack-steady), data-quality indicators, PV+SP+deviation analog pointers, and full-width labeled trends (axes, scale, time span, adjacent legend).
5. **Plumbing-only Done Gates with no independent visual review**:
   - Done Gates verified compile/tag/metric checks while visible overlaps, black pipes, and misaligned labels shipped unchecked.

## Solution

**CitechMCP V3.4** resolves every P0, P1, and P2 design review finding across five vertical pillars while preserving **55 tools** and 100% V1–V3.3 backwards compatibility (ADR-0023):

1. **Phase-0 Visual Geometry COM Spike**:
   - Empirically lock in isolated `%TEMP%` (appended verbatim to ADR-0023):
     1. `AttributeTextJustification` (0/1/2) behavior on 3 `Text` objects at identical `x` (actual pixel rendering + `AttributeX`/`AttributeExtentX` read-back).
     2. `effect_3d` + `line_width` + `line_color` rendering on `Pipe` and dark `SquareV3` cards.
     3. Library **Symbol**/**Symbol Set** anchor offsets (`X/Y/ExtentX/ExtentY`) and clean blank `1920×1080` page creation without `situational_awareness.blank@-HD1080` (zero 150 px empty top band).
     4. Live **Runtime** moving gauge pointer (`Rotation` or `Movement` animation) over a muted analog gauge band.
2. **Geometry & Placement Ergonomics (`mutate_graphics_page`, zero new tools)**:
   - **Fix `text_align` centering** per Spike evidence (fixing COM put/code ordering or adding bridge-level horizontal centering / box-centered `x` calculation when `width` is supplied on `Text`/`number_display` with `text_align: "center"` / `"right"`), and return actual rendered object bounds (`x, y, width, height`) in placement results.
   - **`place_trend` auto-fit box sizing**: when `width` is supplied without explicit `samples`/`pixels_per_sample` (or with `fit_width: true`), automatically choose `samples` and `pixels_per_sample` (respecting `1..32767` and `1..32`) so the rendered **Trend Object** fills the requested box cleanly instead of shrinking right-anchored.
   - **Symbol `anchor` (`"top_left"` | `"bottom_left"`, default `"top_left"`)**: on `place_symbol` and `place_symbol_set`, read the placed bounding box on STA and shift cleanly when `anchor == "top_left"` so symbols never climb upward into card headers; preserve `"bottom_left"` for explicit legacy callers.
   - **Dark-theme `effect_3d` / pipe guard**: emit non-blocking ADR-0004 design warnings when `effect_3d` is combined with `Pipe` or dark-canvas cards (`#0F172A` / `#1E293B`), and ensure `Pipe` sets `line_color` or hairline width cleanly per Spike proof.
3. **Machine-Readable `theme.json` & Honest `LayoutDiagnosticsAnalyzer` v2**:
   - Embed **`theme.json`** (`src/CitechMcp.Core/Environment/theme.json`, exposed as **`citech://guides/theme.json`**) defining **3 explicit, contradiction-free Theme Palettes**:
     - `isa101_dark` *(default — quiet High-Performance ISA-101 Dark)*
     - `isa101_light` *(High-Performance ISA-101 Light — paired with native SA templates)*
     - `vivid_dark` *(opt-in Modern Vivid Dark SCADA — green=running, cyan=fluid, zero Win32 bevels/grey buttons/permanent red bands/contrast violations)*
   - Upgrade `LayoutDiagnosticsAnalyzer` (pure Core math, zero extra COM calls):
     - **`object_overlaps[]`**: Text overlapping ANY non-container foreground object (`Symbol`, `Set`, `CircleV2` arc, `Pipe`, `Trend`, `PolyLineV2`), excluding deliberate containment inside larger cards or flat-buttons.
     - **Glyph-aware text extent estimation**: compute realistic glyph bounding boxes from font/size/text (when Builder extents are absent or inflated) to eliminate false-positive overlaps on tight `4–8 px` label→unit spacing.
     - **32 px Occupancy Grid (`occupancy_coverage_pct`) + per-card `empty_area_pct`**: honest density metric alongside backwards-compatible `canvas_coverage_pct`.
     - **Pipe connectivity (`pipe_endpoints_unattached[]`)**: flag `Pipe` start/end vertices farther than 16 px from any symbol, vessel, or connecting pipe.
     - **Palette & WCAG contrast validation (`off_palette_colors[]`, `contrast_issues[]`)**: check colours against `theme.json` and enforce WCAG `>= 4.5:1` for text / `>= 3:1` for graphics (explicitly catching white-on-yellow `1.6:1` alarms).
4. **Reference Guides + Procedural Skills + 5th MCP Prompt (`layout_grid`)**:
   - Fix every factual error & contradiction in `docs/agents/guides/*.md` (`40001`, CDAB word order, needle rotation, 24 px 8 px-aligned envelope `x: 24..1896, y: 24..1056`, 3-theme explicit token tables from `theme.json`, template-to-theme pairing, ISA-101 L1–L3 hierarchy, safe operator controls, ISA-18.2 priority shapes + unack-flash/ack-steady, data-quality styling, PV+SP+deviation indicators, labeled full-width trends).
   - Rewrite `skills/citech-*/SKILL.md` as **procedural playbooks** (trigger-condition frontmatter descriptions *"Use when..."*, step-by-step workflows, copy-paste `mutate_graphics_page` JSON recipes, decision trees, bad-vs-good anti-pattern gallery, golden reference pointers, and the **20-point Design Acceptance Rubric**). Replace the verbatim-copy drift test with a **semantic consistency test** checking valid `citech://guides/*` URIs, valid `theme.json` hex tokens, and valid tool names.
   - Add a **5th MCP Prompt (`layout_grid`)** outputting deterministic 12-column HD1080 card rectangles for canonical archetypes (`overview`, `unit`, `trend`, `faceplate`), and embed the **20-point Design Acceptance Rubric** (ship `>= 16/20`, zero `0`s) into `qa_graphics_page`.
5. **Gold-Standard V3.4 Reference Showcase + Independent Visual Reviewer Gate**:
   - Leave existing `examples/` untouched and add one gold-standard V3.4 operator-grade showcase (`examples/operator-hmi-v34/`, multi-page L1/L2/L3 hierarchy, safe Start/Stop split with confirmation + privilege + feedback, quiet ISA-101 dark default with live analog pointer + PV/SP/deviation, full-width labeled trend with axes/time span/adjacent legend, populated 72 px Header Bar + 56 px Footer Bar, 0 `LayoutDiagnostics v2` defects) linked from the skills.
   - Gate V3.4 completion on BOTH the opt-in `[LiveFact]` `Live_V34_OperatorGradeHmiDoneGate` AND an **independent visual reviewer** (different review agent given ONLY the 20-point rubric and PNG screenshots, never the author's narrative) scoring **`>= 16/20` with zero `0` scores**.

## User Stories

### Geometry & Visual Primitives
1. As an AI agent placing centered button captions or KPI readouts with `text_align: "center"`, I want the text to actually render centered in its target box (per Spike-proven mechanics) rather than starting left-anchored at `x`.
2. As an AI agent placing a library **Symbol** or **Symbol Set**, I want top-left placement (`anchor: "top_left"` default) and actual rendered bounds returned so symbols never climb upward into card headers and pipes snap directly onto equipment ports.
3. As an AI agent placing a live **Trend Object**, I want `place_trend` to automatically size `samples` / `pixels_per_sample` to fill my requested box width so trends are full-width and legible without right-edge shrinkage surprises.
4. As an AI agent building a dark-theme HMI, I want a clean blank `1920×1080` page without a wasted 150 px light SA header band, and clear warnings if `effect_3d` or missing `line_color` would render a dark-theme pipe black or add classic Win32 bevels.

### Honest Visual QA & Machine-Readable Theme
5. As an AI agent inspecting a **Graphics Page**, I want `layout_diagnostics` to report foreground `object_overlaps`, honest 32 px `occupancy_coverage_pct` + per-card `empty_area_pct`, `pipe_endpoints_unattached`, `off_palette_colors`, and WCAG `contrast_issues` using glyph-accurate text bounds so QA tells the truth and never forces bloated 20–70 px gaps.
6. As an AI agent choosing colours, I want `citech://guides/theme.json` to supply exact machine-readable tokens for `isa101_dark`, `isa101_light`, and `vivid_dark` so guides, skills, and diagnostics share one source of truth.

### Procedural Skills, Safe Controls & Independent Review
7. As an AI agent designing a new screen, I want `prompts/get("layout_grid")` to give me exact 12-column HD1080 archetype rectangles (`overview`, `unit`, `trend`, `faceplate`) so I stop improvising ragged card proportions.
8. As a coding agent using `skills/citech-*/SKILL.md`, I want procedural playbooks with trigger conditions, copy-paste JSON batches, safe-control faceplate recipes (Start/Stop split, confirm, privilege, feedback), ISA-18.2 alarm priority shapes, data-quality states, anti-pattern tables, and a golden V3.4 reference screenshot + JSON.
9. As a control-room engineer reviewing generated HMIs, I want `qa_graphics_page` and the V3.4 Done Gate to enforce the 10-criterion, **20-point Design Acceptance Rubric** (`>= 16/20`, zero `0`s) via an independent visual reviewer.

## Implementation Decisions

- **Zero New Top-Level Tools (55 Tools Preserved, ADR-0023)**: All V3.4 capabilities extend existing tools (`mutate_graphics_page`, `inspect_graphics_page`), add one machine-readable MCP Resource (`citech://guides/theme.json`, bringing embedded guides to 7), add a 5th MCP Prompt (`layout_grid`, bringing prompts to 5), and upgrade `skills/citech-*/SKILL.md`.
- **Mandatory Phase-0 Visual Geometry COM Spike First**: Lock `AttributeTextJustification` rendering, `effect_3d`/`line_width` pipe behavior, symbol anchor offsets, clean blank `1920×1080` creation, and live analog pointer animation verbatim in ADR-0023 before writing geometry bridge code.
- **Single-Source `theme.json`**: Embedded in `CitechMcp.Core.dll`, served via `GuideCatalog` (`citech://guides/theme.json`, `application/json`), parsed by `ThemeCatalog` for `LayoutDiagnosticsAnalyzer` palette & WCAG contrast validation, and verified against every hex token appearing in `docs/agents/guides/*.md` and `skills/citech-*/SKILL.md`.
- **Backwards-Compatible `LayoutDiagnostics` v2**: Retain existing keys (`object_count`, `content_bounds`, `text_overlaps`, `text_overlap_count`, `canvas_width`, `canvas_height`, `canvas_coverage_pct`, `out_of_bounds`, `clipped_objects`) while adding `object_overlaps`, `object_overlap_count`, `occupancy_coverage_pct`, `card_emptiness`, `pipe_endpoints_unattached`, `off_palette_colors`, and `contrast_issues` so zero V3.3 callers break.
- **Semantic Consistency Test Replacing Verbatim Skill Mirroring**: Guides (`docs/agents/guides/*.md`) are reference specs; Skills (`skills/citech-*/SKILL.md`) are procedural playbooks. Automated tests assert every skill has trigger-style YAML frontmatter (`Use when...`), references only real `citech://guides/*` URIs, real tool names, and real `theme.json` tokens, and contains zero factual errors (`40011` as first register, `%.1f`, etc.).

## Testing Decisions

- **Reuse Existing Seams (Zero New Seams)**:
  1. **Core Theme & Diagnostics Seam (`ThemeCatalog`, `LayoutDiagnosticsAnalyzer`, `InspectGraphicsPage`)**: Offline unit tests covering all 3 `theme.json` palettes, WCAG relative-luminance contrast math (`#FFFFFF` on `#FACC15` flagged `1.6:1`; `#0F172A` on `#FACC15` passes), `object_overlaps` (pump over header, arc over label, deliberate card containment excluded), glyph-accurate text bounds (no false overlap at 4–8 px label→unit gap), 32 px occupancy grid + per-card emptiness, `pipe_endpoints_unattached`, and `off_palette_colors`.
  2. **COM Bridge Seam (`IComInvoker` with scripted fake)**: Tests for Spike-locked `text_align` centering, `place_trend` box auto-fit (`samples` × `pixels_per_sample` matching width + crash guard `pps >= 1`), `place_symbol`/`place_symbol_set` `anchor: "top_left"` conversion & bounds return, and `effect_3d` dark-theme/pipe warnings.
  3. **Guide, Prompt & Procedural Skill Seam (`GuideCatalog`, `McpPromptCatalog`, `ProtocolStdioTests`)**: Tests verifying 7 embedded resources (including `citech://guides/theme.json`), 5 MCP prompts (`layout_grid` returning exact 12-col HD1080 rectangles for all 4 archetypes + `qa_graphics_page` containing the 20-point rubric), semantic skill consistency test, and MCP tool count strictly **55**.
  4. **Live V3.4 Operator-Grade Done Gate + Gold-Standard Showcase + Independent Visual Review**:
     - Opt-in `[LiveFact]` `Live_V34_OperatorGradeHmiDoneGate` + `examples/operator-hmi-v34/` proving 0 compile errors, 0 `LayoutDiagnostics v2` defects (0 `object_overlaps`, 0 `pipe_endpoints_unattached`, 0 `contrast_issues`, 0 `off_palette_colors`, high `occupancy_coverage_pct`), uncropped `1920×1080` preview, live Runtime curves + analog pointer movement + safe Start/Stop controls, AND an **independent visual reviewer** scoring **`>= 16/20` with zero `0` scores** on the 20-point rubric.

## Out of Scope (Deferred)

- Modifying or deleting existing `examples/steam-boiler-v32`, `examples/water-plant-v32`, or earlier showcases (kept intact as historical artifacts per user decision).
- Adding new top-level MCP tools (tool count remains strictly **55**).
- Custom **Genie** / **Super Genie** / **Template** binary library authoring.
- **V4 Roadmap**: **Equipment Types** & Equipment Update engine, operational/security tables (**Devices**, **Events**, **Labels**, **Users/Roles**), live CtAPI active alarm & historical trend queries, `.ctz` archive backup/restore packaging, and cross-reference project auditing (`audit_project`).

## Further Notes

- Companion domain documentation: [GLOSSARY.md](file:///D:/CitechMcp_project_/GLOSSARY.md) (**Layout Diagnostics**, **Theme Palette**, **Design Acceptance Rubric**), [ADR-0023](file:///D:/CitechMcp_project_/docs/adr/0023-operator-grade-hmi-geometry-honest-qa-and-procedural-skills.md), and [design-review.md](file:///C:/Users/DELL/.t3/userdata/providers/antigravity/7be9b928ae8cba283f02640839db79b9ad29c4740201527659e873129d9e1991/antigravity-acp/brain/89a3249a-01a0-4eea-a19e-b97f05b1431a/design-review.md).
- All existing safety invariants (**System Project** write block, **Studio Lockout**, **Runtime Lockout**, **Runtime Write Gate**, per-**Project** locks, **Snapshot Backups**, atomic rollback) remain unchanged.
