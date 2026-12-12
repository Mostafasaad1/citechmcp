# CitechMCP V3 Specification

**Status**: `ready-for-agent`

## Problem Statement

With V1 and V2 complete (49 tools), **CitechMCP** can engineer **Topology**, **Variable Tags**, **Equipment**, **Alarms**, **Trend Tags**, **Cicode Files**, and **Graphics Pages**, compile them cleanly, and verify live tags over CtAPI. However, real-world runs exposed five gaps that still block a zero-touch, production-quality SCADA workflow:

1. **Computer Setup is still manual**: Freshly created standalone **Projects** require a human to click through Citect's Computer Setup Wizard to populate `Citect.ini` before **Runtime** can serve them cleanly.
2. **Startup page is not wired**: Newly built **Graphics Pages** do not open automatically when **Runtime** launches because `[Page]Startup` is not configured in `param.dbf` (or is overridden by a stale machine-local `Citect.ini` entry).
3. **No guided Starter Style selection or incremental Include wiring**: Citect SCADA 2018 ships multiple UI architectures (**Starter Styles**) with distinct **Includes** (`Tab_Style_Include`, `SA_Include`, `Include`), but agents cannot dynamically discover installed styles to ask the user up front, pass a style/additive **Includes** to `create_project`, or add/remove individual **Includes** without replacing the whole list.
4. **No keyword-searchable Graphics Library & Template catalog**: `list_graphics_library` returns raw paginated filesystem/`SYMBOL.DBF` dumps, so agents struggle to quickly find real industrial **Symbols**, **Genies**, **Super Genies**, and **Templates** by keyword/kind/library across the full **Include** chain and tend to fall back to bare **Primitives** (rectangles and circles).
5. **No Project Parameter (`param.dbf`) CRUD**: Project-portable runtime parameters such as `[Page]Startup` cannot be inspected, bulk-upserted, or deleted through the guarded DBF pipeline.

## Solution

**CitechMCP V3** delivers the **Zero-Touch Real-SCADA Experience** on top of the existing 32-bit (`x86`) `.NET Framework 4.8` dual-engine server with 100% additive backwards compatibility across all 49 V1/V2 tools and a lean **6-new-tool surface** (55 tools total):

