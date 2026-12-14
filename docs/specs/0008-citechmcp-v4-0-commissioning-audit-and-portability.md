# CitechMCP V4.0 Specification — Runtime Commissioning, Static Cross-Reference Audit, PLC I/O Import & Project Portability

**Status**: `ready-for-agent`

## Problem Statement

With V1–V3.4 complete (**55 MCP tools**, full DBF authoring, Cicode files, animations, operator-grade HMI graphics, Computer Setup, compile/pack, and basic CtAPI Runtime tag/Cicode/screenshot access), **CitechMCP** can build and visually verify Citect SCADA 2018 projects—but still lacks the core **commissioning, static engineering verification, bulk I/O onboarding, and project portability** workflows required on real industrial projects:

1. **Runtime verification is blind to live Alarms and historical Trend archives**:
   - Today's Runtime tools can read/write individual **Variable Tags**, execute raw `ctCicode`, and capture screenshots—but cannot enumerate active/unacknowledged/disabled **Alarms** over CtAPI, execute structured operator alarm actions (`ack`/`disable`/`enable`) with readback, or query archived **Trend Tag** samples directly from Runtime to mathematically verify historical logging.
   - Commissioning teams and AI agents have no safe, repeatable **FAT Suite** runner that drives tag/PLC test steps, asserts tag/alarm/trend transitions, automatically restores every modified tag on exit or failure, and exports auditable JSON/Markdown commissioning reports without touching the running **Project** directory.
2. **No pre-compile static Cross-Reference Audit across DBF tables, Cicode Files, and Graphics Pages**:
   - Engineers and agents cannot trace every Alarm, Trend, Equipment item, `.ci` **Cicode File**, or **Graphics Page** referencing a given **Variable Tag** (`find_tag_references`), nor run a fast offline integrity scan (`audit_project`) to catch duplicate `(Cluster, IO Device, Address)` assignments, dangling tag references, orphan/unused tags, broken Cluster/IO Device/Alarm Category/Equipment links, missing `[Page]Startup` targets, or missing/circular **Includes** before invoking the compiler.
3. **No bulk PLC I/O list ingestion**:
   - Commissioning from a PLC register map or I/O schedule currently requires manually splitting rows across separate `bulk_upsert_variable_tags`, `bulk_upsert_alarms`, and `bulk_upsert_trends` calls with no `dry_run` diff preview, no intra-sheet duplicate-address validation, and no unified multi-table **Snapshot Backup**.
4. **No portable `.ctz` Project Archive export or brand-new import**:
   - Moving a **Project** between workstations, archiving clean source deliverables (without `.RDB`/`.NDX`/transient binaries), or restoring an external `.ctz` into a brand-new registered **Project** with zip-slip protection and missing-**Include** diagnostics is not yet supported via MCP.

## Solution

**CitechMCP V4.0** delivers both pillars together as **9 new MCP tools** (growing from 55 → **64** tools while preserving 100% backwards compatibility on all existing 55 tools and keeping the `ToolErrorCode` vocabulary frozen, ADR-0024):

### Pillar A — Live Runtime Commissioning (4 tools, gated by Phase-0 CtAPI Spike)

1. **Phase-0 CtAPI Alarms & Trends Spike**:
   - Empirically verify against a live compiled **Project** on Citect SCADA 2018 R2 (recorded verbatim as an addendum to ADR-0024 before production Runtime code is written):
     - `ctFindFirst` / `ctFindNext` / `ctGetProperty` / `ctFindClose` table names, filter syntax, and exact property keys for live **Alarms** (`"Alarm"`) and historical **Trend Tags** (`"TrnQuery"` or vendor-documented table/function),
     - Exact `ctCicode` signatures, privilege/session requirements, and return semantics for alarm actions (`AlarmAck`, `AlarmDisable`, `AlarmEnable`),
     - Empty-table, end-of-table (`347`), unknown-tag (`424`), and invalid-filter status codes.
2. **`runtime_list_alarms`** *(read-only, available without `--allow-runtime-writes`)*:
   - Enumerates live **Alarms** over CtAPI on the existing `MtaWorkerQueue` per-call seam (ADR-0016/0017).
   - Supports optional filters: `cluster`, `category`, `state` (`all`, `active`, `unacknowledged`, `disabled`, `on`, `off`), `tag` / `name_pattern`, and `limit` (default `200`, max `1000`).
   - Returns structured alarm rows (exact fields locked by Phase-0 Spike) plus summary counts (`total`, `active`, `unacknowledged`, `disabled`).
