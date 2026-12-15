# CitechMCP

A local Windows MCP server for full-project automation, Graphics Builder authoring, and dev-safe Runtime verification in Citect SCADA 2018.

## Language

### Core & Boundaries

**CitechMCP**:
The unified local MCP server exposing **Project Engineering**, **Graphics**, and **Runtime** automation for Citect SCADA 2018.
_Avoid_: Citect server, plugin, bridge

**Project**:
A Citect SCADA 2018 configuration directory registered in the installation's project registry, containing configuration tables, **Cicode Files**, **Graphics Pages**, and **Include** references.
_Avoid_: Solution, workspace, database

**Include**:
A referenced **Project** whose configuration tables, **Cicode Files**, **Templates**, **Genies**, and **Symbols** are inherited by a parent **Project** at design time and compile time.
_Avoid_: Dependency, library project, sub-project

**Starter Project**:
An existing base **Project** or archive cloned to bootstrap a new **Project** with valid Citect SCADA 2018 table schemas and default **Includes**.
_Avoid_: Boilerplate, scaffold, seed folder

**Starter Style**:
A Citect SCADA 2018 UI architecture defined by a **Starter Project** and its standard **Includes** (such as Situational Awareness, Tab Style, or Classic) that supplies built-in **Templates**, **Genies**, **Symbols**, and Cicode functions.
_Avoid_: Theme, skin, boilerplate

**System Project**:
A built-in Citect SCADA 2018 **Project** (such as `System`, `Include`, `Tab_Style_Include`, or `SA_Include`) that is readable across the **Include** chain and strictly protected against writes.
_Avoid_: Built-in library, default include

**Studio Lockout**:
The safety rule that blocks configuration-table, **Cicode File**, and **Computer Setup** writes whenever Citect Studio is running to prevent file locks or silent in-memory overwrites.
_Avoid_: IDE lock, Studio check

**Runtime Lockout**:
The safety rule that blocks configuration-table, **Cicode File**, and **Computer Setup** writes whenever **Runtime** is running to prevent live file contention or inconsistent runtime state.
_Avoid_: Live lock, runtime block

**Snapshot Backup**:
A timestamped copy of affected configuration tables, **Cicode Files**, **Graphics Pages**, or runtime configuration files stored outside the **Project** directory immediately before a write, restorable on rollback.
_Avoid_: Undo file, shadow copy, temp backup

**Guide Resource**:
A built-in read-only MCP markdown resource (`citech://guides/*`) embedded in **CitechMCP** that delivers task-scoped SCADA engineering, visual design, or QA guidance alongside optional per-**Project** `hmi-guidelines.md` overrides.
_Avoid_: Prompt doc, wiki page, help blob

### Project Engineering

**Topology**:
The hierarchy of **Cluster**, **Computer**, **Server**, **Board**, **Port**, and **IO Device** records required for a **Project** to communicate and compile.
_Avoid_: Network config, comms setup, hardware tree

**Cluster**:
A logical grouping of Citect **Servers** that share a common runtime namespace within a **Project**.
_Avoid_: Node group, site

**Computer**:
A host-machine identity in **Topology** on which **Servers** run.
_Avoid_: Server, node

**Server**:
A Citect runtime role (IO, Alarm, Trend, or Report) running on a **Computer** within a **Cluster**. Alarm, Trend, and Report servers hold their own configuration records.
_Avoid_: Node, service, runtime host, computer

**Board**:
A communications board or driver endpoint belonging to a **Computer**, to which **Ports** attach.
_Avoid_: Card, adapter

**Port**:
A communications port belonging to a **Board** on a **Computer**, to which **IO Devices** attach.
_Avoid_: Channel, socket

**IO Device**:
A configured PLC, simulator, or memory data source attached to a **Port** on a **Computer** that supplies values for **Variable Tags**.
_Avoid_: Unit, PLC, device, driver instance

**Driver Preset**:
A researched, `CtCmp32`-verified bundle of default **Board**, **Port**, and **IO Device** field values used by `provision_io_device` (such as `memory_disk`, `modbus_tcp`, `opc`, `opc_ua`, `siemens_s7`, `siemens_s7_tcp`, `ab_controllogix`, `ab_slc`, `dnp3`, or `snmp`).
_Avoid_: Driver template, protocol profile, PLC preset

