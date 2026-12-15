# CitechMCP V4.1 Specification — Multi-Protocol PLC Engineering, Vendor PLC Imports, Redundant Topologies & Builder/Runtime Ergonomics

**Status**: `ready-for-agent`

## Problem Statement

With V1–V4.0 complete (**64 MCP tools**, full DBF authoring, Cicode files, animations, operator-grade HMI graphics, static cross-reference audit, canonical I/O import, `.ctz` portability, and live CtAPI alarms/trends/FAT), **CitechMCP** handles standalone Modbus/OPC/Memory projects end-to-end—but four high-value industrial engineering and daily workflow gaps remain:

1. **Multi-protocol industrial PLC drivers lack first-class presets and address checks**:
   - Today's `provision_io_device` ships only `memory_disk`, `modbus_tcp`, and `opc` presets (forcing manual raw-mode DBF guessing for OPC UA, Siemens S7, Rockwell ControlLogix/SLC, DNP3, and SNMP—even though all seven drivers are installed in Citect SCADA 2018 R2's `Bin\PROTDIR.DBF`).
   - Neither `bulk_upsert_variable_tags`, `import_io_list`, nor `audit_project` warns when a **Variable Tag** address is malformed for its **IO Device**'s protocol (e.g., invalid `DBn,REALm` S7 offset, broken `ns=...;s=...` OPC UA node ID, or bad `ABTCP500` file address).
2. **Real PLC engineering exports (Rockwell `.L5X` and Siemens TIA Portal) require manual conversion**:
   - Engineers receive Studio 5000 `.L5X` XML files or TIA Portal tag CSV/XML exports, yet `import_io_list` only ingests CitechMCP's custom **Canonical I/O Map** JSON/CSV schema.
3. **Production redundant and multi-Cluster topologies cannot be provisioned or configured end-to-end**:
   - `provision_standalone_topology` only authors a single **Cluster** with Primary-only **Servers** on a single `localhost` **Computer**, and `configure_computer_setup` (ADR-0018) rejects any multi-**Cluster**, Standby, or multi-host **Topology**—blocking HA Primary/Standby pairs, multi-**Cluster** plants, and dedicated Control/View-Only clients.
4. **Real-world compile, Builder switching, and keyless Runtime loops hit avoidable friction**:
   - Freshly imported `.ctz` **Projects** (or timestamp-skewed tables) can return `compile_project` `success: true` with `0` regenerated `.RDB` files due to Citect incremental-compile skips, leaving Studio without **Compiled ✓**.
   - Keyless dev/CI workstations hit Citect's `"No protection key found / Demo Mode"` modal on `runtime_start`, forcing external Python watchdogs to click OK.
   - Switching a running standalone Graphics Builder between **Projects** requires manually clicking inside Builder or killing/restarting it, because all existing Builder tools intentionally fail closed with `builder_project_mismatch` (ADR-0009).

## Solution

**CitechMCP V4.1** delivers all four tracks across **2 new MCP tools** (`provision_redundant_topology`, `select_builder_project`; growing **64 → 66 tools**) and **5 backward-compatible tool extensions** (`provision_io_device`, `import_io_list`, `configure_computer_setup`, `compile_project`, `runtime_start`) plus non-blocking protocol diagnostics in `bulk_upsert_variable_tags` and `audit_project`, keeping `ToolErrorCode` frozen and all safety invariants intact (ADR-0025):

> _Extends ADR-0018:_ `configure_computer_setup` remains standalone-by-default (`topology_mode: "standalone"`, `[LAN]TCPIP=0`) and adds explicit opt-in `topology_mode: "networked"` for redundant/multi-**Cluster** topologies.  
> _Extends ADR-0009:_ All existing Graphics Builder tools remain fail-closed (`builder_project_mismatch`), while explicit `select_builder_project` invokes `ProjectSelect` and verifies `ProjectSelected` readback.

### Phase 0 — Mandatory V4.1 Live Vendor Spike (First Ticket, Zero Production Code)

