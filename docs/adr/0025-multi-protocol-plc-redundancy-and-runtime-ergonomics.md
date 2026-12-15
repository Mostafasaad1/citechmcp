# Multi-Protocol PLC Engineering, Vendor PLC Imports, Redundant Topologies & Builder/Runtime Ergonomics (V4.1)

CitechMCP V4.1 expands engineering automation from standalone Modbus/OPC/Memory projects to full multi-protocol industrial PLC connectivity, native Rockwell/Siemens tag export ingestion, redundant and multi-cluster **Topology** authoring + networked **Computer Setup**, and practical Graphics Builder / **Runtime** lifecycle ergonomics—adding **2 new MCP tools** (`provision_redundant_topology`, `select_builder_project`; **64 → 66 tools**) and extending **5 existing tools** (`provision_io_device`, `import_io_list`, `configure_computer_setup`, `compile_project`, `runtime_start`) plus non-blocking protocol diagnostics in `bulk_upsert_variable_tags` / `audit_project`, while keeping `ToolErrorCode` frozen and all existing safety invariants intact (**System Project** protection, **Studio Lockout**, **Runtime Lockout**, per-**Project** write locks, **Snapshot Backups**, **Runtime Write Gate**).

> _Extends ADR-0018 (Standalone Computer Setup):_ ADR-0018 intentionally limited `configure_computer_setup` to single-**Cluster**, non-redundant standalone topologies (`[LAN]TCPIP=0`). V4.1 preserves standalone as the strict default (`topology_mode: "standalone"`) with zero behavioral regression, and adds an explicit opt-in `topology_mode: "networked"` for redundant and multi-**Cluster** deployments when the caller provides a local host binding and explicit computer role.

> _Extends ADR-0009 (Builder Project Resolution):_ ADR-0009 established that Graphics Builder resolves **Projects** by name and that attach-only operations never silently switch an already-running Builder's active **Project** (`builder_project_mismatch`). V4.1 keeps that fail-closed default on every existing Builder tool and adds an explicit opt-in `select_builder_project` tool that invokes `ProjectSelect(project_name)` and verifies `ProjectSelected` readback, failing honestly if Builder is Studio-embedded (`/e`) and ignores the switch.

## Decisions

### 1. Multi-Protocol Driver Presets & Non-Blocking Address Validation

- **Installed Citect SCADA 2018 R2 protocol inventory (grounded in `Bin\PROTDIR.DBF`):**
  - Existing presets preserved unchanged: `memory_disk` (`GENERIC`), `modbus_tcp` (`MODNET`), `opc` (`OFSOPC`), plus raw mode (`preset` omitted).
  - New first-class **Driver Presets** added to `provision_io_device` matching drivers actually installed on Citect SCADA 2018 R2:
    - `opc_ua` (`OPCUA`),
    - `siemens_s7` (`S7NT`, with overrideable variant `S7NT300` / `S7NT400`),
    - `siemens_s7_tcp` (`S7TCP`),
    - `ab_controllogix` (`ABCLX`),
    - `ab_slc` (`ABTCP500`),
    - `dnp3` (`DNPR`),
    - `snmp` (`SNMPII`).
  - `IEC61850` is **not** installed in `Bin\PROTDIR.DBF` on this Citect SCADA 2018 R2 build and is explicitly excluded from V4.1 presets (raw mode remains available on installations that ship optional add-on drivers).
  - Exact Board `TYPE`, Port `SPECIALOPT`/`BAUD`/`DATAB`/`STOPB`/`PARITY`, and Unit `PROTOCOL`/`ADDR` defaults for every new **Driver Preset** MUST be locked by the **Phase-0 V4.1 Spike** (`CtCmp32` clean-compile verification) before implementation.