**Redundant Topology**:
A **Topology** authored by `provision_redundant_topology` containing Primary and Standby **Server** pairs (and optionally multiple **Clusters** and Primary/Standby **IO Devices**) bound across distinct **Computer** `NETADDR` endpoints.
_Avoid_: HA cluster, failover setup, distributed layout

**Variable Tag**:
A named data point in a **Project** mapped to an **IO Device** address and optionally linked to an **Equipment** instance and item.
_Avoid_: Point, signal, PLC tag, variable

**Equipment**:
A hierarchical asset instance (for example, `Plant.Area1.Pump01`) used to organize **Variable Tags** and operational context.
_Avoid_: Asset, object, equipment type

**Alarm**:
A configured Digital, Analog, or Advanced alarm record in a **Project** linked to a **Cluster**, an **Alarm Category**, and one or more **Variable Tags** or expressions.
_Avoid_: Alert, event rule, trip point

**Alarm Category**:
A configuration record defining priority, display, logging, and action behavior shared by **Alarms** assigned to it.
_Avoid_: Alarm group, severity class, alarm level

**Trend Tag**:
A configured historical sampling record in a **Project** linked to a **Cluster** and a **Variable Tag** or Cicode expression.
_Avoid_: Historian tag, chart series, log tag

**Cicode File**:
A `.ci` source file stored in a **Project** directory containing Cicode functions compiled alongside configuration tables.
_Avoid_: Script file, macro, code module

**Project Parameter**:
A section/name/value configuration entry stored in a **Project**'s `param.dbf` (such as `[Page]Startup`) that compiles into the **Project** and travels with it across machines.
_Avoid_: INI setting, global config, app setting

**Pack**:
The maintenance operation that physically removes logically deleted records from a **Project**'s configuration tables and rebuilds clean indexes.
_Avoid_: Compact, vacuum, reindex

**Compile Diagnostic**:
A structured error or warning produced by compiling a **Project**, identifying the offending table or **Cicode File**, record or line, field, code, and message.
_Avoid_: Build log, compiler output

**Force Full Compile**:
An explicit `compile_project(force_full: true)` pass that clears stale incremental compile state so `CtCmp32` regenerates complete `.RDB` binaries and marks the **Project** compiled cleanly (including after `.ctz` archive import).
_Avoid_: Clean build, hard rebuild, nuke compile

**Canonical I/O Map**:
A structured JSON or CSV register-to-tag specification ingested by `import_io_list` to strictly pre-validate and bulk-provision **Variable Tags** alongside optional **Alarms** and **Trend Tags** (with `dry_run` preview and configurable conflict handling).
_Avoid_: Tag sheet, Excel dump, PLC export

**Vendor PLC Export**:
A native PLC IDE tag export—such as Rockwell Studio 5000 `.L5X` XML or Siemens TIA Portal tag CSV/XML—parsed offline by `import_io_list` (`format: "l5x" | "tia_csv" | "tia_xml" | "auto"`) into validated Citect **Variable Tags**, **Alarms**, and **Trend Tags**.
_Avoid_: PLC dump, raw export, vendor sheet

**Cross-Reference Audit**:
An offline static integrity scan (`find_tag_references`, `audit_project`) across DBF tables, **Cicode Files**, and optionally **Graphics Pages** that traces tag usage and detects duplicate PLC addresses, dangling references, orphan tags, and broken topology or **Include** links before compile.
_Avoid_: Linter, grep scan, static checker

**Project Archive (`.ctz`)**:
A portable Citect SCADA ZIP archive of a **Project** directory exported by `export_project_archive` and restored into a brand-new **Project** by `import_project_archive`.
_Avoid_: Backup zip, bundle, package file

### Graphics

**Graphics Page**:
A binary HMI screen file belonging to a **Project**, authored and compiled through Graphics Builder.
_Avoid_: Screen, canvas, view, display

**Genie**:
A reusable parameterized graphic object placed on a **Graphics Page** and bound to **Variable Tags** or **Equipment** via substitution fields.
_Avoid_: Widget, component, faceplate, symbol

**Super Genie**:
A page-based library object (library type 2, stored in `.ctm` Super Genie library files) that a **Graphics Page** is based on and that binds values through page associations rather than **Genie** substitution fields.
_Avoid_: Genie, template, faceplate

**Template**:
A template file holding a standard page layout that a **Graphics Page** inherits. A **Template** is not itself a Graphics Page.
_Avoid_: Master page, layout, base page

