---
name: citech-scada-bootstrap
description: Use when starting or rewiring a Citect SCADA Project (create_project, Cluster1 topology, MODNET30/CDAB PLC wiring, Equipment/Variable Tags, Trend Tags, startup page) and you need the exact step sequence, address rules and copy-paste calls.
---

# Playbook: Bootstrap a Citect SCADA Project

Canonical reference: `citech://guides/scada-bootstrap` · Palette:
`citech://guides/theme.json` · Index: `citech://guides/hmi-design` ·
Golden showcase: `examples/operator-hmi-v34/`

This skill is procedural. For the full reference prose read the guide
above; here is the order to run the tools, the traps to avoid, and
recipes you can paste.

## Workflow (step-by-step)

1. `diagnose_environment` — confirm Citect home/user root; **Studio
   must be closed** before any write (Studio Lockout).
2. `list_starter_styles`, then `create_project` with the user's chosen
   style (`situational_awareness` default; `tab_style` only when the
   customer standard demands it). Never hand-copy a vendor directory.
3. Declare standalone topology `Cluster1`: IO Server, Alarm Server,
   Trend Server, Report Server — **name every computer** (unnamed
   servers compile but never start). Verify with `describe_table` /
   `list_records`.
4. Wire PLC: **MODNET30** is the Citect Modbus TCP protocol driver;
   **CDAB** is the 32-bit float word-order convention (swapped-word
   float32 order) — not a device. Set byte order explicitly and verify
   one known register pair. Addresses: `00001` discrete; **`40001` is
   the first holding register** (e.g. `40003`); register 11 is written
   40011 (note it in a comment, never as the base).
5. Equipment hierarchy → Variable Tags (`VARIABLE.DBF`) → Alarm
   Categories/Alarms → `TREND.DBF` Trend Tags `Tr_<Signal>` with
   `EXPR` = Variable Tag → Cicode Files (`Pump01_Start`/`Pump01_Stop`).
6. Remember `PGBUTTON.FONT`: logical `fonts.DBF` names only
   (`SA_Button`) — OS face names fail compile `E2026`.
7. Startup page: `create_graphics_page(set_as_startup: true)`
   (Studio **and** Runtime closed) or `bulk_upsert_parameters`
   `Page/Startup` + `MultiMonitors/StartupPageScreen1`.
8. For dark themes create the page from `standard.blank`
   (`PageNew("Include","Standard","blank",2,true,true)`) +
   `set_page_properties(width: 1920, height: 1080, background_color: "#0F172A")`
   — zero 150px SA band. Pair `isa101_light` with
   `situational_awareness.blank@-HD1080`.
9. `pack_project` (all 19 `pg*.dbf` tables auto-reindexed) →
   `compile_project` to **0 errors** → `configure_computer_setup`.
10. Hand off to `citech-visual-qa` skill / `citech://guides/visual-qa`.

### V4.0 engineering steps — import, audit, archive

11. **Bulk PLC onboarding:** `import_io_list(rows/csv_content/file_path, dry_run: true)`
    previews the Canonical I/O Map diff (read-only, safe while Studio
    or Runtime is open); then import live with `conflict_policy`
    `upsert` (default), `skip`, or `fail`. Rows pre-validate 100%
    before any write — a bad row refuses the whole batch, never a
    partial import of Variable Tags + generated Alarms/Trend Tags.
12. **Pre-compile static audit:** `audit_project` + `find_tag_references`
    catch duplicate `(Cluster, IO Device, Address)`, dangling/orphan
    tags, broken Cluster/IO Device/Alarm Category/Equipment links,
    missing startup pages, and broken Includes offline — fix findings
    before `pack_project` → `compile_project`, not after a failed compile.
    To scan authored Graphics Pages without opening dozens of unmodified
    starter templates, pass `graphics_pages: ["Overview"]`.
13. **Portability:** `export_project_archive` writes a clean `.ctz`
    (compiled artifacts excluded by default); `import_project_archive`
    restores into a **brand-new Project name only** (never overwrites)
    with zip-slip guards and non-blocking missing-Include warnings.

### V4.1 engineering steps — multi-protocol, redundant, ergonomics

14. **Multi-protocol wiring:** `provision_io_device(preset: ...)`
    with one of `memory_disk`, `modbus_tcp`, `opc`, `opc_ua`,
    `siemens_s7`, `siemens_s7_tcp`, `ab_controllogix`, `ab_slc`,
    `dnp3`, `snmp`. Share ONE `TCPIP` board per IO server across
    `modbus_tcp`/`ab_slc`/`dnp3` (same `board_name`) — a second `TCPIP` address-0
    board fails at Runtime. `S7NT` addresses are `DB<db>,<byte>`
    (`DB10,2`), never `DB10,REAL4` (that form is `S7TCP` only);
    treat `protocol_address_warning` audit findings as fix-first.
15. **Vendor PLC onboarding:** `import_io_list(format: "l5x" |
    "tia_csv" | "tia_xml" | "auto", xml_content/csv_content,
    default_unit: "<IO Device>", dry_run: true)` previews Rockwell
    `.L5X` / Siemens TIA exports with `skipped_rows[]` for
    unsupported types; import live only after the preview.
16. **Redundant plants:** `provision_redundant_topology` (Clusters,
    Computers, Primary/Standby server + IO Device pairs), then
    per-host `configure_computer_setup(topology_mode: "networked",
    computer_role: ..., local_computer: ..., dry_run: true)` —
    Primary host sections only on the Primary host, Standby only on
    Standby, `[Client]ComputerRole=1` + no server sections on a
    control client. Standalone remains the default.