- **Non-blocking protocol address validation (ADR-0004 aligned):**
  - Add a pure offline `ProtocolAddressValidator` that inspects `(PROTOCOL, ADDR, TYPE)` for known protocols (`MODNET*`, `OPCUA`, `S7NT*`, `S7TCP`, `ABCLX`, `ABTCP*`, `DNPR`, `SNMPII`, `OFSOPC`/`OPC*`, `GENERIC`).
  - Surface mismatches (such as Modbus register range/type drift, malformed Siemens `DBn,X/W/D/REAL` syntax, invalid `ABCLX` tag path or `ABTCP500` file address `N7:0`/`B3:0/0`/`F8:0`, malformed `OPCUA` `ns=...;s=...` / `i=...` node IDs, malformed `DNPR` point syntax, or non-OID `SNMPII` addresses) as **non-blocking warnings** in `bulk_upsert_variable_tags` / `import_io_list` and as structured `protocol_address_warning` findings in `audit_project`—never hard-failing valid edge-case driver syntax.

### 2. Native Vendor PLC Export Ingestion (Rockwell `.L5X` & Siemens TIA Portal)

- **Extend `import_io_list` with `format` selector (no tool sprawl):**
  - Add optional `format: "auto" | "canonical" | "l5x" | "tia_csv" | "tia_xml"` (default `"auto"`, preserving 100% backward compatibility for existing **Canonical I/O Map** JSON/CSV callers).
  - Reuse the exact V4.0 pipeline: `dry_run: true`, `conflict_policy: "upsert" | "skip" | "fail"`, optional **Alarm** / **Trend Tag** generation, strict all-or-nothing pre-validation (ADR-0004), **Studio Lockout** / **Runtime Lockout**, per-**Project** write lock, single multi-table **Snapshot Backup**, atomic swaps, and stale `.NDX` invalidation (ADR-0003).
- **Vendor parsers (pure offline, deterministic):**
  - **Rockwell `.L5X` (`format: "l5x"`):** Parses Studio 5000 / RSLogix 5000 XML exports (controller-scoped and program-scoped tags, data types `BOOL`/`SINT`/`INT`/`DINT`/`REAL`/`STRING`, deterministic UDT member and bounded 1D array flattening into `ABCLX`-formatted addresses such as `Program:MainProgram.Valve01.Cmd` or `TankLevel[0]`, mapping Rockwell types to Citect `DIGITAL`/`INT`/`LONG`/`REAL`/`STRING`).
  - **Siemens TIA Portal (`format: "tia_csv"` / `"tia_xml"`):** Parses TIA Portal PLC Tag CSV/Excel-exported CSV tables (Symbol/Name, Data Type, Logical Address `%I/%Q/%M/%DB...`, Comment) and SimaticML / TIA Openness XML DB & tag-table exports, converting symbolic/absolute S7 addresses (`Bool`, `Byte`, `Int`, `Word`, `DInt`, `DWord`, `Real`, `String`) into Citect `S7NT` / `S7TCP` addresses (`DB10,REAL4`, `DB10,X0.0`, `M0.0`, `MW10`, etc.) with configurable target `io_device_name` and optional `cluster_name` / `tag_prefix`.
  - Unmapped/complex vendor types (e.g., unsupported multi-dimensional structures or vendor-proprietary structs) are reported explicitly in structured `skipped_rows[]` / `warnings[]` during `dry_run` and import rather than silently dropped.

### 3. Redundant & Multi-Cluster Topologies + Networked Computer Setup

- **New tool `provision_redundant_topology`:**
  - Provisions production-shaped **Redundant Topologies** in one all-or-nothing guarded DBF batch (one lock, one **Snapshot Backup** with shared `operation_id`, atomic swap, stale `.NDX` removal):
    - One or more **Clusters** (`CLUSTER.DBF`),
    - Multiple **Computers** (`COMPUTER.DBF` with explicit `DNSNAME` / IP bindings),
    - Primary + Standby **Server** pairs across `SCANNER.DBF` (IO Server), `ALMSRV.DBF`, `TRNSRV.DBF`, and `REPSRV.DBF` with explicit `MODE` (`Primary` / `Standby`), `NETADDR`, and conflict-free `PORT` allocation per `NETADDR`,
    - Optional Primary + Standby **IO Device** pairing (`UNITS.DBF` `PRIORITY=1` / `PRIORITY=2`, `MODE=Primary` / `Standby`) via linked `BOARDS.DBF` / `PORTS.DBF`.
  - Follows the same ensure-style idempotency contract as `provision_standalone_topology`: identical rows are reused without writes, missing rows are created, and same-key rows with conflicting field values fail the entire batch before any write.