**Symbol**:
A fixed library graphic placed on a **Graphics Page**, catalogued by type and library. Unlike a **Genie**, a **Symbol** takes no substitution parameters.
_Avoid_: Genie, widget

**Symbol Set**:
A multi-state object placed on a **Graphics Page** that switches between library **Symbols** at **Runtime** based on **Variable Tags** or Cicode expressions, including animated frame sequences.
_Avoid_: Sprite sheet, state icon, multi-symbol

**Primitive**:
A basic native graphic object placed directly on a **Graphics Page**, belonging to no library file.
_Avoid_: Shape, drawing object

**Group**:
A composite object on a **Graphics Page** formed by combining multiple selected objects under a single **AN (Animation Number)** so they move, layer, and transform together.
_Avoid_: Container, frame, cluster

**Trend Object**:
A live scrolling chart widget placed on a **Graphics Page** that plots up to eight **Trend Tags** or Cicode expressions as coloured pens at **Runtime** (distinct from a **Trend Tag** configuration record).
_Avoid_: Graph widget, historian chart, line plot

**Animation**:
A **Runtime**-evaluated dynamic binding on a **Graphics Page** object—such as fill colour, flashing, fill level, state text, movement, scaling, rotation, slider control, or visibility—driven by **Variable Tags** or Cicode expressions.
_Avoid_: Transition, keyframe, effect

**AN (Animation Number)**:
The stable numeric identifier assigned by Graphics Builder to an object placed on a **Graphics Page**, used as the stateless handle for edits.
_Avoid_: Object ID, selection handle, cursor

**Layout Diagnostics**:
Deterministic geometry and visual-quality checks returned by `inspect_graphics_page` from placed object bounds, colours, and **Graphics Page** dimensions—reporting occupancy-grid coverage, per-card emptiness, out-of-bounds/clipped objects, foreground object overlaps, unattached pipe endpoints, off-palette colours, and WCAG contrast violations without extra Graphics Builder calls.
_Avoid_: Linter output, screenshot diff, QA score

**Theme Palette**:
A machine-readable named set of colour, surface, status, and alarm-priority tokens (`theme.json`, such as `isa101_dark`, `isa101_light`, or `vivid_dark`) shared by **Guide Resources**, **Skill Packs**, and **Layout Diagnostics** so authored **Graphics Pages** remain visually consistent and WCAG-legible.
_Avoid_: Color scheme, stylesheet, CSS

**Design Acceptance Rubric**:
The 10-criterion, 20-point independent visual QA checklist (0–2 per criterion, ship threshold `>= 16/20` with zero `0`s) used by `qa_graphics_page` and independent visual reviewers to verify operator-grade HMI quality beyond mechanical compile/plumbing checks.
_Avoid_: Vibe check, smoke test, visual pass

### Runtime

**Runtime**:
The live Citect SCADA execution engine running the active compiled **Project** to evaluate **Variable Tags**, **Alarms**, **Trend Tags**, and **Cicode Files**.
_Avoid_: Player, simulator, live mode

**Computer Setup**:
The machine-local **Runtime** configuration in `Citect.ini` that binds a workstation's host role, active **Project**, **Cluster**, and **Servers** so **Runtime** can start cleanly.
_Avoid_: Setup wizard, machine profile, INI hack

**Networked Computer Setup**:
The opt-in `configure_computer_setup(topology_mode: "networked")` mode (extending ADR-0018) that writes `[LAN]TCPIP=1`, multi-**Cluster** client bindings, `ComputerRole` (`0`/`1`/`2`), and only the Primary/Standby **Server** sections matching the local host's `NETADDR`.
_Avoid_: Multi-node wizard, distributed INI mode

**Runtime Write Gate**:
The explicit server opt-in safety control that defaults **Runtime** tools to read-only inspection and blocks live **Variable Tag** writes, **Alarm** control actions, and mutating **FAT Suite** steps unless explicitly enabled at startup.
_Avoid_: Safety toggle, write mode, prod lock

**FAT Suite**:
A stateless, declarative Factory Acceptance Test specification executed by `runtime_run_fat` against live **Runtime**—combining tag/alarm/trend assertions, optional gated writes/actions, automatic `finally` tag restoration, and optional out-of-**Project** JSON/Markdown reporting.
_Avoid_: Smoke test, test script, live macro
