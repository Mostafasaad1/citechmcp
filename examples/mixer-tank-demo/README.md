# MixerTankLive — CitechMCP end-to-end integration test

A brand-new, honest end-to-end integration test for CitechMCP: a batch
chemical mixer / reactor tank SCADA project (**MixerTankLive**) driven
by a live Modbus TCP PLC simulator, where **every** Citect artifact is
created exclusively by calling the real compiled MCP server
(`src\CitechMcp.Server\bin\x86\Debug\net48\CitechMcp.Server.exe`) over
JSON-RPC 2.0 stdio. No Citect `.dbf`/`.ndx`/`.ctg`/`.ctF`/`.ci` file is
ever written, patched or copied by hand, and nothing in this folder was
copied from any other example.

## Files

| File | Purpose |
|---|---|
| `plc_simulator.py` | Stdlib-only Modbus TCP PLC simulator on `127.0.0.1:1506` (Unit 1). FC 01/03/05/16 with proper exceptions. 250 ms process tick: agitator coil cycles 6 s ON / 4 s OFF, heater thermostat (ON < 60 °C, OFF > 78 °C), IEEE-754 ABCD floats for temperature / viscosity / torque. FC05 writes hold for 8 s as operator overrides. `--self-test` runs live checks against itself. |
| `verify_plc.py` | Standalone live verifier: reads 2 coils + 3 floats twice (2 s apart), FC05 write/read-back/restore, logs raw frames + decoded values. Exit 0 = pass. |
| `drive_mixer_mcp.py` | End-to-end driver. Starts the simulator, verifies it live, launches the MCP server, then builds the real project in the Citect User root purely via MCP tools (see below), previews the graphics page, compiles clean, and tears everything down. |
| `preview.png` | `preview_graphics_page(mode="full")` capture of `MixerOverview` (1137×540, full Builder window). |
| `logs/` | Driver evidence: `drive_summary.json`, `graphics_inspect.json`, MCP server log, PLC run log. |

## The Citect project

Created and left in place for opening in Citect Studio:

```
D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User\MixerTankLive
```

Built solely with MCP tools: `create_project`
(`Tab_Style_1_HD1080_titlebar`), `provision_standalone_topology`
(`Cluster1` / `MixerServer` + Alarm/Trend/Report/IO servers),
`provision_io_device` (`modbus_tcp` preset: TCPIP board `TCPIPBoard`,
port `ModbusPort` with `OPTIONS=-I127.0.0.1 -P1506 -T`, IO device
`MixerPLC`, MODNET, unit `1`), equipment `BatchPlant.Mixer1`, the five
PLC variable tags (`Bool_AgitatorRun`/`Bool_HeaterOn` DIGITAL coils
`00001`/`00002`; `Real_BatchTempC`/`Real_ViscosityCp`/`Real_TorqueNm`
REAL floats `40011`/`40013`/`40015`), alarm category `60` with digital +
analog + advanced alarms, two trends, `MixerHelpers.ci` Cicode,
`pack_project`, graphics page `MixerOverview` (title, SquareV3 control
and readout panels, Toggle Agitator/Heater buttons with touch Cicode,
live number displays), and a final `compile_project` with
**0 ERROR/FATAL**.

Run the PLC on its own (`python plc_simulator.py`), verify it
(`python verify_plc.py`), or rebuild/verify the whole thing
(`python drive_mixer_mcp.py`; safe to re-run — project creation is
skipped if present, upserts patch, and an already-complete graphics
page is verified by inspection instead of rebuilt).

## Notes from the live run

- **Server bug found and fixed:** `pack_project` deletes the stale
  `pgbutton.ndx` when it rewrites `PGBUTTON.DBF` but never rebuilt it
  (`pgbutton` was missing from the known-index-key map in
  `ProjectIndexHelper`), leaving compile at F4019 and the Builder
  stuck on "Get Fields Info / Buttons" dialogs. Fixed by mapping
  `pgbutton → PAGE` (vendor-probed on a temp copy, mirroring the
  existing `pgdynobj` evidence), rebuilding the server, and re-running:
  pack now recreates `pgbutton.ndx` and compile finishes clean.
- Cold Builder starts pop sequential init dialogs and CtCmp32 asks
  "Nothing to compile — compile anyway?"; the driver therefore runs a
  warm-up compile and a background dialog watcher (OK/Yes clicks,
  including `&Yes`) for Builder processes it caused.
- Graphics library discovery found file-level libraries
  (`tab_style_1` template, `global`/`tab_base`/`Progress` Genie
  libraries, zero symbols). 17 bounded `inspect_genie` probes found no
  placeable Genie under conventional names and the template placed
  none, so the screen is built from SquareV3 panels, Buttons and live
  Text/number displays instead (verified via `inspect_graphics_page`).
- The unrelated pump simulator on `127.0.0.1:1504` (PID 9904) is never
  touched; teardown closes only processes this run caused.