- **Extend `configure_computer_setup` with opt-in `topology_mode: "networked"` (extends ADR-0018):**
  - Default `topology_mode: "standalone"` keeps ADR-0018's exact validation rules and INI output untouched (`[LAN]TCPIP=0`, single **Cluster**, local `NETADDR`, no Standby roles).
  - Opt-in `topology_mode: "networked"` requires:
    - `computer_role`: `"server_and_client"` (`ComputerRole=0`), `"control_client"` (`ComputerRole=1`), or `"view_only"` (`ComputerRole=2`),
    - `local_netaddr` (or `local_computer` resolved from `COMPUTER.DBF` `DNSNAME`) when `computer_role` is `"server_and_client"` (optional/ignored for pure client roles).
  - Networked INI emission:
    - Sets `[LAN]TCPIP=1`, `[General]MultiProcess=1`, `[Client]ComputerRole=0|1|2`, and `[Client]Clusters=<comma-joined live clusters>` (filtered by optional `clusters[]` subset if specified).
    - For `server_and_client`, emits **only** the `[Alarm.<Cluster>.<Name>]`, `[IOServer.<Cluster>.<Name>]`, `[Trend.<Cluster>.<Name>]`, and `[Report.<Cluster>.<Name>]` sections whose `NETADDR` matches the local machine binding (supporting both Primary and Standby hosts cleanly).
    - For `control_client` and `view_only`, emits `[Client]` only (zero local server component sections).
    - Preserves ADR-0018's `--user-root` INI isolation, `dry_run: true`, **Snapshot Backup**, `[Page]Startup` precedence rule, `[CtApi]` hands-off rule, and `{section, key, before, after}` diff output.

### 4. Builder & Runtime Ergonomics Hardening

- **`compile_project(force_full: true)`:**
  - Adds optional `force_full: bool` (default `false`) to `compile_project`.
  - When `force_full: true`, guarantees a complete **Force Full Compile** so freshly imported `.ctz` **Projects** or timestamp-skewed tables emit full compiled `.RDB` binaries and display **Compiled ✓** in Citect Studio (exact mechanism — clearing stale `.RDB`/compile state and/or `CtCmp32` invocation semantics — MUST be locked by the **Phase-0 V4.1 Spike** before implementation).
  - Reports compiled `.RDB` summary metadata (`rdb_count`, `force_full_applied`) alongside existing `diagnostics[]` and `Errlog.dbf` parsing.
- **`runtime_start(accept_demo_mode: true)`:**
  - Adds optional `accept_demo_mode: bool` (default `false`, fail-closed by default) to `runtime_start`.
  - When `accept_demo_mode: true`, monitors only **owned PIDs** spawned by this `runtime_start` invocation (verified via process tree + temp/target INI identity — never foreign user processes) and clicks `OK` **strictly** on the exact Citect Demo Mode licence prompt (`"No protection key found"` / `"Demo Mode"`), logging `demo_mode_accepted: true` in the structured response.
  - Any unexpected modal title/body is **never** auto-clicked and fails honestly with the captured modal text.
- **New tool `select_builder_project` (extends ADR-0009):**
  - Explicit opt-in tool accepting `project_name` (validated against registered **Projects**).
  - Invokes `ProjectSelect(project_name)` on the running standalone Graphics Builder COM instance and immediately verifies `ProjectSelected` matches either the registry name or `PROJECT.CIT` internal name (`ProjectCitReader`).
  - If Builder is Studio-embedded (`/e`) and silently ignores `ProjectSelect` (as proven in ADR-0009 Phase E), fails honestly with `builder_project_mismatch` explaining that Studio-embedded Builder locks project selection to Studio.
  - All other Graphics Builder tools keep ADR-0009's default fail-closed `builder_project_mismatch` guard and never silently switch projects.