17. **Keyless/CI loops:** `compile_project(force_full: true)` after
    `.ctz` import (assert `rdb_count > 0`); `select_builder_project`
    only when readback verifies (expect honest
    `builder_project_mismatch` in Studio-embedded Builder);
    `runtime_start(accept_demo_mode: true)` only on keyless dev
    machines (fail-closed default `false`).

### Copy-paste recipe — clean dark startup page shell

```json
{
  "tool": "mutate_graphics_page",
  "arguments": {
    "project_name": "<Project>",
    "page_name": "Overview",
    "operations": [
      { "op": "set_page_properties", "properties": { "width": 1920, "height": 1080, "background_color": "#0F172A", "title": "Overview" } },
      { "op": "place_primitive", "ref": "header_bar", "primitive_type": "rectangle", "x": 24, "y": 24, "width": 1872, "height": 72, "properties": { "fill_color": "#1E293B", "line_color": "#334155" } },
      { "op": "place_primitive", "ref": "footer_bar", "primitive_type": "rectangle", "x": 24, "y": 1000, "width": 1872, "height": 56, "properties": { "fill_color": "#1E293B", "line_color": "#334155" } }
    ]
  }
}
```

Create that page with `template_name: "standard.blank"` first (guide
§9 dark-page contract), then apply the batch above.

## Decision Tree — If you see X, do Y

- **If you see** `studio_running` on a write → **do** close Studio (and
  Runtime for `param.dbf` writes) and retry; never work around Lockout.
- **If you see** tag values are byte-swapped garbage at Runtime →
  **do** re-check CDAB word order against one known register pair
  before bulk-creating tags; the compile will not catch it.
- **If you see** a trend pen rendering blank → **do** check the pen
  names a `TREND.DBF` Trend Tag (`Tr_*`), not the Variable Tag.
- **If you see** `E2026 Invalid font name` → **do** replace OS face
  names on buttons with a `fonts.DBF` logical name (`SA_Button`).
- **If you see** a 150px empty band atop a dark page → **do** recreate
  from `standard.blank` + SetEx(1920,1080,`#0F172A`) + PageSave.
- **If you see** `duplicate_io_address` / dangling findings from
  `audit_project` → **do** fix the named tags/links and re-audit
  before compiling; trace any tag with `find_tag_references` first.
- **If you see** `import_project_archive` refusing a name → **do**
  import under a brand-new Project name; existing Projects are never
  overwritten by archive import.
- **If you see** a `protocol_address_warning` (or compile E2014) on
  an S7NT tag → **do** rewrite `DB1,INT2`-style addresses to the
  `DB<db>,<byte>` form (`DB10,2`); `DB10,REAL4` is valid only on
  `S7TCP`.
- **If you see** "Address 0 already used" at Runtime → **do** merge
  the `TCPIP`-board devices (`ab_slc`/`dnp3`) onto one shared board
  per IO server; never mint a second `TCPIP`/0 board.
- **If you see** `builder_project_mismatch` from
  `select_builder_project` → **do** accept it as the honest
  Studio-embedded verdict (readback never moved); do not retry as a
  silent switch inside other Builder tools.

## Anti-Pattern Table (Bad vs Good)

| BAD — anti-pattern | Why it fails | GOOD — do this instead |
|---|---|---|
| BAD: off-by-ten base register (register 11 treated as register 1) | `40001` is register 1; every analogue tag lands 10 registers off | Address from `40001`/`40003`; note register 11 (40011) explicitly |
| BAD: "CDAB device/protocol" wiring | CDAB is a float32 word order, not a driver — device never polls | MODNET30 driver + CDAB word order on the I/O device |
| BAD: raw OS font names on native buttons | `E2026` at compile | `PGBUTTON.FONT` logical name `SA_Button` from `fonts.DBF` |
| BAD: dark page from `situational_awareness.blank@-HD1080` | 150px empty light SA band wastes the header | `standard.blank` + `#0F172A` SetEx; SA template only for `isa101_light` |
| BAD: unnamed Cluster1 servers | Compile passes, Runtime servers never start | Name IO/Alarm/Trend/Report computers explicitly |
| BAD: live `import_io_list` with no `dry_run` preview | Typoed rows land half-checked; conflicts discovered after writes | `import_io_list(dry_run: true)` first, then live import with an explicit `conflict_policy` |
| BAD: `import_project_archive` over an existing Project name | Destructive overwrite of active engineering work | Brand-new Project name only; export clean `.ctz` first, fix audit findings before compile |
| BAD: `DB10,REAL4` address on an `S7NT` device | Compile E2014; `S7NT` takes `DB<db>,<byte>` only | `DB10,2` on `S7NT`; `DB10,REAL4` only on `S7TCP` |
| BAD: one `TCPIP` board per device on one IO server | Second address-0 board: "Address 0 already used" at Runtime | One shared `TCPIP` board_name for `ab_slc` + `dnp3` |
| BAD: `runtime_start(accept_demo_mode: true)` on licensed stations | Masks a broken dongle/licence server as Demo Mode | Opt in only on keyless dev/CI; default stays fail-closed |

See the golden layout in `examples/operator-hmi-v34/` for the target
shape of a bootstrapped Project's startup page.