3. **`runtime_alarm_action`** *(gated by **Runtime Write Gate** `--allow-runtime-writes`)*:
   - Executes operator alarm lifecycle actions (`ack`, `disable`, `enable`, `ack_category`, `ack_all`) via spike-proven `ctCicode`, failing closed with `validation_failed` (`reason: "runtime_writes_disabled"`) when writes are disabled.
   - Accepts target (`alarm_name` or `tag` or `category` or `all: true`), optional `cluster`, and optional `comment`, returning the Cicode execution result plus post-action alarm readback where targeted.
4. **`runtime_query_trends`** *(read-only, available without `--allow-runtime-writes`)*:
   - Queries archived historical samples for a **Trend Tag** over CtAPI (`start_time`/`end_time` ISO-8601 UTC or relative `duration_seconds`, optional `sample_period_seconds`, `max_samples` default `200` / max `2000`, optional `cluster`).
   - Returns time-series samples (`timestamp`, `value`, plus quality/raw metadata as returned by CtAPI) and deterministic statistics (`count`, `valid_count`, `min`, `max`, `avg`, `first_value`, `last_value`, `changed`).
5. **`runtime_run_fat`** *(stateless single-call declarative **FAT Suite** runner)*:
   - Executes an ordered list of declarative steps (`write_tag`, `wait`, `assert_tags`, `assert_alarms`, `alarm_action`, `assert_trends`, `call_cicode`) with bounded per-step polling (`timeout_ms`, `poll_interval_ms`) and strict input validation up front.
   - **Pre-flight Runtime Write Gate check**: if any step is mutating (`write_tag`, `alarm_action`, `call_cicode`) and `--allow-runtime-writes` is disabled, fails closed **before step 0 executes** (`validation_failed`, `reason: "runtime_writes_disabled"`). Pure read-only suites run anytime.
   - **Automatic tag restoration (`auto_restore: true` default)**: snapshots the original `ctTagRead` value of each distinct **Variable Tag** before its first write, restores all modified tags in reverse order inside `finally` (even on assertion failure or error), and emits `restored_tags[]` (`tag`, `original_value`, `restored_ok`, `error?`).
   - **Optional out-of-Project report saving (`save_report`)**: writes structured JSON and/or Markdown **FAT Suite** reports under `<BackupRoot>/fat-reports/<project_or_default>/<timestamp>_<suite>.{json,md}` or an explicit caller `output_dir`—strictly refusing any destination inside `<UserRoot>\<RegisteredProject>` so reports write cleanly while **Runtime** is active without weakening **Runtime Lockout**.

### Pillar B — Offline Static Audit, Canonical PLC I/O Import & `.ctz` Portability (5 tools)

6. **`find_tag_references`** *(read-only, offline by default)*:
   - Traces all references to one or more **Variable Tags** (exact list or wildcard pattern) across `VARIABLE.DBF`, `DIGALM.DBF`, `ANAALM.DBF`, `ADVALM.DBF`, `TREND.DBF`, `EQUIP.DBF`, and all `.ci` **Cicode Files** (via a token-aware scanner ignoring `//`, `/* */`, `!` comments and string literals, returning file/line/column/snippet), optionally traversing the **Include** chain (`include_chain: true`) and optionally inspecting **Graphics Pages** (`include_graphics_pages: true`, read-only via `IGraphicsBuilderBridge`).
7. **`audit_project`** *(read-only, offline by default)*:
   - Runs a deterministic pre-compile **Cross-Reference Audit** across DBF tables, `.ci` **Cicode Files**, and optionally **Graphics Pages** (`include_graphics_pages: true`), checking:
     - `duplicate_io_address`: duplicate `(Cluster, IO Device, Address)` assignments across **Variable Tags**,
     - `dangling_tag_reference`: tag names referenced in Alarms, Trends, Cicode (excluding Cicode keywords, built-ins, and local variables/functions), or Graphics Pages that do not exist in `VARIABLE.DBF` (or the **Include** chain),
     - `orphan_variable_tag`: **Variable Tags** never referenced by any Alarm, Trend, Cicode file, or (when enabled) Graphics Page,
     - `broken_topology_link`: tags/alarms/trends referencing a missing **Cluster**, **IO Device**, **Alarm Category**, or **Equipment** parent,
     - `startup_page_missing`: `[Page]Startup` / `[MultiMonitors]StartupPageScreen1` referencing a page absent from `PAGES.DBF`,
     - `broken_include_chain`: missing or circular **Includes** in `INCLUDE.DBF` / `MASTER.DBF`.
   - Returns structured findings grouped by `severity` (`error`, `warning`, `info`), `rule_id`, `location`, `symbol`, `message`, `remediation`, and summary counts.
