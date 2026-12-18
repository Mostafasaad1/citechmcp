# SCADA Bootstrap Guide — Projects, Topology, PLC Wiring, Tags, Alarms & Trends

Served over MCP as `citech://guides/scada-bootstrap`. Read this first for
any new or rewired Citect SCADA 2018 Project. Index:
`citech://guides/hmi-design`. Palette (single source of truth for every
hex): `citech://guides/theme.json`. Companion guides:
`citech://guides/hmi-layout-theme` (screens), `citech://guides/pid-graphics`
(P&ID), `citech://guides/instrumentation-trends-alarms` (gauges/trends).

## 1. Discover, then create the Project

1. `diagnose_environment` — confirm Citect home, user root, and that
   Studio is closed before any write (Studio Lockout protects all writes).
2. `list_starter_styles` — inspect the vendor Starter Styles before
   choosing. The two proven choices:
   - `situational_awareness` — modern ISA-101 dark/light templates
     (`SA_Include`, `situational_awareness.blank@-HD1080` page template).
     Prefer for new operator screens; pair it with `isa101_light`.
   - `tab_style` — classic Citect tabbed-template style for legacy
     look-and-feel or when the customer standard is tab navigation.
3. `create_project` with the chosen starter style. Never hand-copy a
   vendor project directory: the starter carries correct includes,
   `param.dbf` Switches, and indexed tables.

## 2. Standalone Topology (`Cluster1`)

A standalone Project still needs the full server topology declared so
Runtime, alarms, trends, and reports resolve at startup:

- One **Cluster** — `Cluster1` for a single-server system.
- **IO Server** — owns the PLC I/O devices (below).
- **Alarm Server** — owns Alarm Categories and Alarms.
- **Trend Server** — owns Trend Tags / `TREND.DBF` sampling.
- **Report Server** — owns scheduled/excel reports.

Name every computer explicitly; an unnamed server compiles but silently
never starts at Runtime. Confirm names with `describe_table` /
`list_records` on the topology tables before wiring devices to them.

## 3. PLC wiring — MODNET30 driver, CDAB word order

Wire the IO Server device with the **MODNET30** driver and **CDAB**
32-bit float word order. The two terms are different kinds of thing —
do not confuse them:

- **`MODNET30` is the Citect Modbus TCP protocol driver** (the I/O
  device driver that speaks Modbus TCP to the PLC).
- **`CDAB` is the 32-bit float word-order convention** — the
  swapped-word float32 byte/word order for REAL/float values spanning
  two 16-bit holding registers. `CDAB` is **not a device and not a
  protocol**; it names only how the two words of a float32 are ordered.

- Create the I/O Device on the IO Server pointing at the PLC IP/port,
  with driver MODNET30 and word order CDAB where the PLC uses it.
- **Byte order is explicit, never assumed**: set the device byte order
  (and word order for 32-bit values) to match the PLC's register layout
  (e.g. Modicon-style big-endian word order vs byte-swapped). A wrong
  byte order compiles cleanly and reads garbage — verify with one known
  register pair before bulk-creating tags.
- **Address formats** (5-digit, zero-padded):
  - Discrete inputs/coils in the `00001` range (e.g. `00001`, `00002`).
  - Holding registers start at **`40001` — the first holding register**
    (e.g. `40001`, `40003`). Analogue values live here. Register 11 is
    written 40011, the eleventh register — do not mistake it for the
    base register.
  Keep the address format consistent per device; mixed formats are the
  most common cause of "tag exists, value is nonsense" at Runtime.

## 4. Equipment hierarchy and Variable Tags

- Model the plant as an **Equipment hierarchy** (Plant → Area →
  Equipment → Component, e.g. `SteamBoiler` → `Boiler1` → `Pump01`)
  using Equipment records, so Runtime, alarms, and trends inherit the
  same tree instead of three divergent tag spreadsheets.
- Create **Variable Tags** (`VARIABLE.DBF` via `upsert_record`) bound to
  the PLC addresses above: one tag per process signal, with data type,
  address, and engineering units set at creation. Every `{tag}` used by
  graphics, alarms, trends, and Cicode must resolve here first.

## 5. Alarms — Alarm Categories & Alarms

- Define **Alarm Categories** first (e.g. Critical / Warning / Advisory
  with the ISA-18.2 priority colours in `theme.json` — High `#DC2626`,
  Medium `#F59E0B`, Low `#38BDF8`), then create **Alarms** per Variable
  Tag with high/low thresholds, deadband, and category.
- Alarm colours/flashing are reserved for active alarms only (see
  `instrumentation-trends-alarms`); a page-level style must never borrow
  alarm red for decoration.

## 6. Trend Tags (`TREND.DBF`)