Before writing production code for Track 1 (new **Driver Presets**) and Track 4 (Builder/Runtime ergonomics), execute an isolated `%TEMP%` spike against Citect SCADA 2018 R2 (real `MASTER.DBF` and real `citect.ini` byte-identical before/after, zero foreign Citect processes touched) and append verbatim verdicts to ADR-0025:

1. **Multi-protocol `CtCmp32` DBF tuple lock:** Verify the exact `BOARDS.DBF` / `PORTS.DBF` / `UNITS.DBF` field values (plus one sample **Variable Tag** per protocol) that compile with zero blocking errors for `OPCUA`, `S7NT` (and `S7NT300`/`S7NT400`), `S7TCP`, `ABCLX`, `ABTCP500`, `DNPR`, and `SNMPII`.
2. **Force Full Compile mechanism lock:** Reproduce the post-`.ctz`-import incremental-compile skip and empirically lock the exact clean mechanism for `compile_project(force_full: true)` so `CtCmp32` regenerates complete `.RDB` binaries and Studio displays **Compiled ✓** without corrupting `PAGES.DBF` or `.NDX` files.
3. **`ProjectSelect` behavior lock:** Verify `ProjectSelect(project_name)` + `ProjectSelected` readback on a standalone `CtDraw32` session (both valid switch and unknown-project failure) and confirm the honest failure signal when running Studio-embedded (`/e`).
4. **Demo Mode modal Win32 signature lock:** Capture the exact Win32 dialog class, window title, static message text, and OK button control ID on an owned `Citect32.exe` PID so `runtime_start(accept_demo_mode: true)` matches strictly and never clicks unrelated modals.

### Track 1 — Multi-Protocol Driver Presets & Non-Blocking Address Validation

1. **Extend `provision_io_device` with 7 installed **Driver Presets**:**
   - Preserve `memory_disk` (`GENERIC`), `modbus_tcp` (`MODNET`), `opc` (`OFSOPC`), and raw mode unchanged.
   - Add:
     - `opc_ua` (`OPCUA`),
     - `siemens_s7` (`S7NT`, overrideable to `S7NT300`/`S7NT400` via `unit_overrides`),
     - `siemens_s7_tcp` (`S7TCP`),
     - `ab_controllogix` (`ABCLX`),
     - `ab_slc` (`ABTCP500`),
     - `dnp3` (`DNPR`),
     - `snmp` (`SNMPII`).
   - Every preset uses the exact Phase-0-locked Board/Port/Unit field defaults, supports `board_overrides`/`port_overrides`/`unit_overrides`, enforces ensure-style idempotency and conflict detection, and excludes `IEC61850` (not installed in `Bin\PROTDIR.DBF`).
2. **Offline `ProtocolAddressValidator` (non-blocking warnings, ADR-0004 aligned):**
   - Pure offline validator keyed by `UNITS.PROTOCOL` and `VARIABLE.TYPE` covering `MODNET*`, `OPCUA`, `S7NT*`, `S7TCP`, `ABCLX`, `ABTCP*`, `DNPR`, `SNMPII`, `OFSOPC`/`OPC*`, and `GENERIC`.
   - Emits **non-blocking warnings** on `bulk_upsert_variable_tags` and `import_io_list` (`warnings[]`) whenever a tag's `ADDR` or `TYPE` looks malformed for its **IO Device**'s protocol, without rejecting valid edge-case syntax.
   - Integrates into `audit_project` as structured warning finding `protocol_address_warning` (`severity: "warning"`, `rule_id: "protocol_address_warning"`, location, symbol, remediation).

### Track 2 — Native Vendor PLC Export Ingestion (`import_io_list` Extension)

