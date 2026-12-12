# CitechMCP V2 Specification

**Status**: `ready-for-agent`

## Problem Statement

V1 automates Project Engineering and Graphics Builder authoring, but a complete Citect SCADA 2018 workflow still stops at compile time: Alarm and Trend configuration tables (`digalm.dbf`, `anaalm.dbf`, `advalm.dbf`, `category.DBF`, `trend.dbf`) and Cicode `.ci` source files can only be edited by clicking through Citect Studio; Graphics Page visuals are limited to the 200×110 COM thumbnail, with no page delete/copy/overwrite lifecycle; and verifying a compiled project against a live device requires a human to start Citect Runtime, watch tags update, and report back by eye. AI agents therefore cannot close the loop — edit → compile → run → verify — without unsafe manual workarounds around the very lockout and backup guarantees V1 established.

## Solution

CitechMCP V2 extends the existing x86 server additively (all 28 V1 tools unchanged) with three subsystems in sequence: **(1) DBF Alarms/Trends/Cicode** — grouped domain tools over the alarm/trend tables reusing the V1 guarded-write pipeline, plus file-level `.ci` CRUD validated by the existing compile/Errlog lane; **(2) Graphics full-resolution capture and page lifecycle** — `mode:"full"` PrintWindow client-area preview with thumbnail fallback, and COM-first page delete/copy/overwrite with Snapshot Backups; **(3) Runtime verification** — in-process 32-bit CtAPI tools, read-only by default behind the Runtime Write Gate, with a safe edit→compile→start→verify→stop loop. Each subsystem is gated by its Phase-0 spike (CtAPI behavior, COM lifecycle/capture members) before implementation, and DBF/Cicode writes are additionally blocked while Runtime is running (`runtime_lockout`).

## User Stories

### Alarms & Categories

1. As an AI agent, I want to list **Alarms** across a **Project** and its **Include** chain (all subtypes, source-annotated), so that I can discover existing alarm naming/category conventions before adding new ones.
2. As an automation engineer, I want one bulk-upsert tool for Digital, Analog, and Advanced **Alarms** (single record shape with a `type` discriminator, failed-all atomic batches), so that alarm configuration imports like Variable Tags with Snapshot Backups and index rebuilds.
3. As an AI agent, I want alarm identity to be the alarm point name (`TAG`, unique project-wide across subtypes; the display `NAME` is a separate field), so that patch upserts target exactly one record regardless of subtype.
4. As an automation engineer, I want alarm writes to validate **Cluster**, **Alarm Category**, and **Equipment** existence across the chain, and plain-identifier tag/expression rewrites to strict-check against live **Variable Tags** while expression-shaped values pass with non-blocking warnings, so that broken alarm references fail before compile.
5. As an AI agent, I want to list and upsert **Alarm Categories** (priority/display/logging/action behaviors) as shared reference data, so that alarms reference valid categories discovered from the chain.
6. As an automation engineer, I want logical alarm deletes (no dependents in the DBF domain; graphics references never block), so that obsolete alarms can be retired by an agent without breaking the used-category set.

### Trends

7. As an automation engineer, I want bulk-upserted **Trend Tags** (identity `NAME`, project-wide) with periodic sampling config imported atomically like tags, so that historian setup is scriptable.
8. As an AI agent, I want a trend `EXPR` that is a plain identifier to be strictly validated against live **Variable Tags**, while expression-shaped `EXPR`/`TRIG` values (e.g. `Valve_Temp * 1.8 + 32`) pass with non-blocking warnings, so Cicode expressions are never falsely rejected.
9. As an automation engineer, I want logical trend deletes with chain-wide listing and source annotation, so obsolete trends can be cleaned up by an agent safely.

### Cicode Files

10. As an automation engineer, I want to list **Cicode Files** across a **Project** and its **Include** chain (source-annotated), read any `.ci` file's content, and write whole files (create or `overwrite:true` replace) with Snapshot Backups and ANSI encoding (refusing, without `overwrite`, to clobber an existing file), so Cicode can be authored by agents like any other project file.
11. As an AI agent, I want Cicode syntax/semantic errors surfaced as structured **Compile Diagnostics** naming the `.ci` file and line (via `compile_project` + Errlog), so I can iterate on Cicode errors without a Studio session.
12. As an automation engineer, I want Cicode deletes to backup first and then remove the file (compile surfaces any now-missing function), so dead Cicode can be retired by an agent with a restore path.

