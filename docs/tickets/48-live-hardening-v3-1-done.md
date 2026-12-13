# 48: V3.1 live hardening & two-screenshot animated Runtime done gate (AnimDemoV31)

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/48](https://github.com/Mostafasaad1/citechmcp/issues/48)
**Parent:** [CitechMCP V3.1 Specification — Graphics Animation & Interactive Controls](https://github.com/Mostafasaad1/citechmcp/issues/42) (#42)
**What to build:** Prove CitechMCP V3.1 end-to-end against real Citect SCADA 2018 R2 and an in-process Modbus TCP PLC simulator (isolated temp `--user-root`, zero touches to real `MASTER.DBF`, real `citect.ini`, or the running user pump simulator on `127.0.0.1:1504`) via a new opt-in `[LiveFact]` test driving the real `CitechMcp.Server.exe` over stdio JSON-RPC — Symbol Set switching real library Symbols, proportional Fill Level, Threshold Fill Colour (TrueColor/flashing), Display States text, Movement + Slider, multi-action Touch and Access — with `inspect_graphics_page` round-trip, 0-error compile, and **two live Runtime screenshots** across a PLC state flip with a pixel-diff proof.
**Blocked by:** #44, #45, #46, #47 (landed at `0b311c7`, `1bacaa5`, `701a7de`, `f01346b`; integration `0a50545`)
**Status:** ready-for-agent

- [x] Opt-in `[LiveFact]` `Live_V31_AnimatedScadaLoop_TwoScreenshotRuntimeProof` builds the isolated animated project `AnimDemoV31` (SA starter) entirely through real `CitechMcp.Server.exe` stdio calls and passes live — **PASSED live 2026-12-13, Duration 2 m 12 s** (`CITECHMCP_LIVECITECT=1`, TRX `v31-live-4.trx`; Steps below)
- [x] `inspect_graphics_page` round-trips every configured animation cleanly (Symbol Set frames, Fill Level + static TrueColor, Threshold Fill Colour incl. flashing state 0, Display States, Movement, Slider, Touch down/up, Access) and the explicit-`null` clear omits the scratch binding; `compile_project` succeeds with **0 diagnostics**
- [x] `configure_computer_setup` configures the isolated temp `citect.ini` (dry-run leaves bytes identical; live removes the stale `[Page]Startup`); **Runtime** serves State 1 (`Pump_Run=0`, `Tank_Level=20`) then State 2 (`Pump_Run=1`, `Tank_Level=85`) from the live Modbus TCP simulator; two Runtime screenshots differ by **57,844 pixels (4.36%)**
- [x] MCP Inspector handshake passes confirming **55 tools** (zero V1–V3 regressions); full offline suite passes (`dotnet build`/`dotnet test` x86, **1120 passed, 9 skipped, 0 failed**)
- [x] Machine left clean: zero leftover Citect processes, real `MASTER.DBF`/`citect.ini` SHA-256 byte-identical before/after, pump simulator PID 9904 on `:1504` untouched, all temp roots deleted

## Close-out evidence (2026-12-13, this machine)

Starting state (recorded before anything ran, re-verified at every step): zero Citect processes (`CitectIDE`/`CtDraw32`/`Citect32`/`RuntimeManager`/`CtCmp32` all closed), pump simulator `python` PID 9904 listening on `127.0.0.1:1504`. Real `User\MASTER.DBF` SHA-256 `75F9E5E0ADDA1904471210F5DFB3275B42C38D162A7AC549E09A7162FD9D0F61`; real `Config\citect.ini` SHA-256 `3E9F44B05723F8D6437E425224FC3930C9B267BA504D551024F3CD87A733F41F`. Final state identical: zero Citect processes, simulator untouched, both hashes unchanged. The gate run (run 4) used a fresh disposable temp root (`%TEMP%\CitechMcpLive17-<guid>\Data\User` + sibling `Data\Config\citect.ini` seeded with stale `[Page]Startup=OldStalePage`, the exact `Live_V3_ZeroTouchRealScadaLoop_ValveDemoV3` bootstrap — new `RegistryVariant.AnimDemoV31` reusing that lane) and an in-process C# Modbus TCP simulator on an ephemeral `127.0.0.1` port (run 4: `53670`; never `:1504`). All temp roots were deleted by fixture disposal (verified absent after every run, including the three harness-iteration failures).

New opt-in test added to `tests/CitechMcp.Tests/LiveCitectTests.cs`: `Live_V31_AnimatedScadaLoop_TwoScreenshotRuntimeProof` (`[LiveFact]`, self-skips unless `CITECHMCP_LIVECITECT=1` + Studio/Builder closed; default offline run now skips **9** live tests). All tool calls go through the real server over stdio (`LiveStdioClient.StartIsolated` — `--user-root <temp>\Data\User` + `CITECHMCP_USER_ROOT`, 600 s per-call timeout); the fixture only bootstraps temp roots and launches/polls real Studio+Builder. `LiveStdioClient` gained `StartIsolated`/`ListTools`/`CallTimeoutMs` (existing Runtime lanes unchanged).

### Step 1 (stdio handshake, 55 tools) — PROVED LIVE

`V31 tools/list count=55 (expected exactly 55).` via the isolated stdio server (`initialize` handshake OK in `StartIsolated`). Server stderr confirmed on the Inspector run below as well.

### Step A/B (starter + create) — PROVED LIVE

`V31 StepA list_starter_styles: total_starters=7, styles=[situational_awareness, tab_style, other].` `create_project(starter_style=situational_awareness)` → `starter_name='SA_Style_1_MultiRes'`, directory = temp `AnimDemoV31`.

### Step C (topology + Modbus TCP + tags) — PROVED LIVE

`provision_standalone_topology` (Cluster1/`AnimServer`), `provision_io_device(preset=modbus_tcp)` → MODNET/TCPIP board `AnimBoard` / port `AnimPort` with `OPTIONS=-I127.0.0.1 -P53670 -T`, unit `ADDR=1` (proven cooling-loop form), equipment `Plant` → `Plant.Anim01`, tags `Pump_Run` (DIGITAL `00001`) + `Tank_Level` (INT `40001`) on `AnimPLC`. The simulator serves FC01/FC02 (coils, wire offset 0 = `00001`), FC03/FC04 (holding registers, wire offset 0 = `40001`), FC05/FC06/FC15/FC16 writes; 77 requests served over the gate.

### Step D (library discovery) — PROVED LIVE (zero COM)

Template search `total_count=636`; chosen `situational_awareness.blank@-HD1080` (source `SA_Include`). Symbol searches (kind=symbol): `pump total_count=182`, `valve total_count=239`, `motor total_count=182`. Ranked same-library off/on pairs (11,601 candidates); top pair **`left_grey@pumps_base_large` (state 0) vs `left_green@pumps_base_large` (state 1)** — visually distinct stopped-grey vs running-green pump Symbols in the active Include chain.

### Step E (animated page: Symbol Set + all V3.1 families) — PROVED LIVE

Studio-first temp session verified `ProjectSelected='ANIMDEMOV31'`; `create_graphics_page(AnimMain, template_name="situational_awareness.blank@-HD1080")` explicit-template lane OK. Fresh-template inspect layout: `content_top=170 bottom_limit=1060`. Placement **attempt 1 succeeded**: AN map `[symbolset=6, title=7, tank=8, status=9, statetext=10, move=11, slider=12, scratch=13]` (Symbol Set `on_off` on `Pump_Run` + title Text + tank/status rectangles + state Text + movement ellipse + slider rectangle + scratch rectangle). Animation batches all `ok=True`: tank static `fill_color #00B4D8` + `fill_level` (up, 0..100, offsets 0..100, background `#1E293B`); status `fill_color_animation` threshold on `Tank_Level` (state 0 `#EF4444` flash `#FACC15`, `<50`; state 1 `#22C55E`, `>=50`) + `touch` down `Pump_Run = 1` / up `Pump_Run = 0` + `access` (`AnimStatus`, tooltip, disable `Tank_Level > 90` grayed); `display_states` on_off `STOPPED`/`RUNNING` + `text_color #F8FAFC` (state text) / `#FFD166` (title); `movement.horizontal` (`Tank_Level` 0..100 → 0..200 px); `slider.horizontal` (`Tank_Level`, continuous update); scratch `fill_level` set then cleared via **explicit `null`**.

### Step E2 (`inspect_graphics_page` round-trip) — PROVED LIVE

Verbatim verdicts from the gate run:

- `V31 inspect symbol_set: mode=on_off expr=Pump_Run frames=[0:'left_grey@pumps_base_large', 1:'left_green@pumps_base_large']` — both frames round-trip with the chosen real Symbols.
- `V31 inspect tank: fill_level Tank_Level 0..100 up bg #1E293B + fill_color_hex #00B4D8 round-trip OK.`
- `V31 inspect threshold state0 present: color {"color":"#EF4444","flash_color":"#FACC15"} limit=50 operator='<'.` — **the ADR-0020 §6 index-0 persistence quirk did not manifest in this gate** (state 0 read back after reopen, flashing pair intact); the assert was written tolerantly (index 1 mandatory, index 0 logged-if-absent) and the runtime screenshots below are the rendering verdict regardless.
- `V31 inspect status touch: down 'Pump_Run = 1' + up 'Pump_Run = 0' round-trip OK (repeat_rate 0-readback quirk not asserted, ADR-0020 §1).`
- `V31 inspect status access: name AnimStatus + tooltip + disable 'Tank_Level > 90' grayed round-trip OK.`
- `V31 inspect text: display_states on_off Pump_Run [0 STOPPED, 1 RUNNING] + text_color_hex #F8FAFC round-trip OK.`
- `V31 inspect title: text_color_hex #FFD166 static TrueColor round-trip OK.`
- `V31 inspect movement: horizontal Tank_Level 0..100 -> offsets 0..200 round-trip OK.`
- `V31 inspect slider: horizontal Tank_Level offsets 0..200 round-trip OK (continuous_update=true).`
- `V31 inspect scratch: fill_level omitted after explicit-null clear (null-clear semantics proved).`

### Step F (params + pack + clean compile) — PROVED LIVE

`bulk_upsert_parameters`: `created=[{Page,Startup}], updated=[{MultiMonitors,StartupPageScreen1}]` (both keys, SA two-key wiring per #41), zero `startup_page_not_found` warnings. `pack_project: removed_records=1`. Compile (attempt 1 stale-RCW `0x800706BA`, attempt 2 after bridge reset — see harness iterations): `V31 StepF compile: success=True, diagnostics=0` — **0 ERROR/FATAL on the MODNET + animated-page project**.

### Step G (`configure_computer_setup`, temp ini) — PROVED LIVE

Temp ini `[Page]` section before configure read verbatim `[[Page] | ; V3-live-gate preserved comment]` — Studio's own convergence during the relaunched compile session had already removed the seeded `Startup=`/`ScanTime=` lines (comment survived; no production code writes that key). The harness re-seeded `Startup=OldStalePage` (+ `ScanTime=250`) into the **temp ini only**, then: dry-run `startup_page_from_param='AnimMain', change_count=6` including `{"section":"Page","key":"Startup","before":"OldStalePage","after":null}`, ini SHA-256 byte-identical after dry-run (asserted); live `operation_id='5492d451260342909413bfc1fdddbc2b', change_count=6`, stale Startup removed with `ScanTime=250` preserved and `[Client]` written (asserted in ini text).

### Step H (Runtime + two screenshots) — PROVED LIVE, with verbatim keyless-machine caveats

`runtime_start` returned `ok=False` verbatim `validation_failed … CtAPI operation 'ctOpen probe' timed out after 15s … launched process pid 20484 is recorded` (the #41/Spike-A keyless verdict, unchanged). The harness clicked **OK only on our own tracked Runtime's demo modal** (`title='Error' texts=[OK | Cancel | No protection key found / Press OK to run in Demo Mode?]`, `dialog gone=True`), exactly as #41. CtAPI then served live Modbus values:

- `V31 StepH State1 poll: Pump_Run=0 Tank_Level=20.` → `State1 SERVED`. Screenshot 1 (no-filter lane — SA Client titles carry no project name, #41): `dims=1536x864, bytes=16879`, saved to `…\scratch\v31-runtime-state1.png`.
- Simulator flipped to State 2; polls `Pump_Run=1 Tank_Level=20` → `Pump_Run=1 Tank_Level=85` → `State2 SERVED`. Screenshot 2: `dims=1536x864, bytes=17354`, saved to `…\scratch\v31-runtime-state2.png`.
- `V31 pixel-diff [State1 vs State2]: changed_pixels=57844 of 1327104 (4.36% changed).` (>1% + >1000 px asserted.)
- `runtime_stop: ok=True`; teardown sweeps left `runtime pids after teardown: []` (before-set preserved).

**Visual verdict (both PNGs read back in-run):** State 1 shows the grey pump Symbol, tank ~20% cyan (`#00B4D8`) on dark (`#1E293B`) background, status rectangle in its flashing yellow phase (`#FACC15` flash of state 0 — native flashing rendering live), `STOPPED` state text, movement ellipse + slider handle at left. State 2 shows the **green** pump Symbol (Symbol Set switched), tank ~85% cyan, status rectangle solid green (`#22C55E`), `RUNNING` text, ellipse and slider handle moved right. Every animation family visibly updates live.

### Offline closure + Inspector — PROVED

- Full offline suite (`CITECHMCP_LIVECITECT` unset): `dotnet build CitechMcp.sln -p:Platform=x86` **0 warnings / 0 errors**; `dotnet test …` **Passed: 1120, Skipped: 9 (LiveCitect incl. the new V3.1 gate), Failed: 0, Total: 1129**.
- Inspector CLI (`npx -y @modelcontextprotocol/inspector --cli <CitechMcp.Server.exe> --method tools/list`, inspector-cli 2.13.0): server log `registered tools: 55`, initialize handshake OK (protocol `2025-11-25`, `CitechMCP 0.1.0`), `tools/list` completed with the full 55-tool array (incl. `mutate_graphics_page` documenting all V3.1 animation keys). The live gate additionally asserted `tools/list == 55` through the isolated stdio server.
- Live TRX: `v31-live-4.trx` — `Passed: 1, Total time: 2.2916 Minutes` (gate run 4; runs 1–3 are the harness iterations below).

### Production fixes exposed by this gate

**None — zero production code changed.** Every #44–#47 surface (`place_symbol_set`, all `set_properties` animation blocks, gated inspect read-back, TrueColor/flashing COM writes, explicit-`null` clears, compile of the animated MODNET project) worked live as built. All three gate iterations were test-harness defects, fixed in the test only:

### Harness iterations (test-only defects found and fixed in-run; no production code involved)

1. Run 1 (FAIL at inspect, 53 s): Symbol Set frame lookup used key `index`; live frames carry `state_index` (`SymbolSetFrame.ToDictionary`). Helper now accepts both. (All mutates had already succeeded on attempt 1.)
2. Run 2 (FAIL at compile, 49 s): first post-relaunch `compile_project` via stdio returned `internal_error … 0x800706BA` — the server bridge's documented ADR-0015 semantics (dead pre-pack RCW reset; **next call re-binds**; the cooling-loop driver retries identically). Harness now retries the compile call bounded (3 attempts) on `800706BA`; attempt 2 succeeded with 0 diagnostics in runs 3–4. Not a #44–#47 defect.
3. Run 3 (FAIL at Step G, 1 m 18 s): seeded stale `[Page]Startup=OldStalePage` absent from the temp ini at configure time — verbatim `[Page]` section was `[[Page] | ; V3-live-gate preserved comment]` (Studio convergence in the relaunched session removed `Startup=`/`ScanTime=`; comment survived). Harness now logs the section verbatim and re-seeds the temp ini before the dry-run proof. Run 4 is the recorded gate run.

### Remaining limitations (honest)

- **Keyless headless Runtime start still cannot complete cleanly**: `runtime_start` reports the CtAPI `ctOpen` probe timeout behind the demo-licence modal; spawn tree + owned-modal dismissal + tracked `runtime_stop` (which succeeded here) remain the bounded workaround on this machine class (Spike A / #41 verdict unchanged).
- **SA screenshot lane**: `runtime_capture_screenshot(project_name=…)` cannot select an SA Client (title carries no project name); the documented no-filter lane (first visible titled Citect32 window) was used — safe here because this test's Runtime was the only one serving (before-set empty).
- **State-text contrast**: the display-states text renders small white (`#F8FAFC`) on the light SA blank-template background — `STOPPED`/`RUNNING` are faint in the screenshots (values independently proven via CtAPI polls). Aesthetic only; a dark text colour would read better on this template.
- **ADR-0020 §6 idx-0 quirk did not manifest**: threshold state 0 (incl. flash pair) round-tripped after reopen in this gate; the §6 caution stands for other modes/pages until separately re-proven.
- **Deterministic INT/DIGITAL tags** were used for the live gate (`Tank_Level` INT `40001`, `Pump_Run` DIGITAL `00001`); MODNET CDAB REAL float transport remains proven live by the CoolingLoopV3 example (`examples/cooling-loop-v3/`).
- Runtime side effects of the Step H launch (disclosed like #41): log/trend artefacts under the real install `Data\`/`Logs\` roots referenced by the temp ini; no file under the real `User\` root was modified and both hashed production files are byte-identical.
