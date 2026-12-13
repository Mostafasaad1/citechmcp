# CoolingLoopV3 — Cooling Water Loop & Heat Exchanger

A live Situational Awareness Citect SCADA project (`CoolingLoopV3`) built
entirely through CitechMCP (`CitechMcp.Server.exe`, 55 tools) JSON-RPC
stdio calls — no direct DBF edits. The project lives in your real
workstation workspace:

```
D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User\CoolingLoopV3
```

It is already registered in `MASTER.DBF`, compiled clean (0 ERROR/FATAL),
and set as the active project in `citect.ini` by
`configure_computer_setup` — so opening Citect Studio needs **zero**
Computer Setup Wizard clicks.

## Run it (3 steps)

1. **Start the PLC simulator** (terminal window 1):

   ```
   python examples/cooling-loop-v3/plc_simulator.py
   ```

   Stdlib-only Modbus TCP server on `127.0.0.1:1508`, Unit 1, CDAB float
   word order, 250 ms tick. Leave it running while you watch the screen.
   (`--self-test` runs live Modbus checks and exits.)

2. **Open Citect Studio** — `CoolingLoopV3` is already listed and is the
   Active Project:

   ```
   "D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CitectIDE\CitectIDE.exe"
   ```

3. **Click Run.** The `CoolingOverview` startup page shows live values:
   - Circulation pump symbol (`Pump_Hor`), bypass valve (`valve_2way_e_r`),
     cooling fan (`left_pos0`)
   - Supply/return temperatures (°C), flow (lpm), pump/bypass/fan states
   - **Toggle Pump** / **Toggle Bypass** buttons write the PLC coils live

Stop the simulator with `Ctrl+C` when done. To return Studio to another
project later, just open that project as usual — nothing else to clean up.

## What's inside

| Item | Detail |
|---|---|
| PLC coils | `00001` pump (6 s ON / 4 s OFF + override), `00002` bypass valve (thermostat + override), `00003` fan (ReturnTemp > 35 °C) |
| PLC registers (CDAB REAL) | `40011` supply temp °C, `40013` return temp °C, `40015` flow lpm |
| Equipment | `Utility.CoolingLoop1` (Cluster1) |
| Alarms | category `70`: pump-off (digital), supply-temp high (analog), cooling-delta high (advanced) |
| Trends | `Tr_SupplyTempC`, `Tr_FlowRateLpm` |
| Cicode | `CoolingLogic.ci` — `CoolingTempDiff`, `CoolingFlowHealth` |
| Graphics | `CoolingOverview` — SA `blank@-HD1080` template, 3 real industrial symbols, zero raw rectangles/circles |

## Rebuild (idempotent)

```
python examples/cooling-loop-v3/drive_cooling_v3_mcp.py
```

Re-running is safe: an existing `CoolingLoopV3` project, topology, tags,
alarms, trends and parameters are upserted in place; the graphics page is
recreated from the template; the project is packed, recompiled and
re-configured. The driver closes every Citect process it launches and
stops its own PLC simulator when finished. A machine-readable summary
lands in `driver-result.json`; the operator-screen capture is
`preview.png`.