- **Extend `import_io_list` arguments (100% backward-compatible):**
  - `format`: `"auto" | "canonical" | "l5x" | "tia_csv" | "tia_xml"` (default `"auto"` — auto-detects `.l5x` / `<RSLogix5000Content`, SimaticML `<Document>` / TIA XML, TIA CSV headers vs canonical CSV/JSON).
  - `xml_content`: optional inline XML string (mutually exclusive with `rows`, `csv_content`, and `file_path`).
  - `default_unit` (alias `io_device_name`): target **IO Device** name required when importing vendor formats (`l5x`, `tia_csv`, `tia_xml`) that do not embed Citect unit names.
  - `tag_prefix`: optional prefix prepended to imported tag names (sanitized to valid Citect identifier rules).
  - `max_array_elements`: optional integer cap for deterministic 1D array flattening (default `64`, max `512`; arrays exceeding the cap are skipped with an explicit structured warning).
- **Rockwell `.L5X` parser (`l5x`):**
  - Parses `<Controller>` tags and `<Program Name="...">` program-scoped tags, resolves `<DataTypes>` UDT member definitions recursively (cycle-guarded), flattens scalar/UDT/bounded-1D-array members into `ABCLX` addresses (`MyTag`, `MyUdt.Level`, `Program:Main.Valve[0].Cmd`), maps `BOOL`→`DIGITAL`, `SINT`/`INT`→`INT`, `DINT`→`LONG`, `REAL`→`REAL`, `STRING`→`STRING`, and preserves `<Description>` as `COMMENT`.
- **Siemens TIA Portal parsers (`tia_csv`, `tia_xml`):**
  - `tia_csv`: parses TIA Portal exported tag table CSVs (tolerating BOM, `;` or `,` delimiters, standard English TIA headers `Name`/`Data Type`/`Logical Address`/`Comment` and `Path`), mapping `%I`/`%Q`/`%M` bit/byte/word/dword/real addresses and DB addresses to Citect `S7NT`/`S7TCP` syntax (`I0.0`, `Q0.1`, `M10.0`, `MW20`, `MD24`, `DB10,X0.0`, `DB10,INT2`, `DB10,REAL4`).
  - `tia_xml`: parses SimaticML / TIA Openness XML `<SW.Tags.PlcTag>` and `<SW.Blocks.GlobalDB>` `<Section Name="Static">` `<Member>` declarations (computing deterministic byte/bit offsets when explicit offset attributes or standard S7 layout metadata are provided, and emitting explicit `skipped_rows[]` warnings when non-optimized offsets are absent or unsupported complex structs are encountered).
- **Shared strict pipeline:** Reuses `dry_run: true`, `conflict_policy: "upsert" | "skip" | "fail"`, `ProtocolAddressValidator` warnings, all-or-nothing validation, **Studio Lockout** / **Runtime Lockout**, single multi-table **Snapshot Backup**, atomic swaps, and `.NDX` invalidation.

### Track 3 — Redundant & Multi-Cluster Topologies + Networked Computer Setup

1. **New tool `provision_redundant_topology`:**
   - Single all-or-nothing guarded DBF batch (one lock, one **Snapshot Backup** with shared `operation_id`, atomic swap, stale `.NDX` removal; enforces **System Project** block, **Studio Lockout**, **Runtime Lockout**).
   - Declarative input schema:
     - `project_name` (required),
     - `clusters[]`: one or more `{ name, comment? }`,
     - `computers[]`: one or more `{ name, dns_name, comment? }` (distinct `name`; validated non-empty `dns_name`),
     - `servers[]`: role server specs `{ role: "io" | "alarm" | "trend" | "report", cluster, name, computer_name, mode: "Primary" | "Standby", port?, allow_rpc?, comment? }` (validates each `cluster` and `computer_name`, checks at most one `Primary` and one `Standby` per `(cluster, role)` for Alarm/Trend/Report, allocates conflict-free ports per `NETADDR` on `SCANNER.DBF` matching ADR-0009 Phase P rules),
     - optional `io_device_pairs[]`: `{ name, preset?, cluster?, primary_computer, primary_board, primary_port, standby_computer?, standby_board?, standby_port?, number?, primary_unit_overrides?, standby_unit_overrides?, primary_board_overrides?, standby_board_overrides?, primary_port_overrides?, standby_port_overrides? }` creating `PRIORITY=1` (`MODE=Primary`) and `PRIORITY=2` (`MODE=Standby`) `UNITS.DBF` rows linked to each host's `BOARDS.DBF`/`PORTS.DBF`.
   - Ensure-style idempotency: identical rows reused with zero writes; conflicting same-key rows fail the entire batch before writing a single byte.
