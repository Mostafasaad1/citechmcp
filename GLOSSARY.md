# CitechMCP

A local Windows MCP server for full-project automation and Graphics Builder authoring in Citect SCADA 2018.

## Language

### Core & Boundaries

**CitechMCP**:
The unified local MCP server exposing both **Project Engineering** and **Graphics** automation for Citect SCADA 2018.
_Avoid_: Citect server, plugin, bridge

**Project**:
A Citect SCADA 2018 configuration directory registered in the installation's project registry, containing configuration tables, graphics pages, and **Include** references.
_Avoid_: Solution, workspace, database

**Include**:
A referenced **Project** whose configuration tables, **Templates**, **Genies**, and **Symbols** are inherited by a parent **Project** at design time and compile time.
_Avoid_: Dependency, library project, sub-project

**Starter Project**:
An existing base **Project** or archive cloned to bootstrap a new **Project** with valid Citect SCADA 2018 table schemas and default **Includes**.
_Avoid_: Boilerplate, scaffold, seed folder

**System Project**:
A built-in Citect SCADA 2018 **Project** (such as `System`, `Include`, `Tab_Style_Include`, or `SA_Include`) that is readable across the **Include** chain and strictly protected against writes.
_Avoid_: Built-in library, default include

**Studio Lockout**:
The safety rule that blocks configuration-table writes whenever Citect Studio is running to prevent file locks or silent in-memory overwrites.
_Avoid_: IDE lock, Studio check

**Snapshot Backup**:
A timestamped copy of affected configuration tables or **Graphics Pages** stored outside the **Project** directory immediately before a write, restorable on rollback.
_Avoid_: Undo file, shadow copy, temp backup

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

**Variable Tag**:
A named data point in a **Project** mapped to an **IO Device** address and optionally linked to an **Equipment** instance and item.
_Avoid_: Point, signal, PLC tag, variable

**Equipment**:
A hierarchical asset instance (for example, `Plant.Area1.Pump01`) used to organize **Variable Tags** and operational context.
_Avoid_: Asset, object, equipment type

**Pack**:
The maintenance operation that physically removes logically deleted records from a **Project**'s configuration tables and rebuilds clean indexes.
_Avoid_: Compact, vacuum, reindex

**Compile Diagnostic**:
A structured error or warning produced by compiling a **Project**, identifying the offending table, record, field, code, and message.
_Avoid_: Build log, compiler output

### Graphics

**Graphics Page**:
A binary HMI screen file belonging to a **Project**, authored and compiled through Graphics Builder.
_Avoid_: Screen, canvas, view, display

**Genie**:
A reusable parameterized graphic object placed on a **Graphics Page** and bound to **Variable Tags** or **Equipment** via substitution fields.
_Avoid_: Widget, component, faceplate, symbol

**Super Genie**:
A page-based library object (library type 2, stored in `.ctm` Super Genie library files) that a **Graphics Page** is based on and that binds values through page associations rather than **Genie** substitution fields. Placing Super Genies is out of V1 (see ADR 0007).
_Avoid_: Genie, template, faceplate

**Template**:
A template file holding a standard page layout that a **Graphics Page** inherits. A **Template** is not itself a Graphics Page.
_Avoid_: Master page, layout, base page

**Symbol**:
A fixed library graphic placed on a **Graphics Page**, catalogued by type and library. Unlike a **Genie**, a **Symbol** takes no substitution parameters.
_Avoid_: Genie, widget

**Primitive**:
A basic native graphic object placed directly on a **Graphics Page**, belonging to no library file.
_Avoid_: Shape, drawing object

**AN (Animation Number)**:
The stable numeric identifier assigned by Graphics Builder to an object placed on a **Graphics Page**, used as the stateless handle for edits.
_Avoid_: Object ID, selection handle, cursor