### Safety: Lockout Expansion

13. As an automation engineer, I want configuration-table and **Cicode File** writes refused while Citect **Runtime** is running (distinct `runtime_lockout` error code), so a live plant process is never edited under an agent's feet; Graphics Builder alone still never blocks writes, and Studio Lockout behavior is unchanged.

### Graphics: Full-Resolution Capture & Page Lifecycle

14. As an AI agent, I want `preview_graphics_page(mode:"full")` to return a readable full-resolution capture of the Graphics Builder client area (PrintWindow) for dense HMI layouts, automatically falling back to the V1 200×110 thumbnail (with `capture_source` naming the lane) whenever the window is minimized, offscreen, or headless — while the default call (no `mode`) keeps exact V1 thumbnail behavior.
15. As an automation engineer, I want `delete_graphics_page` (same-**Project** scope) that removes the page through proven COM lanes where available (coordinated multi-file + `pages.dbf` fallback only where COM lacks a method), never touching shared `.ctf`/`.rdb` files, with Snapshot Backups of page files and `pages.dbf` first.
16. As an automation engineer, I want `copy_graphics_page` (same-**Project**) to duplicate a page under a new identity with the same backup/coordination guarantees, so screen variants can be created without Studio clicking.
17. As an AI agent, I want `create_graphics_page(overwrite:true)` to rebuild an existing page from a **Template** after backing up the old page files and `pages.dbf` row, so a template rework is one reversible call instead of manual delete/recreate.
18. As an AI agent, I want **Super Genie** placement only if the Phase-0 COM spike proves a viable placement lane (otherwise documented-out for V2), so no placement path is promised on speculation.

### Runtime Verification

19. As an automation engineer, I want `runtime_status` to report whether a Runtime is running, which **Project** it serves, and connection state, as data (never an error), so agents can reason about the current machine state before acting.
20. As an automation engineer, I want `runtime_start` to launch Runtime for a compiled **Project** only after a read-only `Citect.ini` preflight (never auto-synthesizing Computer Setup), mutating `[CtEdit]Run` only on explicit `switch_active_project:true` with a Snapshot Backup of `citect.ini` first, so the studio's active project is never silently switched.
21. As an automation engineer, I want `runtime_stop` to stop only a Runtime this server session started (refusing to terminate a user-launched Runtime), completing the safe edit→compile→start→verify→stop loop.
22. As an AI agent, I want `runtime_read_tags` with explicit tag names returning per-tag values with partial-result errors (one bad name never fails the whole read), so live verification against a simulator/PLC is scriptable with exact evidence.
23. As an automation engineer, I want `runtime_write_tag` (single tag per call) and `runtime_call_cicode` (single verbatim expression) to **fail closed** unless the server was launched with `--allow-runtime-writes`, so an AI agent on a shared workstation can never toggle live equipment or invoke arbitrary Cicode by default.
24. As an AI agent, I want `runtime_capture_screenshot` of the live Runtime window (full-window capture, PrintWindow) to visually verify dynamic behavior (e.g. visibility bindings toggling with a cycling PLC simulator), with `validation_failed`/`runtime_not_running` when no Runtime is up.
25. As an automation engineer, I want every Runtime tool except `runtime_status`/`runtime_start` to fail with `validation_failed` + `reason=runtime_not_running` when disconnected, so not-running is a precise, diagnosable state rather than a hang.

### Compatibility & Sequencing

26. As an automation engineer, I want all 28 V1 tools and schemas byte-compatible (V2 strictly additive: new tools and optional fields only), so existing clients, prompts, and demo drivers keep working unchanged.
27. As an AI agent, I want each subsystem gated by its evidence spike (CtAPI behavior before Runtime tools; COM lifecycle/capture members before Graphics lifecycle; DBF field/identity research frozen from fixtures before alarm/trend writes), so no tool is built on invented vendor semantics.

## Implementation Decisions

### Architecture & Module Boundaries

