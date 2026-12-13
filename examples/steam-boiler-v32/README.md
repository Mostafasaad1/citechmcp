# SteamBoilerV32 — Industrial Steam Boiler & Heat Recovery Plant

Live CitechMCP V3.2 showcase (2-page, full-width 1536×864 HMI) for
**Citect SCADA 2018 R2**, built 100% through the CitechMCP server
(`CitechMcp.Server.exe`, MCP over stdio) — no direct DBF/`citect.ini`
edits. The project is installed in the real workspace at
`D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User\SteamBoilerV32`
and compiles with **0 errors / 0 warnings**. Existing projects
(`WaterPlantV32`, `ReactorAnimV31`, …) are untouched.

## Quick start (run it now)

```powershell
# 1. Start the live Modbus TCP PLC simulator (127.0.0.1:1514, Unit 1)
python examples\steam-boiler-v32\plc_simulator.py --mode live

# 2. In a second shell, open Citect Studio and run the project:
#    D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CitectIDE\CitectIDE.exe
#    -> select SteamBoilerV32 -> Runtime (F5 / Run)
```

`BoilerOverview` is the startup page. Use the **TOGGLE BURNER /
TOGGLE FEED PUMP / TOGGLE STEAM VALVE** buttons (Cicode
`BoilerLogic.ci`), drag the **Pressure Setpoint** slider, and press
**TRENDS >** for the `BoilerTrends` page (`< OVERVIEW` returns).
Watch the segmented steam-pressure arc gauge, drum level, burner
flame, animated feedwater/steam pipes and the flashing
**HIGH PRESSURE ALARM** pill react live. In live mode the boiler
physics follow the toggles: firing the burner raises pressure toward
setpoint + 2.5 bar, temperature tracks pressure, and the alarm trips
above 15 bar.

Stop the simulator with `Ctrl+C` when done.

## Simulator modes

| Command | Behaviour |
|---|---|
| `python plc_simulator.py --mode live` | First-order physics (default). |
| `python plc_simulator.py --mode scripted` | Holds State 1 (Cold Standby) exactly. |
| `python plc_simulator.py --mode scripted --scenario firing` | Seeds State 2 (Full Firing + alarm). |
| `python plc_simulator.py --self-test` | Ephemeral FC01/03/05/06/15/16 + CDAB checks; prints `SELF-TEST PASS`. |

Signal map (Modbus TCP `127.0.0.1:1514`, Unit 1, CDAB 32-bit floats):

- Coils: `00001 SB_BurnerFire`, `00002 SB_FeedPumpRun`,
  `00003 SB_SteamValveOpen`, `00004 SB_HighPressAlarm`
- Holding registers: `40011 SB_DrumLevel` (%), `40013 SB_SteamPressure`
  (bar), `40015 SB_SteamTemp` (°C), `40017 SB_SteamFlow` (t/h),
  `40019 SB_PressureSetpoint` (bar)

Scripted proof states: **State 1 (Cold Standby)** — all coils 0,
32.0 %, 2.4 bar, 128.0 °C, 0.0 t/h, setpoint 12.0 bar.
**State 2 (Full Firing)** — all coils 1, 76.5 %, 16.8 bar,
362.5 °C, 38.4 t/h, setpoint 14.5 bar.

## Pages

- **`BoilerOverview`** (startup, full-width x 20..1500, y 16..830):
  header bar with plant badge + live STANDBY/FIRING state + TRENDS
  nav; hero P&ID card (feedwater pump symbol set, animated
  feedwater/steam pipes, chevron, drum with fill level, amber burner
  flame, steam valve symbol set, discharge arrow); telemetry card
  with segmented arc gauge (green/amber/red) + centred pressure KPI
  and four KPI tiles; operator controls card (3 Cicode toggle
  buttons, interactive setpoint slider, legend group); safety alarm
  card (flashing HIGH PRESSURE ALARM pill + 2-pen mini-trend).
- **`BoilerTrends`**: matching header with `< OVERVIEW` back button,
  large 3-pen trend (pressure / drum level / temperature) and a live
  numeric KPI footer strip.

## Rebuild from scratch (idempotent)

```powershell
dotnet build CitechMcp.sln -p:Platform=x86   # fresh CitechMcp.Server.exe
python examples\steam-boiler-v32\drive_boiler_v32_mcp.py
```

The driver reuses proven WaterPlantV32/ReactorAnimV31 patterns:
55-tool gate, SA starter, MODNET30 topology, Studio-first graphics
sessions, atomic `mutate_graphics_page` batches, pack → compile
(0/0) → `configure_computer_setup`, then a two-state live Runtime
proof via CtAPI tag readback + screenshots + exact pixel diff.
Outputs: `builder-preview.png`, `builder-preview-trends.png`,
`runtime-state1-standby.png`, `runtime-state2-firing.png`,
`driver-result.json`. It refuses to start if any Citect process is
already running, never touches port 1504, and leaves zero Citect
processes running when finished.

## Files

- `plc_simulator.py` — stdlib-only Modbus TCP PLC simulator (:1514)
- `drive_boiler_v32_mcp.py` — idempotent MCP stdio build/runtime driver
- `boiler_badge.bmp` — generated 96×36 24-bit plant badge (flame + gear)
- `README.md` — this guide