Runtime Trend Objects plot **Trend Tag** names from `TREND.DBF`, not
Variable Tags:

- For each Variable Tag that must trend, upsert a `TREND.DBF` record:
  Trend Tag name (convention `Tr_<Signal>`, e.g. `Tr_SteamPressure`),
  `EXPR` = the Variable Tag (`SB_SteamPressure`), sampling period.
- Graphics pens then reference the Trend Tag (`Tr_SteamPressure`).
  Binding a pen to the Variable Tag name compiles but renders a blank
  chart at Runtime — `citech://guides/instrumentation-trends-alarms`
  covers pen setup in full.

## 7. Cicode Files

- Put reusable control logic in **Cicode Files** (`.ci` Cicode): one file
  per equipment unit (e.g. `Pump01.ci` with `Pump01_Start()` /
  `Pump01_Stop()`), functions named after the Equipment they serve.
- Graphics `touch` expressions and button actions call these Cicode
  entry points (`Pump01_Start`) — never inline multi-step logic in a
  touch expression. Compile checks Cicode at `compile_project`.

## 8. Logical button fonts (`PGBUTTON.FONT` rule)

Citect compiles `PGBUTTON.DBF` `FONT` against project-defined logical
font names in **`fonts.DBF`** (e.g. `SA_Button`, `ButtonFont`, `System`),
**not** raw OS font face names like `"Segoe UI"` — OS names fail
`compile_project` with `E2026 Invalid font name`. This is the
`PGBUTTON.FONT` logical font rule:

- Native `Button` objects: omit `button.font`, or pass a logical name
  that exists in `fonts.DBF` (`SA_Button`).
- `Text` objects are different: their `font` is an OS face name
  (`Segoe UI`, `Arial`, `Consolas`) — that is correct there, and wrong
  on buttons. See the dark-theme flat-button recipe in
  `citech://guides/hmi-layout-theme`.

## 9. Startup page wiring

Two equivalent routes — pick one per Project, never both:

- **Preferred:** `create_graphics_page(set_as_startup: true)` creates
  the page *and* atomically upserts `[Page] Startup` into `param.dbf`
  (plus `[MultiMonitors] StartupPageScreen1` on Situational Awareness
  Projects). Because it writes `param.dbf`, it enforces the
  **Studio/Runtime Lockout rule**: Studio and Runtime must both be
  closed, checked *before* the page is created — a running Studio fails
  `studio_running` with zero writes. (The tool spells the key pair
  `Page/Startup` + `MultiMonitors/StartupPageScreen1`.)
- **Manual equivalent:** create the page normally, then
  `bulk_upsert_parameters` with `Page/Startup` = page name, and on
  Situational Awareness Projects also `MultiMonitors/StartupPageScreen1`
  = page name. Same Studio/Runtime Lockout rule applies to any
  `param.dbf` write: close Studio and Runtime first.

Note the positional spelling: key names use a slash namespace
(`Page/Startup`, `MultiMonitors/StartupPageScreen1`), values are plain
page names.

### Dark-theme clean page creation (ADR-0023 Probe 3 contract)

For dark themes (`isa101_dark` / `vivid_dark`) do **not** start from
`situational_awareness.blank@-HD1080`: its light SA header furniture
leaves an empty 150px top band on a dark canvas. Create the clean
blank page instead:

- `template_name: "standard.blank"` —
  `PageNew("Include","Standard","blank",2,true,true)` followed by
  `PageSaveAs`, then
  `set_page_properties(width: 1920, height: 1080, background_color: "#0F172A")`
  (the `PageAppearanceSetEx` + `PageSave` pair) for a zero-empty-band
  `1920x1080` dark canvas. SetEx must be followed by `PageSave` or the
  appearance reverts on reopen.
- Pair **`isa101_light`** with `situational_awareness.blank@-HD1080`
  (its native SA furniture belongs on the light theme).

## 10. Pack, compile, and finish

1. `pack_project` — reindexes page tables; **all 19 `pg*.dbf` tables
   are now auto-reindexed**, so a plain `pack_project` → `compile_project`
   sequence is the whole recipe (an unindexed table fails compile with
   `F4019`).
2. `compile_project` — must reach **0 errors** before handoff; fix font
   names (§8), Cicode, and tag references here, not at Runtime.
3. `configure_computer_setup` — set the computer's startup mode,
   startup page (if not already wired in §9), and server roles
   (IO/Alarm/Trend/Report) so the Project actually boots into the new
   screens on the target machine.
4. Verify in the Visual QA guide (`citech://guides/visual-qa`): preview
   the startup page and confirm it renders live at Runtime.

## 11. V4.0 engineering tools — I/O import, static audit, project archives

