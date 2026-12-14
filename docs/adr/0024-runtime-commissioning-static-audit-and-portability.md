# Runtime Commissioning, Static Cross-Reference Audit, PLC I/O Import & Project Portability (V4.0)

CitechMCP V4.0 expands beyond project authoring and HMI graphics into full SCADA commissioning, static engineering verification, bulk PLC I/O ingestion, and portable project archiving—adding **9 new MCP tools** (55 → 64) across two complementary pillars while preserving all existing safety invariants (**System Project** protection, **Studio Lockout**, **Runtime Lockout**, per-**Project** write locks, **Snapshot Backups**, **Runtime Write Gate**, and the frozen `ToolErrorCode` vocabulary).

## Decisions

### 1. Live Runtime Alarms, Historical Trends & Declarative FAT (4 tools)

- **Mandatory Phase-0 CtAPI Alarms & Trends Spike first:** Before implementing production CtAPI bindings for live alarms and historical trends, a read-only/single-action Phase-0 spike against a live compiled **Project** on Citect SCADA 2018 R2 MUST lock verbatim:
  - `ctFindFirst` / `ctFindNext` / `ctGetProperty` / `ctFindClose` table names, filter grammar, and property names for live **Alarms** (`"Alarm"`) and historical **Trend Tags** (`"TrnQuery"` or vendor-documented equivalent),
  - Exact `ctCicode` signatures, privilege/session requirements, and return codes for alarm actions (`AlarmAck`, `AlarmDisable`, `AlarmEnable`),
  - End-of-table / empty-result / invalid-filter Citect status codes (building on ADR-0016's `347` / `424` mappings).
  - Spike verdicts will be appended to this ADR before any Runtime production code is written.
- **Strict ADR-0012 Runtime Write Gate alignment:**
  - `runtime_list_alarms` and `runtime_query_trends` are strictly read-only and work without `--allow-runtime-writes`.
  - `runtime_alarm_action` and any `runtime_run_fat` suite containing mutating steps (`write_tag`, `alarm_action`, `call_cicode`) MUST fail closed **before step 0 executes** with `validation_failed` (`reason: "runtime_writes_disabled"`) unless `--allow-runtime-writes` is enabled.
  - Pure read-only **FAT Suites** (only `assert_tags`, `assert_alarms`, `assert_trends`, `wait`) run cleanly even without `--allow-runtime-writes`.
- **Stateless declarative `runtime_run_fat` with automatic tag restoration:**
  - Single-call stateless execution over ordered steps (`write_tag`, `wait`, `assert_tags`, `assert_alarms`, `alarm_action`, `assert_trends`, `call_cicode`), reusing the existing `INativeCtApi` / `MtaWorkerQueue` per-call seam (ADR-0016/0017).
  - `auto_restore: true` by default: before the first write to each distinct **Variable Tag**, read and snapshot its original value; in a `finally` block (even on assertion failure or step error), attempt best-effort restoration in reverse order and emit a structured `restored_tags[]` audit table.
- **Out-of-Project FAT report persistence:**
  - Optional `save_report` (`json`, `markdown`, or `both`) writes under CitechMCP's backup/reports root (`<BackupRoot>/fat-reports/<project>/<timestamp>_<suite>.{json,md}`) or a caller-provided `output_dir`, explicitly refusing any target inside a registered `<UserRoot>\<Project>` directory so reports write cleanly while **Runtime** is running without touching the **Project** directory or weakening **Runtime Lockout**.

### 2. Static Cross-Reference Audit, Canonical PLC I/O Import & `.ctz` Portability (5 tools)

- **Offline-first Cross-Reference & Static Project Audit (`find_tag_references`, `audit_project`):**
  - Default mode inspects DBF tables (`VARIABLE`, `DIGALM`, `ANAALM`, `ADVALM`, `TREND`, `ALMCAT`, `EQUIP`, `UNITS`, `CLUSTER`, `PARAM`, `PAGES`, `INCLUDE`, `MASTER`) and all `.ci` **Cicode Files** via a token-aware Cicode scanner (ignoring `//`, `/* */`, and `!` comments plus string literals) with zero COM calls—working safely even while Studio or **Runtime** is open.
  - Optional `include_graphics_pages: true` adds read-only **Graphics Page** expression/animation/Genie-substitution scanning via the existing `IGraphicsBuilderBridge` seam (gated by Studio availability/bridge rules).
  - `audit_project` checks duplicate `(Cluster, IO Device, Address)` assignments, dangling tag references in Alarms/Trends/Cicode/Pages, orphan/unused **Variable Tags**, broken Cluster/IO Device/Alarm Category/Equipment links, missing `[Page]Startup` pages, and broken/circular **Include** chains.
- **Strict all-or-nothing Canonical I/O Map ingestion (`import_io_list`):**
  - Accepts inline JSON rows, inline CSV text, or a CSV/JSON file path describing **Variable Tags** plus optional declarative **Alarm** and **Trend Tag** generation.
  - Pre-validates 100% of rows (IO Device/Cluster/Category existence, Citect data type, address presence, intra-batch duplicate tag names or `(unit, addr)` collisions) before writing a single byte (ADR-0004).
  - Supports `dry_run: true` (read-only preview working even while Studio/Runtime is open) and `conflict_policy: "upsert" | "skip" | "fail"` (default `"upsert"`).
  - Live writes honor **System Project** block, **Studio Lockout**, **Runtime Lockout**, per-**Project** write lock, a single multi-table **Snapshot Backup**, atomic staged swaps, and `.NDX` index invalidation (ADR-0003).
- **Portable `.ctz` Archive Export & Brand-New-Only Import (`export_project_archive`, `import_project_archive`):**
  - `export_project_archive` packages a registered **Project** into a `.ctz` ZIP archive via temp-file + atomic move, excluding compiled/transient artifacts (`.RDB`, `.NDX`, `.bak`, `.tmp`, `errlog.dbf`) by default (`include_compiled: true` opt-in), refusing to overwrite an existing `.ctz` unless `overwrite: true`.
  - `import_project_archive` ALWAYS imports into a **brand-new Project name only** (refuses any existing registered **Project**, existing destination directory, or **System Project** name—never overwrites existing projects), enforces strict zip-slip / path-traversal / size limits, cleans up temp staging on any failure, invalidates stale `.NDX` files, registers in `MASTER.DBF` with a **Snapshot Backup**, and emits **non-blocking warnings** for any **Includes** in `INCLUDE.DBF` that are not registered locally.

## Considered Options

- **Stateful multi-call FAT session (`start_fat` / `step_fat` / `end_fat`):** Rejected because orphaned sessions could leave modified plant/simulator tags unrestored if an agent disconnects mid-test.
- **Saving FAT reports inside `<Project>\reports\`:** Rejected because it would require punching a hole in **Runtime Lockout** while **Runtime** is active and would pollute the Citect **Project** directory.
- **Allowing `import_project_archive(overwrite: true)` over existing Projects:** Rejected to eliminate accidental destructive overwrites of active engineering projects; engineers can import under a new name or restore from **Snapshot Backups**.
- **Best-effort partial writes in `import_io_list`:** Rejected because partial tag/alarm/trend imports violate ADR-0004 strict DBF validation and leave half-provisioned projects on typoed CSV sheets.

## Consequences

- CitechMCP grows from 55 to **64** tools while keeping `ToolErrorCode` frozen and all existing 55 tools 100% backward-compatible.
- All Runtime commissioning features stay strictly behind the Phase-0 CtAPI Spike and ADR-0012's **Runtime Write Gate**.
- Static auditing and `import_io_list(dry_run: true)` give agents fast, zero-COM engineering feedback even while Studio or **Runtime** is running.
- Agents and engineers gain portable `.ctz` round-trips and end-to-end automated commissioning proofs (live alarms + archived trend readback + auto-restored FAT suites).