- **Build order (grilled decision)**: (1) DBF Alarms/Trends/Cicode, (2) Graphics full-res/lifecycle, (3) Runtime. Each subsystem's Phase-0 spike gates its implementation start; no subsystem is implemented on speculated vendor behavior.
- **Unified x86 server extensions (ADR 0001–0011 stand)**: all V2 work lands in the existing dual-engine server — DBF engine for alarm/trend tables and `.ci` file store in Core (file IO behind the same Snapshot Backup/lock/lockout pipeline as V1 writes, plus post-write vendor ReIndex per ADR 0011), Graphics Builder COM bridge for capture/lifecycle lanes, and a new CtAPI runtime adapter in the Server project (Core stays process/COM-free; the adapter sits behind a runtime seam analogous to `IGraphicsBuilderBridge`).
- **Core Modules**:
  - **Alarm & Trend Service**: grouped domain tools over `digalm.dbf`/`anaalm.dbf`/`advalm.dbf`/`category.DBF`/`trend.dbf` (ADR 0013 as amended): unified alarm record with `type` discriminator (digital `var_a/var_b`, analog `var` + thresholds, advanced `expr`), identity `TAG` project-wide for alarms and `NAME` for trends (frozen from installed-fixture scans), `list_alarm_categories` + `upsert_alarm_categories` (no category delete in V2), leaf logical deletes for alarms/trends, chain-wide reference validation (cluster/category/equipment/tag existence as applicable), plain-identifier-strict vs expression-free reference checks for source/expression fields.
  - **Cicode File Service**: `list_cicode_files` (own + chain, source-annotated), `read_cicode_file` (own-first resolution), `write_cicode_file` (whole-file create/replace, `overwrite:false` default guard, ANSI, Snapshot Backup before replace, atomic swap), `delete_cicode_file` (backup, then remove). `.ci` only; no in-process Cicode parser — `compile_project` + Errlog diagnostics (with `.ci` filename/line surfacing) are the validator.
  - **Graphics Capture & Lifecycle extensions**: `preview_graphics_page(mode)` with `full` = PrintWindow client-area capture of the Builder window falling back to the V1 COM thumbnail lane (ADR 0014); `delete_graphics_page`/`copy_graphics_page` (same-Project) and `overwrite:true` on create via COM-first lanes proven in the Phase-0 spike, coordinated multi-file + `pages.dbf` + index-rebuild fallbacks only where COM lacks a method, page-owned files only (shared `.ctf`/`.rdb` never touched), Snapshot Backups of page files + `pages.dbf` before every mutation. Super Genie placement only if the spike proves a lane.
  - **Runtime Adapter (Server)**: in-process 32-bit `ctapi.dll` P/Invoke from the x86 server (ADR 0012): connection/status, tag reads, gated single-tag writes, gated `ctCicode` execution, PrintWindow Runtime screenshot, and start/stop lifecycle with the ini rules below. Read-only by default; `--allow-runtime-writes` startup flag is the Runtime Write Gate for `runtime_write_tag` and `runtime_call_cicode` only.

### Key API & Behavioral Contracts

- **Additive-only compatibility**: every V1 tool, schema, error code (plus the one additive `runtime_lockout`), and envelope shape is unchanged; V2 fields/parameters are optional with V1-identical defaults (`preview` mode defaults to thumbnail).
- **Lockout expansion**: configuration-table and Cicode File writes (and native pack) are refused with `runtime_lockout` while Runtime runs, exactly as `studio_lockout` refuses while Studio runs; Graphics Builder alone never blocks writes; `compile_project` remains allowed alongside Runtime/Studio per V1 rules for its pack phase only.
- **Runtime lifecycle ownership**: `runtime_start` preflight is read-only (never synthesizes Computer Setup); `[CtEdit]Run` is mutated only on explicit `switch_active_project:true`, always ini-backup-first. `runtime_stop` stops only a Runtime this server session started. Disconnected read/write/call/screenshot calls fail `validation_failed` with `reason=runtime_not_running` (`runtime_status` reports data instead).
- **Read-only Runtime surface**: `runtime_read_tags` takes explicit tag names and returns per-tag partial results (per-tag errors never fail the whole call); `runtime_write_tag` is single-tag per call; `runtime_call_cicode` is one verbatim expression string.