- **`import_io_list` (Canonical I/O Map):** ingest a PLC register map as
  inline JSON rows, inline CSV, or a CSV/JSON file describing Variable
  Tags plus optional declarative Alarms and Trend Tags. Always preview
  with `dry_run: true` first (read-only diff, safe while Studio/Runtime
  are open), then import live with `conflict_policy` `upsert` (default),
  `skip`, or `fail`. The import pre-validates every row before writing
  a single byte, so a bad row refuses the whole batch with zero partial
  writes.
- **`audit_project` / `find_tag_references` (static Cross-Reference
  Audit):** run these offline, before `pack_project` → `compile_project`,
  to catch duplicate `(Cluster, IO Device, Address)` assignments,
  dangling tag references, orphan Variable Tags, broken
  Cluster/IO Device/Alarm Category/Equipment links, missing startup
  pages, and missing/circular Includes. `find_tag_references` traces
  one tag across the DBF tables and `.ci` Cicode Files (comments and
  string literals never false-trigger); Graphics Page scanning is
  opt-in (`include_graphics_pages: true`, or pass `graphics_pages: ["Overview"]`
  to scope scanning to your authored pages and skip unmodified starter templates).
- **`export_project_archive` / `import_project_archive` (portable
  `.ctz`):** export a registered Project to a clean `.ctz` ZIP
  (compiled/transient artifacts excluded by default;
  `include_compiled: true` opts back in). Import always lands in a
  **brand-new Project name only** — it refuses existing Projects and
  existing folders, guards against zip-slip entry paths, and surfaces
  missing local Includes as non-blocking warnings.

## 12. V4.1 multi-protocol, redundancy & ergonomics

- **`provision_io_device` Driver Presets (10):** `memory_disk`,
  `modbus_tcp`, `opc`, `opc_ua`, `siemens_s7`, `siemens_s7_tcp`,
  `ab_controllogix`, `ab_slc`, `dnp3`, `snmp`. Presets that ride the
  `TCPIP` board (`modbus_tcp`, `ab_slc`, `dnp3`) share a **single shared `TCPIP`
  board per IO server** — reuse one board name across those devices;
  a second `TCPIP` board at address 0 fails at Runtime ("Address 0
  already used"). PLC addresses ride `unit_overrides` (OPC UA server
  URL, S7 TCP IP, S7NT connection name, SNMP `<ip> <community>`) or
  `port_overrides` (`-I<ip> -P<port> -T`) for TCPIP-board devices.
  **`S7NT` tag addresses are `DB<db>,<byte>[.<bit>]`** (e.g.
  `DB10,2`, `DB10,0.0`) — **never** `DB10,REAL4`/`DB1,INT2` (compile
  error E2014); the `DBn,REAL4`/`DBn,INT2` forms belong to
  `S7TCP` only. Protocol address mismatches are non-blocking
  `protocol_address_warning` findings (`audit_project`), so fix them
  from the audit, not from a failed compile.
- **Native vendor imports in `import_io_list`:** `format: "auto" |
  "canonical" | "l5x" | "tia_csv" | "tia_xml"` with inline
  `xml_content`, `default_unit` (target IO Device for vendor
  formats), `tag_prefix`, and `max_array_elements`. Rockwell `.L5X`
  and Siemens TIA Portal CSV/XML exports import through the same
  `dry_run` / `conflict_policy` / all-or-nothing pipeline as the
  Canonical I/O Map; unsupported types land in `skipped_rows[]`.
  TIA addresses convert per target protocol (`DB10,2` on `S7NT`,
  `DB10,REAL4` on `S7TCP`).
- **Redundant topologies:** `provision_redundant_topology` authors
  multiple **Clusters**, named Computers, Primary/Standby
  IO/Alarm/Trend/Report Server pairs, and Primary/Standby IO Device
  pairs (`PRIORITY=1`/`2`) in one guarded batch. Host-specific setup
  is `configure_computer_setup(topology_mode: "networked",
  computer_role: "server_and_client" | "control_client" |
  "view_only", local_computer / local_netaddr)` — dry-run it first:
  a Primary host emits only its own server sections, a Standby host
  only its own, and a control client emits `[Client]` only
  (`[LAN]TCPIP=1`). The standalone default is unchanged.
- **Compile/Builder/Runtime ergonomics:** after a `.ctz` import use
  `compile_project(force_full: true)` (deletes root `*.RDB` first,
  so binaries regenerate from zero; check `rdb_count > 0`).
  `select_builder_project` switches a running Graphics Builder only
  when the `ProjectSelected` readback verifies — Studio-embedded
  Builder ignores the switch and fails honestly
  (`builder_project_mismatch`); every other Builder tool stays
  fail-closed. On keyless machines only, `runtime_start(
  accept_demo_mode: true)` accepts the exact Demo Mode licence
  prompt on owned processes (default `false`, fail-closed elsewhere).