8. **`import_io_list`** *(strict all-or-nothing **Canonical I/O Map** ingestion)*:
   - Accepts inline `rows[]` (JSON), inline `csv_content`, or `file_path` (`.csv`/`.json`) describing **Variable Tags** plus optional declarative **Alarm** (`digital`/`analog` thresholds, category, desc) and **Trend Tag** (`trend_name`, `sample_period`, `history_period`, `type`) generation.
   - Pre-validates 100% of rows before writing a single byte (IO Device/Cluster/Alarm Category existence, Citect type, address presence, intra-batch duplicate names or duplicate `(unit, addr)` collisions).
   - Supports `dry_run: true` (read-only diff preview working even while Studio/Runtime are open) and `conflict_policy: "upsert" | "skip" | "fail"` (default `"upsert"`).
   - Live writes enforce **System Project** block, **Studio Lockout**, **Runtime Lockout**, per-**Project** write lock, a single multi-table **Snapshot Backup**, atomic staged swaps, and `.NDX` invalidation (ADR-0003/0004).
9. **`export_project_archive`** *(read-only on source Project)*:
   - Exports a registered **Project** into a portable `.ctz` ZIP archive via temp-file + atomic rename.
   - Excludes compiled/transient artifacts (`.RDB`, `.NDX`, `.bak`, `.tmp`, `errlog.dbf`) by default (`include_compiled: true` opt-in); refuses overwriting an existing archive unless `overwrite: true`; returns output path, file count, excluded count, size bytes, SHA-256 hash, and `INCLUDE.DBF` summary.
10. **`import_project_archive`** *(brand-new Project name ONLY)*:
    - Restores a `.ctz` archive into a **brand-new registered Project** only (strictly refuses any existing registered **Project**, existing destination folder, or **System Project** name—never overwrites).
    - Enforces **Studio Lockout**, **Runtime Lockout**, `MASTER.DBF` write lock, zip-slip / absolute-path / entry-count / total-size guards, temp-staging cleanup on any failure, stale `.NDX` cleanup, `MASTER.DBF` **Snapshot Backup** + registration, and **non-blocking warnings** for any **Includes** in `INCLUDE.DBF` missing on the local host.

## User Stories

### Live Runtime Commissioning
1. As a commissioning engineer, I want `runtime_list_alarms` to list active, unacknowledged, and disabled **Alarms** from live **Runtime** without enabling writes so I can verify plant alarm state safely.
2. As an AI agent testing alarm workflows with `--allow-runtime-writes`, I want `runtime_alarm_action` to acknowledge, disable, or enable **Alarms** and immediately confirm the post-action state.
3. As a commissioning engineer, I want `runtime_query_trends` to read archived historical **Trend Tag** samples and summary statistics directly from **Runtime** so I can prove historian logging mathematically without relying on screenshots.
4. As a commissioning engineer, I want `runtime_run_fat` to execute a declarative **FAT Suite** (drive tags → assert tags/alarms/trends → ack alarms), automatically restore every modified tag in `finally`, and optionally save JSON/Markdown FAT reports outside the **Project** folder while **Runtime** stays running.

### Static Audit, PLC I/O Import & Portability
5. As an engineer refactoring tags, I want `find_tag_references` to show every DBF table, `.ci` **Cicode File** line, and (optionally) **Graphics Page** AN referencing a **Variable Tag**.
6. As an engineer preparing to compile, I want `audit_project` to catch duplicate PLC addresses, dangling tag references, orphan tags, broken alarm categories/clusters/IO Devices, missing startup pages, and broken **Includes** offline in milliseconds.
7. As an engineer onboarding a new PLC, I want `import_io_list` to preview (`dry_run: true`) and atomically import a CSV/JSON **Canonical I/O Map** into Variable Tags, Alarms, and Trend Tags with configurable `conflict_policy` (`upsert`/`skip`/`fail`) and zero partial writes on validation errors.
8. As an engineer sharing or archiving a project, I want `export_project_archive` and `import_project_archive` to cleanly package and restore `.ctz` **Project Archives** into brand-new **Projects** with zip-slip protection and non-blocking missing-**Include** warnings.

## Implementation Decisions

- **Tool Count Growth (55 → 64) with Zero Breaking Changes**: All 9 new tools register cleanly in `ProductionComposition` (`ProtocolStdioTests` / composition tests updated from 55 → 64); `ToolErrorCode` stays frozen.
- **Reuse Existing Seams**:
  - `INativeCtApi` / `CtApiRuntimeAdapter` extended with `CtFindFirst`, `CtFindNext`, `CtGetProperty`, `CtFindClose` on the existing dedicated `MtaWorkerQueue` (ADR-0016/0017). Core stays 100% `ctapi.dll`-free behind `IRuntimeBridge`.
  - `AuditService` & `IoListImportService` live in `CitechMcp.Core` using existing `DbfTableFile`, `ProjectEngineeringService`, `CicodeService`, `SnapshotBackup`, and optional `IGraphicsBuilderBridge`.
  - `ProjectArchiveService` lives in `CitechMcp.Core` using `System.IO.Compression.ZipArchive`, `ICitectHostEnvironment`, `MASTER.DBF` locking, and `SnapshotBackup`.