1. **Starter Styles & Incremental `include.dbf` Wiring (ADR-0019)**:
   - Add `list_starter_styles` to dynamically scan installed `.ctz` archives (peeking `INCLUDE.DBF` in memory via `ZipArchive`) and registered starter folders via `ICitectHostEnvironment`, grouping them into canonical styles (`situational_awareness`, `tab_style`, `classic`, `other`) with default **Includes** and sample **Templates**.
   - Extend `create_project` with optional `starter_style` (mutually exclusive with `starter_name`) and additive `includes` (appended after the starter's built-in **Includes**, deduplicated and order-preserved via the validated `INCLUDE.DBF` pipeline).
   - Extend existing `set_project_includes` with optional `mode: "replace" | "add" | "remove"` (default `"replace"`), reusing existing `inspect_project` for recursive transitive **Include** chain inspection.
2. **Project Parameters (`param.dbf`) & Startup Page (ADR-0018)**:
   - Add `list_parameters`, `bulk_upsert_parameters`, and `delete_parameters` on the standard guarded DBF pipeline (**Studio Lockout**, **Runtime Lockout**, **System Project** block, **Snapshot Backup**, atomic staging/swap, `VendorReIndexRunner`).
   - Set `[Page]Startup` via `bulk_upsert_parameters` during the Studio/Runtime-closed phase (emitting a non-blocking warning if the target page is not yet in `PAGES.DBF`) rather than adding a conflicting `param.dbf` write inside `create_graphics_page` (which runs while Graphics Builder/Studio is open).
3. **Automated Standalone Computer Setup (`Citect.ini`, ADR-0018)**:
   - Add `configure_computer_setup` (gated by Phase-0 Spike A) that validates a single-machine standalone **Topology** (1 **Cluster**, ≤1 **Computer**, no standby/secondary server roles, all **Server** records bound to that single **Computer** regardless of logical **Computer** name), enforces **Studio Lockout** and **Runtime Lockout**, respects `--user-root` / `CITECHMCP_USER_ROOT` INI isolation, supports `dry_run: true`, takes a **Snapshot Backup** of `Citect.ini`, surgically updates only the Spike-A-verified standalone keys plus `[CtEdit]RUN` (clearing a conflicting machine-local `[Page]Startup` only when `param.dbf` defines one), and returns a key-level diff.
4. **Searchable Symbol, Genie, Super Genie & Template Catalog (ADR-0019)**:
   - Add `search_graphics_library` (`project_name`, `query?`, `kind?` including `"template"`, `library?`, `limit?`, `include_preview?`) backed by an in-memory catalog cached per `(project_name, include_chain_fingerprint)` whose fastest enumeration source is proved in Phase-0 Spike B. Returns metadata-only by default (sub-second; `include_preview: true` opt-in and capped at small limits such as `<= 5`). Reuses existing `inspect_genie` for on-demand **Genie** substitution fields and existing `create_graphics_page` template validation.

## User Stories

### Starter Styles & Includes

1. As an automation engineer, I want to dynamically discover the Citect **Starter Styles** installed on my workstation (`list_starter_styles`), including each style's default **Starter Project**, default **Includes**, and sample **Templates**, so my AI agent can ask me which UI style (Situational Awareness, Tab Style, or Classic) to use before creating a **Project**.
2. As an AI agent, I want `create_project` to accept optional `starter_style` (mutually exclusive with `starter_name`) and additive `includes` while keeping existing V1/V2 calls 100% backwards-compatible, so newly created **Projects** inherit full built-in Cicode functions, alarm/trend views, and graphic libraries from the start.
3. As an AI agent, I want `set_project_includes` to support `mode: "replace" | "add" | "remove"` (default `"replace"`) alongside `inspect_project`, with registry existence checks, cycle/duplicate rejection, order preservation, **Snapshot Backup**, **Studio Lockout**, and **Runtime Lockout**, returning the full resolved transitive **Include** chain.

### Project Parameters & Startup Page

4. As an AI agent, I want to read (`list_parameters`, with `include_inherited` defaulting to `true`), bulk-upsert (`bulk_upsert_parameters`), and atomically batch-delete (`delete_parameters`, all-or-nothing on own-Project rows) **Project Parameters** in `param.dbf` through the standard guarded DBF pipeline so project-portable settings compile cleanly with the **Project**.
5. As an AI agent, I want to configure `[Page]Startup` via `bulk_upsert_parameters` during the Studio/Runtime-closed phase (getting a non-blocking warning if the target **Graphics Page** is not yet in `PAGES.DBF`) so **Runtime** automatically opens on the built **Graphics Page** without weakening **Studio Lockout**.

### Automated Standalone Computer Setup

6. As an automation engineer, I want an explicit `configure_computer_setup` tool (with optional `dry_run: true`) that configures `Citect.ini` for a validated single-machine standalone **Project** (derived directly from its **Topology** tables, regardless of logical **Computer** name) without manually clicking through the Computer Setup Wizard.
7. As an automation engineer, I want `configure_computer_setup` to enforce both **Studio Lockout** and **Runtime Lockout**, respect `--user-root` / `CITECHMCP_USER_ROOT` INI isolation, take an external **Snapshot Backup** of `Citect.ini`, surgically update only the Spike-A-verified standalone keys (preserving unrelated sections/comments and clearing stale machine-local `[Page]Startup` only when `param.dbf` defines one), return a key-level diff, and refuse multi-node or redundant topologies with `validation_failed`.

### Searchable Symbol, Genie & Template Discovery

8. As an AI agent, I want fast keyword/kind/library search across all **Symbols**, **Genies**, **Super Genies**, and **Templates** in a **Project**'s active **Include** chain (`search_graphics_library`, metadata-only by default, cached per `(project_name, include_chain_fingerprint)`, with optional capped `include_preview`), so I pick real **Templates** and place real industrial valves, pumps, tanks, and indicators instead of falling back to raw **Primitives**.

## Implementation Decisions

### Architecture & Module Boundaries

- **Additive V1/V2 Compatibility**: All 49 V1/V2 tools keep their exact names, input schemas, and response envelopes. V3 adds strictly additive tools and optional parameters (`starter_style` and `includes` on `create_project`; `mode` on `set_project_includes`).
- **Starter Style & Include Service (ADR-0019)**:
  - `list_starter_styles` scans installed starter `.ctz` archives (in-memory `ZipArchive` peek of `INCLUDE.DBF`) and registered starter folders via `ICitectHostEnvironment`, classifying into `situational_awareness`, `tab_style`, `classic`, and `other`, and gracefully omitting uninstalled styles.
  - `create_project` rejects passing both `starter_name` and `starter_style` (`validation_failed`), resolves `starter_style` to that style's default starter, and appends optional `includes` onto the starter's built-in `INCLUDE.DBF` through the validated guarded write path.
  - `set_project_includes` adds optional `mode: "replace" | "add" | "remove"` (default `"replace"`) preserving existing validation, **Studio Lockout**, **Runtime Lockout**, **Snapshot Backup**, and `VendorReIndexRunner`.
- **Project Parameter Service (`param.dbf`, ADR-0018)**:
  - `list_parameters` reads `PARAM.DBF` across the own **Project** and (when `include_inherited: true`, default) its recursive **Include** chain, returning source project metadata and pagination.
  - `bulk_upsert_parameters` uses case-insensitive identity `(SECTION, NAME)` (preserving caller casing, CP1252 width validation against `PARAM.DBF` header), guarded DBF staging/swap/reindex, and emits a non-blocking warning when `(Page, Startup)` references a page not currently present in `PAGES.DBF`.
  - `delete_parameters` performs all-or-nothing logical dBASE deletes (`*`) on own-Project `PARAM.DBF` rows (missing keys fail `not_found`, duplicate input keys fail `validation_failed`, ambiguous live duplicates fail `validation_failed`), matching V2's `delete_alarms`/`delete_trends` contract.
- **Standalone Computer Setup Service (`Citect.ini`, ADR-0018)**:
  - `configure_computer_setup(project_name, dry_run?)` reads `cluster.dbf`, `computer.dbf`, `ioserver.dbf`, `almserver.dbf`, `trendserver.dbf`, and `repserver.dbf`, verifying **1 Cluster, ≤1 Computer, no standby/secondary server roles, and all Server records bound to that single Computer** (`validation_failed` otherwise).
  - Enforces **Studio Lockout** and **Runtime Lockout**; resolves `Citect.ini` via the `--user-root` / `CITECHMCP_USER_ROOT`-isolated resolver (`CtApiRuntimeAdapter.ResolveDefaultIniPath`); handles UTF-8 BOM safely.
  - When `dry_run: true`, returns `{dry_run: true, ini_path, changes: [{section, key, before, after}]}` with zero disk writes/backups. Otherwise takes an external **Snapshot Backup** of `Citect.ini`, applies surgical section/key edits preserving all unrelated sections/comments, clears machine-local `[Page]Startup` only if `param.dbf` defines `[Page]Startup`, and returns `{dry_run: false, operation_id, backups, ini_path, changes}`.
- **Cached Graphics Library Search (ADR-0019)**:
  - `search_graphics_library(project_name, query?, kind?, library?, limit?, offset?, include_preview?)` queries an in-memory catalog cached per `(project_name, include_chain_fingerprint)` (`kind` values: `symbol`, `genie`, `super_genie`, `template`, or omitted for all).
  - Metadata-only by default (fast, zero eager COM probing of all Genies). When `include_preview: true`, caps `limit` (e.g. `<= 5`) to bound capture latency. Exact enumeration source for individual items inside `.ctl`/`.ctt`/`.ctm` is locked by Phase-0 Spike B.

### Implementation Sequencing (Phase-0 Spike Gates)

1. **Phase-0 Spike A — Computer Setup INI & Launch Verification**: Run Citect SCADA 2018 R2's real Computer Setup Wizard on a fresh standalone **Project** on the canonical machine, diff `Citect.ini` before and after, verify exact minimal INI keys (standalone server+client role, cluster, servers, local CtAPI `[CtApi]Remote=0`) and `param.dbf` `[Page]Startup` precedence over `Citect.ini`, AND explicitly test whether Wizard-generated `Citect.ini` enables non-UI `runtime_start` (`Citect32.exe -i` / documented CLI) or whether Runtime launch remains a Studio-Run step per ADR-0016 Lane C. Record verdicts in an ADR-0018 addendum before implementing `configure_computer_setup`.
2. **Phase-0 Spike B — Starter Style & Library Catalog Verification**: Inspect installed Citect 2018 R2 **Starter Projects** and **System Projects** (`Tab_Style_Include`, `SA_Include`, `Include`), verify in-memory `.ctz` `INCLUDE.DBF` peeking and transitive chain resolution, and benchmark offline vs. COM enumeration for individual **Symbols**, **Genies**, **Super Genies**, and **Templates**. Record verdicts in an ADR-0019 addendum before implementing `list_starter_styles` and `search_graphics_library`.

### New & Extended V3 Tool Surface (Lean Budget: 6 New Tools + Additive Flags, 55 Total)

- **Starter Styles & Includes**: `list_starter_styles`; additive `starter_style` + `includes` on `create_project`; additive `mode` (`replace` | `add` | `remove`) on `set_project_includes`.
- **Project Parameters**: `list_parameters`, `bulk_upsert_parameters`, `delete_parameters`.
- **Computer Setup**: `configure_computer_setup`.
- **Graphics Discovery**: `search_graphics_library` (covers `symbol`, `genie`, `super_genie`, and `template`).

## Testing Decisions

- **Offline Unit & Dispatch Tests**:
  - `list_starter_styles` dynamic `.ctz` + folder discovery (including missing style families), `create_project` `starter_name` vs. `starter_style` mutual exclusion + additive `includes`, and `set_project_includes` `replace`/`add`/`remove` modes with cycle/duplicate/registry/lockout checks.
  - `param.dbf` CRUD (`list_parameters` own vs. inherited, `bulk_upsert_parameters` case-insensitive `(SECTION, NAME)` identity + CP1252 width + `[Page]Startup` non-blocking warning, `delete_parameters` all-or-nothing batch rules, Studio/Runtime Lockout, Snapshot Backup, `VendorReIndexRunner`).
  - `configure_computer_setup` against fake host/INI seams: single-Cluster/single-Computer acceptance (including logical computer names), multi-node/redundancy rejection, `dry_run: true`, Studio + Runtime Lockout, `--user-root` INI isolation, UTF-8 BOM preservation, surgical diff preserving unrelated sections/comments, Snapshot Backup, and conditional `[Page]Startup` clearing.
  - `search_graphics_library` keyword/kind/library filtering, `kind: "template"`, pagination, cache invalidation on `INCLUDE.DBF` change, and `include_preview` limit cap.
- **V3 Done Gate — Live Acceptance Demo (`ValveDemoV3`)**:
  - On the canonical Citect SCADA 2018 R2 machine, execute in one workflow: `list_starter_styles` → `create_project` with a rich **Starter Style** → `search_graphics_library(kind: "template")` to choose a real **Template** → `search_graphics_library` to find real industrial valve/pump/indicator **Symbols** and **Genies** (zero raw rectangle/circle fallback) → `create_graphics_page` + place real **Symbols**/**Genies** → close Studio → `bulk_upsert_parameters` setting `[Page]Startup` → `pack_project` → `compile_project` (0 errors) → `configure_computer_setup` → launch **Runtime** (via `runtime_start` if Spike A unblocks non-UI start, or via single Studio Run click with zero Computer Setup Wizard clicks if ADR-0016 Lane C still holds) → `runtime_capture_screenshot` proving **Runtime** landed directly on the built **Graphics Page** with real industrial graphics.

## Out of Scope (Deferred to V4)

- **Equipment Type** XML templates and Citect Equipment Update engine automation.
- Operational & security tables (**Devices**, **Events**, **Labels**, **Users/Roles**).
- Live **Runtime** active alarm queries, historical trend sample queries, and gated alarm acknowledgment via CtAPI (`ctFindFirst`).
- `.ctz` archive backup/restore packaging and read-only cross-reference project auditing (`audit_project`).
- Authoring new custom **Genies**, **Super Genies**, or **Templates** in Graphics Builder.
- Multi-node / networked production **Computer Setup** automation.
- ActiveX / Process Analyst controls and time-stamped/hardware alarm tables.

## Further Notes

- Companion domain documentation lives in `GLOSSARY.md`, `docs/adr/0018-standalone-computer-setup-and-project-parameters.md`, and `docs/adr/0019-starter-styles-include-chain-and-cached-library-catalog.md`.
- ADR-0018 extends ADR-0012's **Computer Setup** stance for verified single-machine standalone topologies only and explicitly respects ADR-0016 Lane C until Phase-0 Spike A proves otherwise; all ADR-0012 **Runtime Write Gate**, **Studio Lockout**, and **Runtime Lockout** rules remain unchanged.