2. **Extend `configure_computer_setup` (extends ADR-0018):**
   - Preserve exact standalone behavior when `topology_mode` is omitted or `"standalone"`.
   - Add optional parameters:
     - `topology_mode`: `"standalone" | "networked"` (default `"standalone"`),
     - `computer_role`: `"server_and_client" | "control_client" | "view_only"` (required when `topology_mode: "networked"`; rejected or defaults to `"server_and_client"` in standalone),
     - `local_computer`: optional `COMPUTER.DBF` name whose `DNSNAME` resolves the local host `NETADDR`,
     - `local_netaddr`: optional explicit IP/hostname matching server `NETADDR` rows (at most one of `local_computer` / `local_netaddr`; one is required when `topology_mode: "networked"` and `computer_role: "server_and_client"`),
     - `clusters`: optional `string[]` subset of live `CLUSTER.DBF` names to connect `[Client]Clusters=...` (defaults to all live clusters in table order, validated against `CLUSTER.DBF`).
   - Networked INI emission:
     - `[LAN]TCPIP=1`, `[General]MultiProcess=1`, `[Server]AutoLoginMode=1` (when hosting servers),
     - `[Client]ComputerRole=0|1|2`, `FullLicense=0`, `PartOfTrustedNetwork=1` (when `server_and_client`), `Clusters=<comma-joined>`, `StartupCode=<param-derived>`,
     - For `server_and_client`: emits only `[Alarm.<Cluster>.<Name>]`, `[IOServer.<Cluster>.<Name>]`, `[Trend.<Cluster>.<Name>]`, `[Report.<Cluster>.<Name>]` whose `NETADDR` matches the resolved local host (supporting both Primary and Standby servers, failing validation if zero matching servers exist for `server_and_client`),
     - For `control_client` / `view_only`: emits `[Client]` only (zero local server component sections).
   - Preserves `dry_run: true`, `--user-root` INI isolation, **Snapshot Backup**, `[Page]Startup` precedence clear, `[CtApi]` hands-off rule, and `{section, key, before, after}` diff reporting.

### Track 4 — Builder & Runtime Ergonomics Hardening

1. **`compile_project(force_full: true)`:**
   - Adds optional `force_full: bool` (default `false`) to `compile_project`.
   - Applies the Phase-0-verified full-compile reset/trigger inside the per-**Project** write lock (rejecting `force_full: true` if Studio Lockout blocks stale artifact cleanup when required by the spike verdict, or executing cleanly via the verified mechanism) so `CtCmp32` regenerates complete `.RDB` files even on freshly imported `.ctz` projects.
   - Extends response data with `force_full: bool` and `rdb_count: int` alongside existing `success`, `diagnostics`, `raw_text`, `pack_first`, `packed`.
2. **`runtime_start(accept_demo_mode: true)`:**
   - Adds optional `accept_demo_mode: bool` (default `false`, fail-closed) to `runtime_start`.
   - When `true`, during the bounded startup poll loop, inspects **only** top-level dialogs owned by PIDs in this `runtime_start` invocation's spawned process tree (verified against owned PID set + INI identity).
   - Auto-clicks `OK` **strictly** when the modal matches the Phase-0-locked Demo Mode signature (`"No protection key found"` / `"Demo Mode"`). Never dismisses any other error/warning dialog; unexpected modals fail honestly with their captured text.
   - Returns `demo_mode_accepted: bool` in the `runtime_start` response payload.