- **Mandatory Phase-0 CtAPI Spike Before Runtime Production Code**: Ticket 1 locks live CtAPI alarm/trend/ack contracts in ADR-0024 verbatim; no speculative property names or Cicode signatures are guessed.
- **Guide & Skill Updates**: Update `docs/agents/guides/scada-bootstrap.md` and `docs/agents/guides/instrumentation-trends-alarms.md` (and corresponding `skills/citech-*/SKILL.md`) to document the new commissioning, audit, I/O import, and `.ctz` archive workflows while passing all semantic consistency tests.

## Testing Decisions

1. **Offline Unit & Fake-Seam Tests (Zero Citect Required)**:
   - **CtAPI Alarms, Trends & FAT (`RuntimeCommissioningTests`)**: Fake `INativeCtApi` + fake `IRuntimeBridge` testing alarm filtering/counts, `runtime_alarm_action` write-gate refusal + execution + readback, trend sample parsing + statistics, `runtime_run_fat` pre-flight write-gate refusal before step 0, pure read-only suite without write gate, polling assertions, reverse-order `finally` auto-restore on BOTH pass and failure, and JSON/Markdown report writing (plus refusal when `output_dir` targets a registered **Project** directory).
   - **Cross-Reference & Audit (`ProjectAuditTests`)**: Duplicate `(Cluster, IO Device, Address)`, dangling tags in Alarms/Trends/Cicode (verifying comments `//`, `/* */`, `!` and string literals never false-trigger), orphan tags, broken Alarm Category/Cluster/IO Device/Equipment links, missing `[Page]Startup`, missing/circular **Includes**, and optional fake `IGraphicsBuilderBridge` page-reference scanning.
   - **Canonical I/O Import (`IoListImportTests`)**: JSON inline, CSV inline, CSV/JSON file, `dry_run: true` (zero writes + allowed while Studio/Runtime running), `conflict_policy` (`upsert`/`skip`/`fail`), all-or-nothing rollback/refusal on bad row (zero DBF mutation), auto-generated Alarms + Trend Tags, multi-table **Snapshot Backup**, and `.NDX` invalidation.
   - **`.ctz` Export & Import (`ProjectArchiveTests`)**: Clean export excluding `.RDB`/`.NDX`/`.bak`, `include_compiled: true`, `overwrite: false` refusal, atomic temp-file swap, brand-new import + `MASTER.DBF` registration, refusal on existing **Project** / existing folder / **System Project**, zip-slip (`../`) / absolute-path / oversized-archive rejection with zero leftover files, stale `.NDX` cleanup, and non-blocking missing-**Include** warnings.
   - **Protocol & Composition (`ProtocolStdioTests`, `ProductionCompositionTests`)**: Assert exact **64** MCP tools, schemas, and end-to-end stdio JSON-RPC dispatch.
2. **Live V4.0 End-to-End Done Gate (`Live_V40_CommissioningAuditAndPortabilityDoneGate`)**:
   - Opt-in `[LiveFact]` driving real `CitechMcp.Server.exe` (`--user-root` isolated temp + `--allow-runtime-writes`) + in-process Modbus TCP simulator:
     1. Create project → provision topology → `import_io_list(dry_run: true)` then live `import_io_list` (Variable Tags + Digital/Analog Alarms + Trend Tags) → `audit_project` (0 errors, intentional induced error caught & fixed) → `find_tag_references` → `export_project_archive` (`.ctz`) → `import_project_archive` into brand-new clone (missing-Include warning & clean compile verified).
     2. Pack + compile (0 errors) → `configure_computer_setup` → start live **Runtime** → drive Modbus fault → `runtime_list_alarms` confirms active unack alarm → `runtime_alarm_action(ack)` acknowledges & reads back → `runtime_query_trends` proves real archived samples with non-zero variation → `runtime_run_fat` executes multi-step suite, passes assertions, auto-restores modified tag in `finally`, and writes verifiable JSON + Markdown FAT reports outside `<UserRoot>\<Project>` → clean `runtime_stop` leaving zero orphan Citect processes.

## Out of Scope (Deferred to V4.1+)

- Vendor-specific PLC file parsers (Rockwell `.L5X`, Siemens TIA Portal XML/SCL).
- Typed CRUD tools for `USERS.DBF`, `ROLES.DBF`, `AREAS.DBF`, `EVENTS.DBF`, `REPORTS.DBF`, `DEVICES.DBF`, `ACCUM.DBF`, `MENU.DBF`.
- Custom **Genie** / **Super Genie** binary authoring and Equipment Type template expansion.
- Multi-server / redundant / multi-cluster topology provisioning and non-Modbus protocol address validators (OPC UA, S7, ABCLX, DNP3, IEC 61850).