### 5. Mandatory Phase-0 V4.1 Spike (Before Implementation)

Before implementing the production code for Track 1 (`provision_io_device` new presets) and Track 4 (`compile_project(force_full)`, `select_builder_project`, `runtime_start(accept_demo_mode)`), run a bounded Phase-0 spike against isolated `%TEMP%` Citect SCADA 2018 R2 projects (zero mutations to real `MASTER.DBF` or real `citect.ini`, zero foreign Citect processes touched) to lock verbatim:

1. **Multi-protocol `CtCmp32` compile table shapes:** Verify exact `BOARDS.DBF` / `PORTS.DBF` / `UNITS.DBF` field tuples for `OPCUA`, `S7NT` / `S7TCP`, `ABCLX`, `ABTCP500`, `DNPR`, and `SNMPII` (plus a sample **Variable Tag** per protocol) compile with zero blocking errors.
2. **Force Full Compile mechanism:** Verify what cleanly forces `CtCmp32` / Builder `Compile` to regenerate all `.RDB` files on a freshly imported `.ctz` **Project** (without breaking `PAGES.DBF` or leaving stale `.RDB`s) and verify the **Compiled ✓** state.
3. **`ProjectSelect` standalone vs Studio-embedded behavior:** Verify `ProjectSelect(name)` + `ProjectSelected` readback succeeds on standalone `CtDraw32` and verify exact failure behavior when mismatched or Studio-embedded.
4. **Owned-PID Demo Mode modal signature:** Capture exact Win32 window class, title, static text, and OK button control ID for the Citect 2018 R2 keyless Demo Mode dialog on an owned `Citect32.exe` process so `accept_demo_mode: true` matches strictly and never clicks any other dialog.

Spike verdicts MUST be appended to this ADR as a **Phase-0 Spike Addendum** before production implementation tickets begin.

## Considered Options

- **Adding separate tools per vendor PLC import (`import_l5x_tags`, `import_tia_tags`):** Rejected — duplicates `dry_run`, `conflict_policy`, Alarm/Trend generation, and multi-table **Snapshot Backup** plumbing; extending `import_io_list(format=...)` keeps the tool surface lean and uniform.
- **Hard-failing Variable Tag writes on protocol address regex mismatch:** Rejected — Citect drivers support obscure/legacy/firmware-specific address extensions (e.g., bit offsets, block qualifiers, string lengths, OPC UA expanded node IDs); ADR-0004 non-blocking warnings + `audit_project` findings catch real mistakes without blocking legitimate PLC configurations.
- **Auto-switching Builder's active project silently inside `inspect_graphics_page` / `mutate_graphics_page`:** Rejected — violates ADR-0007/0009 safety against hijacking a user's open Builder session; an explicit `select_builder_project` tool makes project switching deliberate and verifiable.
- **Defaulting `runtime_start(accept_demo_mode)` to `true`:** Rejected — silently entering Demo Mode on a licensed production/engineering workstation would mask a broken hardware dongle or licence server failure; opt-in `default: false` keeps production fail-closed while unblocking keyless dev/CI workflows.
- **Including `IEC61850` preset despite missing install driver:** Rejected — shipping a preset that cannot compile on this Citect SCADA 2018 R2 installation would produce guaranteed compile errors; raw mode already covers third-party/add-on drivers.

## Consequences

- CitechMCP grows from 64 to **66** MCP tools while keeping `ToolErrorCode` frozen and all 64 existing tools 100% backward-compatible.
- Engineers and AI agents can provision multi-vendor PLC drivers (OPC UA, Siemens S7, Rockwell ControlLogix/SLC, DNP3, SNMP), ingest native Rockwell `.L5X` and Siemens TIA Portal exports directly into validated Citect tables, author redundant/multi-**Cluster** topologies with host-scoped networked **Computer Setup**, and run clean zero-watchdog compile/Builder/Runtime loops on keyless dev workstations.
- Every risky vendor boundary (protocol DBF schemas, `force_full` `.RDB` emission, `ProjectSelect`, and owned-PID Demo Mode modal matching) is empirically locked in Phase-0 before production code is written.
