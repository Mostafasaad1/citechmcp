# WaterPlantV32 — Live V3.2 Modern Dark-Theme SCADA Showcase

A live Situational Awareness Citect SCADA project (`WaterPlantV32`,
**Water Treatment & Booster Pump Station**) built entirely through
CitechMCP (`CitechMcp.Server.exe`, 55 tools) JSON-RPC stdio calls — no
direct DBF or `citect.ini` edits. The project lives in your real
workstation workspace:

```
D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User\WaterPlantV32
```

It is registered in `MASTER.DBF`, compiled clean (0 ERROR/FATAL), and
configured as the active project by `configure_computer_setup` (with a
Snapshot Backup) — opening Citect Studio needs **zero** Computer Setup
Wizard clicks. Existing projects (`ReactorAnimV31`, `CoolingLoopV3`,
…) are untouched.

## Run it (3 steps)

1. **Start the PLC simulator** (terminal window 1):

   ```
   python examples/water-plant-v32/plc_simulator.py
   ```

   Stdlib-only Modbus TCP server on `127.0.0.1:1512`, Unit 1, CDAB
   float word order, 250 ms physics tick. Leave it running while you
   watch the screen. (`--self-test` runs live Modbus checks and exits;
   `--mode scripted --scenario standby|running` holds a fixed state
   for deterministic demos.)

2. **Open Citect Studio** — `WaterPlantV32` is already listed and is
   the Active Project:

   ```
   "D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CitectIDE\CitectIDE.exe"
   ```

3. **Click Run.** The `WaterOverview` startup page shows the V3.2
   dark-theme design live on `#0F172A`:
   - **P&ID flow** — inlet valve Symbol Set → clearwell tank (cyan
     fill-level) → booster pump Symbol Set → discharge header pipe;
     the pipe turns `#475569` → `#06B6D4` with `WP_BoosterRun`, and the
     cyan flow arrow (closed polygon) points into the tank
   - **Live KPIs** — clearwell level %, header pressure bar, flow
     m³/h (`###.#`), plus a **live trend** (level + pressure pens)
   - **Status** — `STANDBY`/`RUNNING` state text, and the turbidity
     pill flashing `#EF4444`/`#FACC15` while `WP_HighTurbidityAlarm`
     is on, solid `#22C55E` when clear
   - **TOGGLE BOOSTER / TOGGLE INLET VALVE** buttons run the
     `WaterLogic.ci` helpers (`ToggleBooster()` /
     `ToggleInletValve()`) and write the PLC coils live — with both
     on, level ramps to the 75 % setpoint, pressure rises toward
     6.4 bar and flow toward 185 m³/h

Stop the simulator with `Ctrl+C` when done. To return Studio to another
project later, just open that project as usual — nothing to clean up.

## What's inside

| Item | Detail |
|---|---|
| PLC coils | `00001` booster run, `00002` inlet valve open, `00003` high-turbidity alarm |
| PLC registers (CDAB REAL) | `40011` clearwell level %, `40013` header pressure bar, `40015` flow m³/h, `40017` setpoint % |
| Equipment | `Plant.WaterStation1` (Cluster1 / `WaterServer` / `WaterPLC`) |
| Alarms | category `75`: `Alm_HighTurbidity` (digital on `WP_HighTurbidityAlarm`) |
| Trends | `Tr_ClearwellLevel`, `Tr_HeaderPressure` |
| Cicode | `WaterLogic.ci` — `ToggleBooster()`, `ToggleInletValve()`, `WaterLevelError()` |
| Graphics | `WaterOverview` — SA `blank@-HD1080` template; one atomic V3.2 batch: five rounded gradient cards, imported `plant_badge.bmp`, multi-bend pipe + closed polygon (TrueColor auto-fill, no explicit `filled`), scaled pump/valve Symbol Sets (`left_grey/left_green@pumps_base_large`, `up_large_grey/up_large_green@valve_butterfly`), fill-level tank, `###.#` KPIs, live Trend Object, `SA_Button` styled buttons, display-states, flashing alarm pill, grouped legend |

## Rebuild (idempotent)

```
dotnet build CitechMcp.sln -p:Platform=x86
python examples/water-plant-v32/drive_water_v32_mcp.py
```

Re-running is safe: an existing `WaterPlantV32` project, topology,
tags, alarms, trends and parameters are upserted in place; the
graphics page is recreated from the template in one atomic batch; the
project is packed, recompiled and re-configured (dry-run then live).
The driver then runs the live Runtime two-screenshot proof (scripted
PLC: State 1 standby/alarm vs State 2 running/healthy at Level 82.5 %,
Pressure 6.4 bar, Flow 185 m³/h), stops Runtime and its simulator
cleanly, and leaves the project installed, compiled and configured
with zero Citect processes running. A machine-readable summary lands
in `driver-result.json`; captures are `builder-preview.png`,
`runtime-state1-standby.png` and `runtime-state2-running.png`. The
unrelated pump simulator on `127.0.0.1:1504` is never touched.