3. **New tool `select_builder_project` (extends ADR-0009):**
   - Arguments: `project_name` (required single-segment name, validated registered & existing; System Projects blocked or allowed read-only per Builder rules—refuses unregistered projects with `not_found`).
   - Attaches to (or launches via existing bridge seam) Graphics Builder, invokes `ProjectSelect(project_name)` on the STA bridge, reads back `ProjectSelected`, and verifies case-insensitive match against `project_name` or `PROJECT.CIT` internal name (`ProjectCitReader`).
   - Returns `{ selected_project, previous_project, switched, project_selected_readback }`.
   - If `ProjectSelected` remains unchanged (e.g., Studio-embedded `/e` mode per ADR-0009 Phase E), returns `builder_project_mismatch` with explicit remediation explaining that Studio-embedded Graphics Builder locks project selection to Citect Studio.
   - Zero behavioral change to existing Builder tools (`inspect_graphics_page`, `mutate_graphics_page`, `create_graphics_page`, etc.)—all remain fail-closed when the selected project differs.

## User Stories

1. As a SCADA engineer connecting Siemens S7, Rockwell ControlLogix/SLC, OPC UA, DNP3, or SNMP devices, I want `provision_io_device` to provide `CtCmp32`-verified **Driver Presets** and non-blocking address warnings so I can configure non-Modbus PLCs accurately on the first try.
2. As an automation engineer onboarding a Rockwell or Siemens PLC, I want `import_io_list(format: "l5x" | "tia_csv" | "tia_xml", dry_run: true)` to preview and atomically import native PLC exports directly into Citect **Variable Tags** (with optional Alarms/Trends) without hand-reformatting spreadsheets.
3. As a systems integrator deploying an HA plant, I want `provision_redundant_topology` and `configure_computer_setup(topology_mode: "networked")` to author multi-**Cluster**, Primary/Standby server pairs and emit host-specific `Citect.ini` files for Primary, Standby, Control Client, and View-Only workstations without breaking standalone defaults.
4. As an engineer importing `.ctz` archives or running automated CI loops on keyless workstations, I want `compile_project(force_full: true)`, `select_builder_project`, and `runtime_start(accept_demo_mode: true)` so projects always emit full `.RDB` binaries, switch standalone Builder intentionally, and start keyless dev Runtime cleanly without external Python watchdogs.

## Implementation Decisions

- **Tool Count Growth (64 → 66) & Frozen Errors:** Register `provision_redundant_topology` and `select_builder_project` in `ProductionComposition` (`ProtocolStdioTests` / `ProductionCompositionTests` updated 64 → 66); `ToolErrorCode` remains frozen.
- **Modular Core Architecture:**
  - `ProtocolAddressValidator` & expanded `IoDevicePresetCatalog` in `CitechMcp.Core/Topology/` (consumed by `TopologyRecordService`, `ProjectEngineeringService`, `IoListImportService`, and `ProjectAuditService`).
  - `RockwellL5xParser` & `SiemensTiaParser` in `CitechMcp.Core/Engineering/` producing normalized `CanonicalIoRow` records plus structured `skipped_rows[]` / `warnings[]` fed directly into `IoListImportService`.
  - `RedundantTopologyService` (or extension of `TopologyRecordService`) + networked mode in `ComputerSetupService` (`CitechMcp.Core/Runtime/ComputerSetupService.cs`).
  - `IGraphicsBuilderBridge.SelectProject(projectName)` + `PackCompileService` `force_full` support + `IRuntimeLifecycleAdapter` owned-PID Demo Mode modal handler in `CitechMcp.Server/Runtime/` (behind an injectable `IDemoModeModalHandler` seam for full offline unit testing).
- **Guide & Skill Updates:** Update `docs/agents/guides/scada-bootstrap.md` and `skills/citech-scada-bootstrap/SKILL.md` to document V4.1 **Driver Presets**, `.L5X`/TIA imports, `provision_redundant_topology`, networked `configure_computer_setup`, `compile_project(force_full: true)`, `select_builder_project`, and `runtime_start(accept_demo_mode: true)`.

## Testing Decisions

