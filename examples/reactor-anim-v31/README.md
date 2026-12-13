# ReactorAnimV31 — Live V3.1 Animated SCADA Showcase

A live Situational Awareness Citect SCADA project (`ReactorAnimV31`)
built entirely through CitechMCP (`CitechMcp.Server.exe`, 55 tools)
JSON-RPC stdio calls — no direct DBF edits. The project lives in your
real workstation workspace:

```
D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User\ReactorAnimV31
```

It is already registered in `MASTER.DBF`, compiled clean (0 ERROR/FATAL),
and set as the active project in `citect.ini` by
`configure_computer_setup` (with a Snapshot Backup) — so opening Citect
Studio needs **zero** Computer Setup Wizard clicks.

## Run it (3 steps)

1. **Start the PLC simulator** (terminal window 1):

   ```
   python examples/reactor-anim-v31/plc_simulator.py
   ```

   Stdlib-only Modbus TCP server on `127.0.0.1:1510`, Unit 1, CDAB float
   word order, 250 ms physics tick. Leave it running while you watch the
   screen. (`--self-test` runs live Modbus checks and exits;
   `--mode scripted` holds a fixed IDLE/ACTIVE state for deterministic
   demos.)

2. **Open Citect Studio** — `ReactorAnimV31` is already listed and is the
   Active Project:

   ```
   "D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CitectIDE\CitectIDE.exe"
   ```

3. **Click Run.** The `ReactorOverview` startup page shows every V3.1
   animation live:
   - Feed pump / inlet valve / agitator **Symbol Sets** switch
     grey ↔ green as their coils toggle
   - Reactor **level vessel** fills cyan proportionally, the **level
     pointer** tracks it along its rail, and numeric readouts follow
   - The status **banner** is green below 50 °C, amber at/above 50 °C,
     and red flashing yellow at/above 80 °C; the state text flips
     `IDLE - STANDBY` ↔ `ACTIVE - REACTING`
   - **TOGGLE PUMP / TOGGLE VALVE / TOGGLE AGITATOR** buttons write the
     PLC coils live, and the **SETPOINT SLIDER** handle is draggable —
     with pump + valve on, level ramps toward your setpoint and the
     agitator warms the reactor

Stop the simulator with `Ctrl+C` when done. To return Studio to another
project later, just open that project as usual — nothing else to clean up.

## What's inside

| Item | Detail |
|---|---|
| PLC coils | `00001` feed pump, `00002` inlet valve, `00003` agitator |
| PLC registers | `40001` mode code INT (0=IDLE, 1=ACTIVE), `40003` setpoint INT 0..100 (slider), `40011` level REAL CDAB %, `40013` temp REAL CDAB °C |
| Equipment | `Plant.Reactor101` (Cluster1) |
| Alarms | category `75`: feed-pump-off (digital), temp high (analog), level-over-setpoint (advanced) |
| Trends | `Tr_R101_Level`, `Tr_R101_Temp` |
| Cicode | `ReactorLogic.ci` — `ReactorLevelError`, `ReactorTempBand` |
| Graphics | `ReactorOverview` — SA `blank@-HD1080` template; 3 real Symbol Sets (`left_grey/left_green@pumps_base_large`, `up_large_grey/up_large_green@valve_butterfly`, `agitator_motor_grey/agitator_motor_green@AGITATOR`); fill-level vessel; threshold + flashing banner; display-states text; movement pointer; setpoint slider; touch toggle buttons with access metadata |

## Rebuild (idempotent)

```
dotnet build CitechMcp.sln -p:Platform=x86
python examples/reactor-anim-v31/drive_reactor_v31_mcp.py
```

Re-running is safe: an existing `ReactorAnimV31` project, topology, tags,
alarms, trends and parameters are upserted in place; the graphics page is
recreated from the template; the project is packed, recompiled and
re-configured. The driver then runs the live Runtime two-screenshot proof
(scripted PLC, State 1 IDLE vs State 2 ACTIVE), stops Runtime and its
simulator cleanly, and leaves the project installed, compiled and
configured. A machine-readable summary lands in `driver-result.json`;
captures are `builder-preview.png`, `runtime-state1-idle.png` and
`runtime-state2-active.png`.