## Testing Decisions

- **What Makes a Good Test**: unchanged from V1 — external behavior through the MCP tool-dispatch boundary (inputs, structured outputs, error codes, persisted `.dbf` bytes/`.ci` files, `.ndx` rebuilds, backups), never internal helpers.
- **Testing Seams**: the two V1 edge seams (`ICitectHostEnvironment`, `IGraphicsBuilderBridge`) plus one new analogous seam for the CtAPI runtime adapter (fakeable for offline tests: connect/read/write/call/screenshot/start-stop outcomes incl. not-running and gate-closed paths). All DBF/Cicode business logic runs for real against temp fixture projects.
- **Modules Under Test**:
  - Offline xUnit suites per subsystem against temp fixtures captured from the installed 2018 R2 projects: alarm subtype identity/validation matrices (duplicate TAG, missing category/cluster/equipment, plain-vs-expression sources), trend EXPR/TRIG rule cases, Cicode CRUD guards (exists/overwrite, traversal names, chain read resolution, backup-before-write), graphics lifecycle/capture decisions (mode fallback logic, ownership file sets, overwrite backup/restore), and runtime gate behavior (fail-closed writes/calls without the flag, per-tag partial reads, not-running shapes, start/stop ownership refusals).
  - Phase-0 spike harnesses (throwaway, not shipped): CtAPI connect/read/write/`ctCicode`/shutdown against a live compiled project; Graphics COM lifecycle members + PrintWindow capture reliability + Super Genie placement viability. Spike verdicts land as ADR addenda before the gated implementation proceeds.
  - Opt-in `LiveCitect` suite extensions on the canonical machine: alarm/trend/Cicode edits → compile (structured .ci diagnostics) → graphics lifecycle + full-res preview → runtime start → simulator-polled tag verification (values + screenshot) → gated write/cicode only when the run is explicitly launched with the gate open → stop → edit again.
- **Prior Art**: V1's xUnit fixture pattern (scrubbed real `.dbf` captures in temp dirs, fake seams, subprocess stdio smoke, `LiveCitect` trait category) extended unchanged; V1's live-lane lessons (name-based Builder selection, PROJECT.CIT internal names, index freshness) are prerequisites, not rediscovered.

## Out of Scope

- Any breaking change to V1 tools/schemas/error codes (additive-only is a hard constraint).
- Cross-Project page copy, page rename, and template authoring (V3 candidates).
- Alarm category deletion, alarm/trend references from Graphics beyond non-blocking warnings, and Equipment Type XML/Update engine automation (still V3).
- Function-level Cicode patching or a homegrown Cicode parser/AST (validation is `CtCmp32` via compile only); `.ctl` Cicode libraries as editable files.
- Runtime-side configuration editing (tag creation/deletion, Computer Setup synthesis, multi-server topology changes) — Runtime tools inspect and actuate only.
- Running ungated live writes by default in any form (per-call confirmations beyond the startup Runtime Write Gate are out of scope).
- Cropped-to-canvas preview capture (full mode is whole client-area PrintWindow), and any Studio/Builder process killing by the server.

## Further Notes

- Companion domain documentation: `GLOSSARY.md` (V2 revision incl. Runtime/Alarm/Trend/Cicode terms) and `docs/adr/0012`–`0014` alongside ADR 0001–0011; V1 contract in `docs/specs/0001-citechmcp-v1.md` remains in force where V2 is additive.
- Sequencing is a grilled decision, not a suggestion: DBF Alarms/Trends/Cicode first (lowest risk, pipeline reuse), then Graphics, then Runtime (spike-gated). Implementation starts only on separate orchestrator approval after this spec lands.
- Known evidence constraints carried into V2: Builder project resolution is name-based against the Builder-visible registry (ADR 0009); template enumeration via `LibraryFirstObject` Type=3 returns empty on 2018 R2 (explicit template names or the `.ctt` disk fallback are the working routes); indexes deleted by Core writes are rebuilt by vendor `ReIndex.exe` at pack/write time (ADR 0011) — V2 writers inherit that freshness guarantee.
