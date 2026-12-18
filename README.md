# CitechMCP

**Model Context Protocol (MCP) server for end-to-end AVEVA Citect SCADA 2018 R2 engineering, Graphics Builder automation, live Runtime commissioning, and automated Factory Acceptance Testing (FAT).**

[![Platform](https://img.shields.io/badge/platform-Windows%20x86%20%7C%20.NET%204.8-blue)](#requirements--build)
[![SCADA](https://img.shields.io/badge/AVEVA-Citect%20SCADA%202018%20R2-0A66C2)](#requirements--build)
[![MCP Surface](https://img.shields.io/badge/MCP-66%20Tools%20%7C%207%20Guides%20%7C%205%20Prompts-10B981)](#mcp-surface-overview)
[![Protocol](https://img.shields.io/badge/transport-MCP%20stdio-6366F1)](#connecting-an-mcp-client)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)

CitechMCP gives AI coding agents safe, deterministic, programmatic control over the complete Citect SCADA lifecycle — from cloning a starter project, provisioning standalone or redundant multi-cluster topologies, ingesting Rockwell `.L5X` or Siemens TIA Portal tag lists, authoring ISA-101 HMI graphics via Citect Graphics Builder COM automation, running pre-compile static audits, packing/compiling cleanly, configuring Computer Setup, launching Runtime, and executing live closed-loop FAT suites over CtAPI.

<p align="center">
  <img src="docs/media/desalination-live-motion.gif" alt="DesalinationPlantV41 live Citect Runtime HMI built autonomously by an AI agent via CitechMCP" width="900" />
</p>

<p align="center">
  <em>Autonomous end-to-end build &amp; live commissioning of <strong>DesalinationPlantV41</strong> (Multi-Stage RO Desalination SCADA): Modbus TCP PLC, 19 tags, 4 alarms, 3 live trend pens, Cicode interlocks, ISA-101 dark HMI with animated tank fill levels, clean compile (0 errors, 186 RDBs), and 5/5 automated FAT.</em><br/>
  <strong>Watch the full timelapse demo:</strong> <a href="showcase/citechmcp-v41-desalination-neon-readme-under10mb.mp4"><code>showcase/citechmcp-v41-desalination-neon-readme-under10mb.mp4</code></a> (720p, 1m 35s, 8.5 MB)
</p>

---

## Visual Walkthrough

Every artifact below was generated and verified autonomously by an MCP agent driving CitechMCP against a real **AVEVA Citect SCADA 2018 R2** workstation and live Modbus TCP PLC simulator:

### 1. COM-Automated Graphics Builder Authoring (`Overview` HMI Page)

CitechMCP drives `CtDraw32.exe` (`GraphicsBuilder.Application`) via a dedicated 32-bit STA COM bridge, authoring ISA-101 dark cards, process piping, buttons, trend objects, and bound tank `fill_level` / color / numeric animations — then inspects every object for overlaps, clipping, contrast, and unattached pipes via **LayoutDiagnostics v2**.

![Citect Graphics Builder showing DesalinationPlantV41 Overview page](docs/media/graphics-builder-authoring.jpg)

### 2. Live Runtime Motion & Opposite-Phase Tank Fill Proof

Two live Runtime frames captured 7 seconds apart against the running Modbus TCP simulator (`127.0.0.1:1529`) showing `Feed Tank T-101` filling (`34.0% → 78.9%`), `Product Tank T-201` drawing down (`84.4% → 27.7%`), live KPI readouts ticking, and 3-pen process trends updating continuously:

| Live Runtime — `T = 0s` (`T-101: 34.0%`, `T-201: 84.4%`) | Live Runtime — `T + 7s` (`T-101: 78.9%`, `T-201: 27.7%`) |
| :---: | :---: |
| ![DesalinationPlantV41 Runtime T1](docs/media/desalination-hmi-live-t1.jpg) | ![DesalinationPlantV41 Runtime T2](docs/media/desalination-hmi-live-t2.jpg) |

### 3. Automated Commissioning & Factory Acceptance Testing (FAT)

After compiling (`0` errors, `186` RDBs) and applying Computer Setup, the agent boots Citect Runtime, verifies live PLC tag reads/writes, triggers and acknowledges alarms, queries historical trend samples, and runs `runtime_run_fat` (`5/5` scenarios passed in `67 ms`, emitting Markdown + JSON commissioning reports):

![Agent final commissioning summary showing 0 errors and 5/5 FAT pass](docs/media/agent-commissioning-summary.jpg)

---

## Key Capabilities

- **Project Lifecycle & Starter Clones** — Discover local Citect installations automatically, inspect projects and include chains, list starter styles (`SA_Style_1_MultiRes`, `Tab_Style_Include`, etc.), create new projects from vetted starters, and manage `INCLUDE.DBF`.
- **Standalone & Redundant Multi-Cluster Topologies** — Provision single-node standalone topologies or primary/standby redundant clusters (I/O, Alarm, Trend, and Report servers) plus networked `configure_computer_setup` profiles.
- **10 Verified Multi-Protocol I/O Presets + Raw Driver Mode** — One-call board/port/I/O device provisioning for `memory_disk`, `modbus_tcp`, `opc`, `opc_ua`, `siemens_s7`, `siemens_s7_tcp`, `ab_controllogix`, `ab_slc`, `dnp3`, and `snmp` (plus `raw` mode for any installed Citect driver), backed by non-blocking protocol address validation.
- **Native Vendor PLC Tag Ingestion** — Bulk-import I/O lists via `import_io_list` with auto-detection across canonical JSON/CSV, **Rockwell Studio 5000 `.L5X`**, and **Siemens TIA Portal CSV/XML** exports (with dry-run preview before writing).
- **Full Configuration Database & Cicode Authoring** — Query, bulk-upsert, and delete variable tags, equipment hierarchies, alarm categories, analog/digital/advanced alarms, periodic/event trends, `citect.ini` project parameters, raw DBF tables, and `.ci` Cicode files.
- **Pre-Compile Static Audit, Tag Cross-Referencing & `.ctz` Portability** — Detect missing tags, dangling references, protocol address issues, and graphics bindings before compiling (`audit_project`, `find_tag_references`), and export/import portable `.ctz` archives with automatic `.NDX` index rebuilding.
- **ISA-101 Graphics Builder Automation & Visual QA** — Search/inspect Genie libraries, create/copy/mutate pages in batches, bind animations (`fill_level`, `fill_color`, `display_value`, `touch_command`, trends, symbols), inspect layout diagnostics, and render high-resolution previews (`preview_graphics_page`).
- **Live Runtime Commissioning & Automated FAT** — Start/stop Runtime cleanly (including keyless `accept_demo_mode: true` handling), read/write tags, invoke Cicode functions, query/ack/disable live alarms, read historical trend data, capture live Runtime screenshots, and execute declarative multi-step FAT suites (`runtime_run_fat`).

---

## Architecture & Safety Guardrails

CitechMCP runs as a **single 32-bit (`x86`) `.NET Framework 4.8` stdio MCP server** (`CitechMcp.Server.exe`) because AVEVA Citect SCADA 2018 R2's Graphics Builder COM server (`CtDraw32.exe`) and CtAPI DLLs (`CtApi.dll`) are strictly 32-bit.

```text
MCP Client (Antigravity / Claude Desktop / Cursor / VS Code / Custom)
        │  JSON-RPC over stdio (stdout = protocol only; diagnostics -> stderr + rolling logs)
        ▼
CitechMcp.Server.exe (x86 / net48)
 ├── Core DBF & Project Engine   ──► Atomic DBF staging + vendor ReIndex.exe (.NDX) + Pack/Compile
 ├── Graphics Builder STA Bridge ──► 32-bit COM automation against CtDraw32.exe
 ├── Live Runtime CtAPI Engine   ──► Read-only by default; gated writes via --allow-runtime-writes
 └── Safety & Backup Layer       ──► External snapshots, System Project guard, Studio/Runtime lockouts
```

Built-in safety rails protect live engineering workstations:

| Guardrail | Behavior |
| :--- | :--- |
| **System Project Protection** | Built-in AVEVA/Citect system & starter projects (`System`, `Include`, `SA_Include`, `Tab_Style_Include`, etc.) are strictly read-only. |
| **Studio & Runtime Lockout** | DBF writes and `pack_project` fail fast when `CitectIDE.exe` (Studio) is open so Studio's in-memory table cache can never silently overwrite edits. |
| **Atomic DBF Staging + Auto-ReIndex** | Every DBF write stages safely, writes atomically, and rebuilds affected `.NDX` indexes via vendor `ReIndex.exe` so Studio and Compiler stay in sync. |
| **External Snapshot Backups** | Automatic pre-mutation backups stored outside the project folder with one-call `list_backups` and `restore_backup`. |
| **Fail-Closed Runtime Write Gate** | Runtime mutating/lifecycle tools (`runtime_write_tag`, `runtime_call_cicode`, `runtime_start`, `runtime_stop`, `runtime_alarm_action`, `runtime_run_fat`) are **blocked by default** unless `--allow-runtime-writes` is explicitly passed. |
| **Owned-PID Runtime Lifecycle** | `runtime_stop` and `accept_demo_mode` only act on Runtime processes owned by the current CitechMCP session — never killing unrelated operator sessions. |
| **Brand-New-Name `.ctz` Import** | `import_project_archive` refuses to overwrite existing projects and immediately rebuilds missing `.NDX` indexes on import. |

---

## MCP Surface Overview

CitechMCP exposes **66 MCP tools**, **7 built-in guide resources**, and **5 MCP prompts**, plus **5 standalone agent skills** in [`skills/`](skills/).

<details>
<summary><strong>All 66 MCP Tools (grouped by workflow)</strong></summary>

| Category | Count | Tools |
| :--- | :---: | :--- |
| **Environment & Projects** | 6 | `diagnose_environment`, `list_projects`, `inspect_project`, `create_project`, `set_project_includes`, `list_starter_styles` |
| **Topology & Multi-Protocol I/O** | 3 | `provision_standalone_topology`, `provision_redundant_topology`, `provision_io_device` |
| **Tags, Equipment, Alarms, Trends, Parameters** | 17 | `query_variable_tags`, `bulk_upsert_variable_tags`, `delete_variable_tags`, `query_equipment`, `bulk_upsert_equipment`, `delete_equipment`, `list_alarm_categories`, `upsert_alarm_categories`, `list_alarms`, `bulk_upsert_alarms`, `delete_alarms`, `list_trends`, `bulk_upsert_trends`, `delete_trends`, `list_parameters`, `bulk_upsert_parameters`, `delete_parameters` |
| **Low-Level DBF Tables** | 4 | `describe_table`, `list_records`, `upsert_record`, `delete_record` |
| **Cicode Authoring** | 4 | `list_cicode_files`, `read_cicode_file`, `write_cicode_file`, `delete_cicode_file` |
| **Build & Snapshot Backups** | 4 | `pack_project`, `compile_project`, `list_backups`, `restore_backup` |
| **Computer Setup, Portability, Audit & PLC Import** | 6 | `configure_computer_setup`, `export_project_archive`, `import_project_archive`, `find_tag_references`, `audit_project`, `import_io_list` |
| **Graphics Builder COM Automation** | 11 | `list_graphics_pages`, `list_graphics_library`, `search_graphics_library`, `inspect_genie`, `inspect_graphics_page`, `create_graphics_page`, `copy_graphics_page`, `delete_graphics_page`, `mutate_graphics_page`, `preview_graphics_page`, `select_builder_project` |
| **Live Runtime Commissioning & FAT** | 11 | `runtime_status`, `runtime_read_tags`, `runtime_capture_screenshot`, `runtime_write_tag`, `runtime_call_cicode`, `runtime_start`, `runtime_stop`, `runtime_list_alarms`, `runtime_alarm_action`, `runtime_query_trends`, `runtime_run_fat` |

</details>

<details>
<summary><strong>7 Built-In MCP Guide Resources, 5 Prompts &amp; 5 Agent Skills</strong></summary>

- **MCP Guide Resources (`citech://guides/*`):**
  - `citech://guides/hmi-design` — High-performance HMI design principles
  - `citech://guides/scada-bootstrap` — End-to-end project creation, topology, tags, alarms, trends, and compile workflow
  - `citech://guides/hmi-layout-theme` — 1920×1080 ISA-101 dark layout grid and typography standards
  - `citech://guides/pid-graphics` — Piping, vessels, pumps, valves, and animation binding patterns
  - `citech://guides/instrumentation-trends-alarms` — KPI cards, alarm banners, and multi-pen trend charts
  - `citech://guides/visual-qa` — LayoutDiagnostics v2 & preview verification checklist
  - `citech://guides/theme.json` — Machine-readable ISA-101 dark color & spacing token palette
- **MCP Prompts:** `bootstrap_scada_project`, `design_hmi_page`, `layout_grid`, `wire_pid_and_animations`, `qa_graphics_page`
- **Bundled Agent Skills ([`skills/`](skills/)):** [`citech-scada-bootstrap`](skills/citech-scada-bootstrap/SKILL.md), [`citech-hmi-layout-theme`](skills/citech-hmi-layout-theme/SKILL.md), [`citech-pid-graphics`](skills/citech-pid-graphics/SKILL.md), [`citech-instrumentation-trends-alarms`](skills/citech-instrumentation-trends-alarms/SKILL.md), [`citech-visual-qa`](skills/citech-visual-qa/SKILL.md)

</details>

---

## Requirements & Build

### Prerequisites

- **OS:** Windows 10 / 11 or Windows Server
- **SCADA:** AVEVA Citect SCADA 2018 R2 (32-bit `CtDraw32.exe`, `CtCmp32.exe`, `CtApi.dll`, `ReIndex.exe`)
- **SDK / Runtime:** [.NET 8 SDK](https://dotnet.microsoft.com/download) (pinned in [`global.json`](global.json)) + **.NET Framework 4.8 Developer Pack** (targeting `net48` on `x86`)

### Build & Run Tests

> Always pass `-p:Platform=x86` so the server matches Citect SCADA 2018 R2's 32-bit COM and CtAPI binaries.

```powershell
# Release build (recommended for MCP clients)
dotnet build src\CitechMcp.Server\CitechMcp.Server.csproj -c Release -p:Platform=x86

# Full solution build + offline unit test suite (no Citect install required for offline tests)
dotnet build CitechMcp.sln -p:Platform=x86
dotnet test CitechMcp.sln -p:Platform=x86 --no-build
```

The Release executable is built at:

```text
src\CitechMcp.Server\bin\x86\Release\net48\CitechMcp.Server.exe
```

*(Live hardware/COM integration tests marked `[LiveFact]` skip automatically unless `CITECH_LIVE_TESTS=1` is set.)*

---

## Connecting an MCP Client

CitechMCP discovers your local Citect SCADA 2018 R2 installation automatically (CLI flag → env var → Windows Registry → standard install paths).

### CLI Flags & Environment Variables

| Option | Env Var | Purpose |
| :--- | :--- | :--- |
| `--citect-home <path>` | `CITECHMCP_CITECT_HOME` | Override Citect SCADA installation directory (e.g. `C:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2`) |
| `--user-root <path>` | `CITECHMCP_USER_ROOT` | Override Citect `User` directory containing projects (ideal for isolated sandboxes) |
| `--allow-runtime-writes` | — | Opt-in flag enabling live Runtime lifecycle, tag writes, Cicode execution, alarm actions, and FAT execution |

### Antigravity CLI (`agy`)

```powershell
# Read-only Runtime mode (safe default for engineering & offline authoring)
agy mcp add citechmcp -- "C:\path\to\CitechMcp\src\CitechMcp.Server\bin\x86\Release\net48\CitechMcp.Server.exe"

# Full commissioning & automated FAT mode (explicitly opt into Runtime writes/lifecycle)
agy mcp add citechmcp -- "C:\path\to\CitechMcp\src\CitechMcp.Server\bin\x86\Release\net48\CitechMcp.Server.exe" --allow-runtime-writes
```

### Claude Desktop / Cursor (`mcpServers`)

```json
{
  "mcpServers": {
    "citechmcp": {
      "command": "C:\\path\\to\\CitechMcp\\src\\CitechMcp.Server\\bin\\x86\\Release\\net48\\CitechMcp.Server.exe",
      "args": ["--allow-runtime-writes"]
    }
  }
}
```

### VS Code (`.vscode/mcp.json`)

```json
{
  "servers": {
    "citechmcp": {
      "type": "stdio",
      "command": "C:\\path\\to\\CitechMcp\\src\\CitechMcp.Server\\bin\\x86\\Release\\net48\\CitechMcp.Server.exe",
      "args": ["--allow-runtime-writes"]
    }
  }
}
```

For additional client configuration details, smoke-test prompts, and troubleshooting (including log locations under `%LOCALAPPDATA%\CitechMcp\logs\`), see [`docs/mcp-client-setup.md`](docs/mcp-client-setup.md).

---

## Repository Structure

```text
├── src/
│   ├── CitechMcp.Core/          # DBF engine, topologies, PLC importers, audit, archive, backups, CtAPI
│   ├── CitechMcp.Graphics/      # 32-bit STA Graphics Builder COM bridge, animations, LayoutDiagnostics v2
│   └── CitechMcp.Server/        # MCP stdio host, 66 tool definitions, guides, prompts, CLI flags
├── tests/                       # Offline unit test suites + opt-in [LiveFact] integration tests
├── skills/                      # 5 modular agent skills for SCADA bootstrap, HMI design, P&ID, QA
├── examples/                    # End-to-end runnable demos (Modbus PLC simulators + HMI previews)
├── docs/
│   ├── adr/                     # 25 Architecture Decision Records (ADR-0001 through ADR-0025)
│   ├── specs/                   # Milestone specifications (V1 through V4.1)
│   ├── media/                   # Verified README screenshots & live Runtime motion GIF
│   └── mcp-client-setup.md      # Detailed client configuration & smoke-test guide
├── showcase/                    # Compact (<10 MB) README timelapse demo video
└── GLOSSARY.md                  # Domain vocabulary & Citect SCADA engineering terms
```

---

## Documentation & Examples

- **Client Setup & Smoke Test:** [`docs/mcp-client-setup.md`](docs/mcp-client-setup.md)
- **Domain Glossary:** [`GLOSSARY.md`](GLOSSARY.md)
- **Architecture Decision Records (ADRs 0001–0025):** [`docs/adr/`](docs/adr/)
- **Specifications (V1 → V4.1):** [`docs/specs/`](docs/specs/)
- **Runnable Examples & Simulators:** [`examples/`](examples/) (including [`operator-hmi-v34`](examples/operator-hmi-v34/README.md), [`steam-boiler-v32`](examples/steam-boiler-v32/README.md), [`water-plant-v32`](examples/water-plant-v32/README.md), [`reactor-anim-v31`](examples/reactor-anim-v31/README.md), [`cooling-loop-v3`](examples/cooling-loop-v3/README.md), and [`mixer-tank-demo`](examples/mixer-tank-demo/README.md))

---

## License

Released under the [MIT License](LICENSE).