1. **Offline Unit & Fake-Seam Tests (Zero Citect Required):**
   - **Multi-Protocol & Address Validation (`MultiProtocolDriverTests`)**: All 7 new **Driver Presets** (Board/Port/Unit defaults, overrides, idempotency, conflict detection), `IEC61850` rejected cleanly as unknown preset, and `ProtocolAddressValidator` valid/invalid matrix across all protocols + non-blocking warnings on `bulk_upsert_variable_tags`, `import_io_list`, and `audit_project` (`protocol_address_warning`).
   - **Vendor PLC Export Import (`VendorPlcImportTests`)**: Realistic Rockwell `.L5X` fixtures (controller + program tags, nested UDTs, cycle guard, 1D arrays + `max_array_elements` cap, unsupported structs skipped with warning), Siemens TIA CSV (comma + semicolon, BOM, `%I/%Q/%M/DB` types) and TIA SimaticML XML fixtures, `format: "auto"` detection, `dry_run: true`, `conflict_policy` (`upsert`/`skip`/`fail`), and strict all-or-nothing rollback.
   - **Redundant Topology & Networked Computer Setup (`RedundantTopologyAndNetworkedSetupTests`)**: Multi-**Cluster** + Primary/Standby server pairs, port collision avoidance per `NETADDR`, Primary/Standby IO Device pairs (`PRIORITY=1`/`2`), idempotent re-run + conflict failure; `configure_computer_setup` standalone backward-compat unchanged, plus networked `server_and_client` (Primary host vs Standby host filtering), `control_client`, `view_only`, multi-cluster `Clusters=C1,C2`, `[LAN]TCPIP=1`, `dry_run`, and invalid host/role rejection.
   - **Builder & Runtime Ergonomics (`BuilderRuntimeErgonomicsTests`)**: `compile_project(force_full: true)` stale `.RDB` handling + response metadata, `select_builder_project` success / `PROJECT.CIT` match / unregistered refusal / unchanged-`ProjectSelected` (`builder_project_mismatch`) failure, and `runtime_start(accept_demo_mode: true)` via fake `IDemoModeModalHandler` verifying default `false` never clicks, `true` clicks only matching owned-PID Demo Mode modal, and non-matching modals fail closed without clicking.
   - **Protocol & Composition (`ProtocolStdioTests`, `ProductionCompositionTests`)**: Assert exact **66** MCP tools and stdio JSON-RPC dispatch.
2. **Live V4.1 End-to-End Done Gate (`Live_V41_MultiProtocolRedundancyAndErgonomicsDoneGate`)**:
   - Opt-in `[LiveFact]` driving real `CitechMcp.Server.exe` (`--user-root` isolated temp) with **zero external Python watchdogs**:
     1. Create project → `provision_redundant_topology` (2 Clusters or Primary/Standby pairs) + `configure_computer_setup(topology_mode: "networked", dry_run: true)` verifying exact `[LAN]TCPIP=1` and host-filtered Primary/Standby diffs.
     2. Create standalone project → provision `opc_ua`, `siemens_s7_tcp`, `ab_controllogix` IO Devices → import sample Rockwell `.L5X` + Siemens TIA CSV via `import_io_list` → `audit_project` clean → `export_project_archive` → `import_project_archive` into brand-new clone → `select_builder_project` → `compile_project(pack_first: true, force_full: true)` proving `success: true` and `rdb_count > 0` → `configure_computer_setup` → `runtime_start(accept_demo_mode: true)` proving keyless Runtime starts cleanly without external modal scripts and serves CtAPI `runtime_read_tags` → `runtime_stop` leaving zero orphan Citect processes.

## Out of Scope (Deferred to V4.2+)

- `IEC61850` driver preset (driver not installed on this Citect SCADA 2018 R2 build; raw mode remains available).
- Typed CRUD tools for `USERS.DBF`, `ROLES.DBF`, `AREAS.DBF`, `EVENTS.DBF`, `REPORTS.DBF`, `DEVICES.DBF`, `ACCUM.DBF`, `MENU.DBF`.
- Custom **Genie** / **Super Genie** binary authoring and Equipment Type template expansion.
- Automated multi-machine remote deployment / Windows Service (`Citect Runtime Manager`) orchestration across remote hosts.
