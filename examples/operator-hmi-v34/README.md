# OperatorHmiV34 — V3.4 Gold-Standard Operator-Grade HMI Showcase

The reference implementation for CitechMCP V3.4 (ISA-101 High-Performance
dark theme). Two live pages prove the ADR-0023 locked contracts end to end:
`UnitOverview` (L1) and `UnitControl` (L2/L3 faceplate) for
**Area 02 — Condensate & Feedwater Unit**, built entirely through MCP tool
calls against a real Citect SCADA 2018 R2 project (`OperatorHmiV34`) driven
by a stdlib Modbus TCP PLC simulator on `127.0.0.1:1516`.

![Builder preview](builder-preview.png)

![Runtime state 1 — quiet normal](runtime-state1-normal.png)

![Runtime state 2 — active run + P1 alarm](runtime-state2-alarm.png)

## Files

| File | What it is |
|---|---|
| `plc_simulator.py` | Stdlib Modbus TCP PLC (Unit 1, CDAB REALs + coils). `--mode live\|scripted`, `--scenario standby\|running`, `--self-test` (ephemeral CDAB/FC checks, exits 0 on `SELF-TEST PASS`). Signal map: coils `00001` pump actual, `00002` P1 alarm, `00003` pump commanded; REALs `40011` level %, `40013` header pressure, `40015` setpoint (all 0–100). |
| `drive_operator_hmi_v34.py` | Idempotent MCP stdio driver: builds `OperatorHmiV34` (SA starter, topology, Modbus IO device, tags, alarms, trends, interlocked Cicode), creates both pages from `standard.blank`, authors each in ONE atomic `mutate_graphics_page` batch, asserts zero-defect `LayoutDiagnostics v2`, previews, compiles (0 errors), configures startup, then proves live Runtime State 1 → State 2 with exact pixel proofs (pointer centroid, trend pens, banner, tank). Stops Runtime + simulator cleanly. |
| `overview-batch.json` | The exact `mutate_graphics_page` JSON recipe for the golden Overview page — copy/adjust it directly. |
| `builder-preview.png` | Uncropped `clipboard_full` 1920×1080 Builder preview of `UnitOverview`. |
| `runtime-state1-normal.png` | Runtime 1536×864 (125% DPI) State 1 Quiet Normal: banner `NO ACTIVE ALARMS`, pointer at PV 42, tank 38%, trend pens plotting. |
| `runtime-state2-alarm.png` | Runtime State 2 Active Run + High Alarm: banner `P1 [!] HIGH HEADER PRESSURE — ACK` on `#DC2626`, pointer at PV 86 (+188px), tank 76.5%, `PERMISSIVE` → `RUNNING — START INHIBITED`. |

## Run it

```powershell
dotnet build CitechMcp.sln -p:Platform=x86
python examples\operator-hmi-v34\plc_simulator.py --self-test
python examples\operator-hmi-v34\drive_operator_hmi_v34.py
```

Requires Citect Studio/Builder/Runtime closed (the driver refuses to run
otherwise) and port 1516 free. The unrelated pump simulator on `:1504` is
never touched. Transient outputs (`driver-result.json`, `*.log`) are
written next to the driver — delete them before committing.

## Design contract (what to copy)

- **Canvas:** clean `1920×1080` from `template_name: "standard.blank"` +
  `set_page_properties(width: 1920, height: 1080, background_color: "#0F172A")`
  — zero 150 px SA header band (ADR-0023 Probe 3).
- **Shell:** 72 px Header Bar (title, ISA-18.2 alarm banner, scan readout,
  flat `OVERVIEW | UNIT CONTROL | TRENDS` tabs), 56 px Footer Bar
  (`COMMS: GOOD`, `PRIVILEGE: L2 OPERATOR`, equipment summary, nav hint),
  body `y=112..984`, exact 8 px/24 px grid `x=24..1896`.
- **Theme:** only `isa101_dark` tokens from `citech://guides/theme.json`
  (`#0F172A/#1E293B/#334155/#475569/#E2E8F0/#0E7490/#2563EB/#DC2626/#F59E0B/
  #38BDF8/#C084FC/#F8FAFC/#94A3B8`). Flat cards (no `effect_3d`, no gradients).
  Quiet normal state: stopped `#475569`, running lamp `#E2E8F0`, fluid
  `#0E7490`. Diagnostics: `off_palette_colors == []`, `contrast_issues == []`.
- **Runs:** `place_polygon(closed: false)` PolyLineV2 (`#0E7490`, lw 4) touching
  pump/tank edges — static `Pipe` renders black (Probe 2). Symbols use
  `anchor: "top_left"`; note the Set bbox lands ~61 px below the requested y
  (native frame offset), so the driver requests `y=155` to land the pump top
  at 216. Open polylines, the Symbol Set, and the Trend object all carry
  explicit theme fill/line colours — their `#000000` defaults are off-palette.
- **Instruments:** `MovementHorizontal` sliding pointer (muted bar + `#475569`
  normal zone + `#F59E0B` SP tick + `#F8FAFC` triangle) with PV/SP/deviation
  readouts; full-width trend (`fit_width: true`, samples 120) on TREND.DBF
  pens `Tr_V34_Level #38BDF8` / `Tr_V34_Pressure #C084FC` with Y labels,
  time-span label and in-card legend.
- **Safe controls:** separate flat **START PUMP** (`#2563EB`) / **STOP PUMP**
  (`#334155`) buttons (never TOGGLE), `access` privilege `"2"`, Cicode
  interlock (`OperatorPump.ci`: level < 90 % and not-running permissive),
  permissive indicator, commanded-vs-actual feedback. No `access.disable`
  block: at Runtime the grayed disable style renders both buttons as hatched
  light-grey Win32 boxes on the dark canvas (proven live, driver run 5).

## Honest Builder-vs-Runtime notes

- Builder shows `###.#` placeholders, the pointer parked at 0, the tank full,
  and a placeholder sine weave inside the Trend Object. All of these resolve
  only at Runtime (see the two Runtime screenshots) — judge instruments at
  Runtime, per `citech://guides/visual-qa`.
- Inspecting in the same Builder session that just mutated can return every
  Ex colour as `#000000` (read-lane artifact on dozens of ANs). The driver
  detects that signature, recycles the session once, and re-inspects the
  saved page — where diagnostics are fully clean.
- The P1 banner is steady red in State 2 (no unack flash demo); the footer
  data-quality badge is static `COMMS: GOOD` because comms stay good in the
  scripted proof.
