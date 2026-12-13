# 55: V3.2 live visual hardening & modern dark-theme SCADA done gate (DesignDemoV32)

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/55](https://github.com/Mostafasaad1/citechmcp/issues/55)
**Parent:** [CitechMCP V3.2 Specification — Graphics Builder Design & Visual Authoring](https://github.com/Mostafasaad1/citechmcp/issues/49) (#49)
**What to build:** Prove CitechMCP V3.2 end-to-end against real Citect SCADA 2018 R2 and an in-process Modbus TCP PLC simulator (isolated temp `--user-root`, zero touches to real `MASTER.DBF`, real `citect.ini`, or the running user pump simulator on `127.0.0.1:1504`) via a new opt-in `[LiveFact]` test driving the real `CitechMcp.Server.exe` over stdio JSON-RPC — 55-tool protocol gate, the `citech://guides/hmi-design` MCP resource, a modern dark-theme ISA-101 page authored in **one atomic** `mutate_graphics_page` batch (`$ref` handles + inline `properties`: `set_page_properties`, rounded gradient cards, typography, multi-bend pipe + polygon arrow, scaled Symbol Set, styled button, live Trend Object, grouping, V3.1 animations), `inspect_graphics_page` round-trip, 0-error compile, and **two live Runtime screenshots** across a PLC state flip with a pixel-diff proof.
**Blocked by:** #51, #52, #53, #54 (landed at `c94e47c`, `4938e21`, `0c59468`, `feca4dc`; integration `6d00b2a`)
**Status:** ready-for-agent

- [x] Opt-in `[LiveFact]` `Live_V32_ModernDarkThemeScadaLoop_VisualDesignDoneGate` builds the isolated project `DesignDemoV32` (SA starter) entirely through real `CitechMcp.Server.exe` stdio calls and passes live — **PASSED live 2026-12-13, Duration 2 m 33 s** (`CITECHMCP_LIVECITECT=1`, TRX `v32-live-6.trx`; Steps below)
- [x] Protocol/resource gate: `tools/list` == **55** exactly; `resources/list` advertises `citech://guides/hmi-design`; `resources/read` returns the ISA-101 / dark-slate guide (9,165 chars, `#0F172A` token present)
- [x] One atomic 25-op design batch applies through real Builder COM; `refs` map resolves all 18 handles; `inspect_graphics_page` round-trips page appearance (dark `#0F172A`, linked Template `blank` preserved before/after), typography, card styling, pipe/polygon vertices, Trend pens, and every V3.1 animation
- [x] `compile_project` succeeds with **`success=True, diagnostics=0`**; `configure_computer_setup` on the temp ini (dry-run byte-identical, live removes stale `[Page]Startup`); Runtime serves State 1 (`Pump_Run=0, Tank_Level=22, Reactor_Temp=32`) then State 2 (`Pump_Run=1, Tank_Level=84, Reactor_Temp=88`) from the live Modbus simulator; two screenshots differ by **29,293 pixels (2.21%)**
- [x] Two production bugs exposed by the live gate fixed minimally with offline regression tests (grouped-child verify exemption; `display_format` ⇒ numeric display type — see below)
- [x] Full offline suite passes (`dotnet build`/`dotnet test` x86, **1352 passed, 10 skipped, 0 failed**)
- [x] Machine left clean: zero leftover Citect processes (after the authorized foreign-session close below), real `MASTER.DBF`/`citect.ini` SHA-256 byte-identical before/after, pump simulator PID 9904 on `:1504` untouched, all temp roots deleted

## Close-out evidence (2026-12-13, this machine)

Starting state (recorded before anything ran): pump simulator `python` PID 9904 listening on `127.0.0.1:1504`; **one foreign orphaned session** — `SE.SCADA.RuntimeManager.BackEndHost` PID 10912 (started 11:01:28 today, parent dead, command line `-I"...Config\citect.ini" -SReactorOverview`) owning the machine's single Citect kernel; zero `CtDraw32`/`CitectIDE`/`Citect32`/`RuntimeManager`. Real `User\MASTER.DBF` SHA-256 `721F6CE2F0EA3EFEE87D2B75EB7D6606348703DC55E112B99E1092E811C152E2`; real `Config\citect.ini` SHA-256 `78E51D9D03813E533170B07F4B9DACAD5D9F124F47D0BBBA25D972B0B8E5B0F3` (both identical to the ADR-0021 Spike §10 recorded hashes). The gate run (run 6) used a fresh disposable temp root (`%TEMP%\CitechMcpLive17-<guid>\Data\User` + sibling `Data\Config\citect.ini`, new `RegistryVariant.DesignDemoV32` reusing the AnimDemoV31 lane **plus** the Spike §10 hygiene redirect: temp-ini `[CTEDIT] Config=` → temp `Data\Config` and `RUN=` → temp Project directory, alongside `USER=`/`Logs=`/`LASTDATABASE*`) and an in-process C# Modbus TCP simulator on an ephemeral `127.0.0.1` port (run 6: `54387`; never `:1504`). Final state: zero Citect processes, simulator untouched, both hashes unchanged, all temp roots deleted.

New opt-in test added to `tests/CitechMcp.Tests/LiveCitectTests.cs`: `Live_V32_ModernDarkThemeScadaLoop_VisualDesignDoneGate` (`[LiveFact]`, self-skips unless `CITECHMCP_LIVECITECT=1` + Studio/Builder closed; default offline run now skips **10** live tests). `LiveStdioClient` gained `ListResources`/`ReadResource`; `V31ModbusSimulator` gained the `Reactor_Temp` register (wire offset 1 = `40002`) via a 3-value `SetState` overload (V3.1 lane unchanged).

### Protocol & resource gate — PROVED LIVE

- `V32 tools/list count=55 (expected exactly 55).`
- `V32 resources/list uris=[citech://guides/hmi-design].`
- `V32 resources/read citech://guides/hmi-design: chars=9165 (ISA-101 + #0F172A tokens present).`

### Project & live Modbus setup — PROVED LIVE

`create_project(starter_style=situational_awareness)` → `starter_name='SA_Style_1_MultiRes'`; standalone topology (`Cluster1`/`DesignServer`); `provision_io_device(preset=modbus_tcp)` → MODNET/TCPIP `DesignBoard`/`DesignPort` with `OPTIONS=-I127.0.0.1 -P54387 -T`, unit `ADDR=1`; equipment `Plant` → `Plant.Design01`; tags `Pump_Run` (DIGITAL `00001`), `Tank_Level` (INT `40001`), `Reactor_Temp` (INT `40002`) on `DesignPLC`; Trend Tags via `bulk_upsert_trends`: `Tr_TankLevel` (expr `Tank_Level`), `Tr_ReactorTemp` (expr `Reactor_Temp`). Template search `total_count=636`; chosen `situational_awareness.blank@-HD1080` (source `SA_Include`). Symbol search (kind=symbol, query=pump) `total_count=182`; mandated pair verified in catalog: **`left_grey@pumps_base_large` (state 0) vs `left_green@pumps_base_large` (state 1)**.

### One atomic design batch (25 ops, `$ref` + inline `properties`) — PROVED LIVE

Authored in a single `mutate_graphics_page` batch on `DesignMain` (fresh-template layout `content_top=170 bottom_limit=1060`): `set_page_properties` (background `#0F172A`, title `V3.2 Modern Dark-Theme SCADA`, description `ISA-101 Visual Design Gate`); two rounded gradient cards (`SquareV3`, `corner_radius 12`, fill `#1E293B`, gradient `top_to_bottom #0F172A`, `line_width 2`, `line_color #334155`, `effect_3d raised/2`, `filled`) sent behind content via `arrange_objects(an:"$card", z_order:"back")`; typography (22pt bold `Segoe UI #38BDF8` title, 13pt bold `#94A3B8` card headers, 20pt bold centered `#F8FAFC` KPIs with `display_format "###.#"`); multi-bend `place_pipe` (4 vertices pump→vessel, `line_width 6`, fill `#06B6D4`, `effect_3d raised/2`) + closed `place_polygon` flow arrow (fill `#38BDF8`); `place_symbol_set` `left_grey→left_green@pumps_base_large` on `Pump_Run` with inline `scale_x/scale_y 1.5`; styled button (`button {type text, text "TOGGLE PUMP", font SA_Button, fill_up #2563EB, fill_down #1D4ED8}` + `touch` down/up + `access` tooltip `Toggle pump P-101`); tank `fill_level` (`#06B6D4` on `#0F172A`); status pill threshold `fill_color_animation` (state 0 `#EF4444` flash `#FACC15` `<50`, state 1 `#22C55E` `>=50`) + `alarm_indicator_style` via `set_properties an:"$status_pill"`; `display_states` `STANDBY`/`RUNNING`; `place_trend` (120 samples, 2 px/sample, pens `Tank_Level #06B6D4` / `Reactor_Temp #F59E0B`); legend badges grouped via `group_objects ans:["$legend_a","$legend_b"]`.

Verbatim verdicts:

- `V32 design batch refs: [main_card=4, tank_card=5, page_title=6, card_header=7, process_pipe=8, flow_arrow=9, pump_set=12, tank_vessel=13, status_pill=14, state_text=15, toggle_button=16, process_header=17, kpi_tank=18, kpi_reactor=20, live_trend=22, legend_a=23, legend_b=24, legend_group=26].`
- `V32 design batch applied=25 ops OK (single atomic batch).`

### `inspect_graphics_page` round-trip — PROVED LIVE

- `V32 inspect page_appearance: background=#0F172A title+description round-trip, template before='blank' after='blank' (merge-safe, Template intact).`
- `V32 inspect main_card: corner_radius=12 gradient top_to_bottom #0F172A effect_3d raised/2 line 2x#334155 round-trip OK.`
- `V32 inspect page_title: Segoe UI 22pt bold(1) #38BDF8 round-trip OK.` / card header `13pt bold #94A3B8`.
- `V32 inspect kpi_tank: 20pt bold center ###.# #F8FAFC display_value={"type":3,"values":["Tank_Level","","","",""]} round-trip OK.`
- `V32 inspect process_pipe: class Pipe, 4 vertices verbatim, line_width=6, effect_3d raised, fill #06B6D4 round-trip OK.`
- `V32 inspect flow_arrow: class PolyLineV2 closed=true points=[{"x":736,"y":548},{"x":798,"y":570},{"x":736,"y":592}] fill_color_hex='#38BDF8'`.
- `V32 inspect pump_set: mode=on_off frames [0:'left_grey@pumps_base_large', 1:'left_green@pumps_base_large'] scaled extent 88x97 (inline scale_x/scale_y=1.5 baked on save) round-trip OK.`
- `V32 inspect tank_vessel: fill_level Tank_Level 0..100 up bg #0F172A + fill #06B6D4 round-trip OK.`
- `V32 inspect pill threshold state0 present: {"index":0,"color":{"color":"#EF4444","flash_color":"#FACC15"},"limit":50,"operator":"<"}.`
- `V32 inspect status_pill: threshold fill_color_animation + alarm_indicator_style (frame #F59E0B border 3/4) round-trip OK. alarm_indicator={"enabled":false,"expr":"","frame_color":16096779,"border_width":3,"border_padding":4,"border_is_inside":false,"flag_enabled":true,"flag_location":5,"equip_hierarchy":1,"include":false}.`
- `V32 inspect state_text: display_states on_off [0 STANDBY, 1 RUNNING] round-trip OK.`
- `V32 inspect toggle_button: button type=0 text='TOGGLE PUMP' (fills write-only per ADR-0021 spike; block={"type":0,"text":"TOGGLE PUMP","text_font":"SA_Button","library":"","symbol_name":"","custom_fill_color":false}) + touch down/up + access tooltip round-trip OK.`
- `V32 inspect live_trend: samples=120 px=2 pens [Tank_Level #06B6D4, Reactor_Temp #F59E0B] round-trip OK. trend={"samples":120,"pixels_per_sample":2,"pens":[{"index":0,"expression":"Tank_Level","color":"#06B6D4"},{"index":1,"expression":"Reactor_Temp","color":"#F59E0B"}]}.`
- `V32 inspect legend_group: refs AN=26 class=Group (children legend_a present=False legend_b present=False post-save - absorbed-into-Group semantics recorded verbatim) - grouping round-trip OK.`

### Compile + configure — PROVED LIVE

`bulk_upsert_parameters`: `created=[{Page,Startup}], updated=[{MultiMonitors,StartupPageScreen1}]`. `pack_project: removed_records=0`. Compile (attempt 1 stale-RCW `0x800706BA`, attempt 2 after bridge reset — documented ADR-0015 semantics, same as #48): `V32 compile: success=True, diagnostics=0` — **0 ERROR/FATAL on the MODNET + dark-theme project**. `configure_computer_setup` on the temp ini: dry-run `startup_page_from_param='DesignMain', change_count=6` with stale `[Page]Startup OldStalePage->(removed)` in the diff and temp-ini SHA-256 byte-identical (asserted); live `operation_id='47c2fbddb8bf4460bdc004f6fc885966', change_count=6`, stale Startup removed with `ScanTime=250` preserved and `[Client]` written (asserted in ini text).

### Runtime + two screenshots — PROVED LIVE, with the keyless-machine + foreign-kernel caveats

`runtime_start` returned `ok=False` verbatim `validation_failed … CtAPI operation 'ctOpen probe' timed out after 15s … launched process pid 27360 is recorded` (the #41/#48 keyless verdict, unchanged). The harness clicked **OK only on our own tracked Runtime's demo modal** (`title='Error' texts=[OK | Cancel | No protection key found / Press OK to run in Demo Mode?]`, `dialog gone=True`). CtAPI then served live Modbus values:

- `V32 State1 poll: Pump_Run=0 Tank_Level=22 Reactor_Temp=32.` → `State1 SERVED` (18 simulator requests). Screenshot 1 (no-filter lane — SA Client titles carry no project name, #48): `dims=1536x864, bytes=29868`, saved to `…\scratch\v32-runtime-state1.png`.
- Simulator flipped to State 2; poll `Pump_Run=1 Tank_Level=84 Reactor_Temp=88` → `State2 SERVED`. Screenshot 2 (after the ~1.5 s redraw wait): `dims=1536x864, bytes=29685`, saved to `…\scratch\v32-runtime-state2.png`.
- `V32 RUNTIME_DARK_THEME_PROVED: State1 vs State2 screenshots differ by 29293 pixels (2.21% > 1% threshold) — scaled Symbol Set, fill level, threshold/flashing pill, display states, KPIs and Trend updated live.`
- `runtime_stop: ok=True`; teardown sweeps left `runtime pids after teardown: []` (before-set preserved). Simulator total: **90 Modbus requests**.

**Visual verdict (both PNGs read back in-run and inspected):** dark `#0F172A` canvas with two rounded-corner gradient cards; bold cyan `V3.2 Modern Dark-Theme SCADA` title; **grey** pump Symbol in State 1 switching to **green** in State 2; multi-bend pipe + arrow polygon connecting pump to vessel; tank at ~22 % cyan in State 1 rising to ~84 % in State 2; status pill in its flashing yellow phase (`#FACC15` flash of threshold state 0) in State 1, solid green (`#22C55E`) in State 2; `STANDBY` → `RUNNING` state text; KPI readouts `22`/`32` → `84`/`88` bold white; `TOGGLE PUMP` button legible in both. Known visual limitations (honest): the pump symbol sits slightly over its `Pump P-101` card-header baseline; pipe/polygon fills render dark at runtime despite inspect-proven stored TrueColors (`#06B6D4`/`#38BDF8`); Trend Object pens/samples are inspect- and compile-proven but the stills (taken seconds after start, flat-line values) do not discernibly show trend curves at screenshot scale; button custom fills remain write-only through the active `PropertiesButtonPutEx` dispid (ADR-0021 spike §5), so the button renders its default light face.

### Production fixes exposed by this gate (live rule applied)

1. **Grouped-child post-save verify false rollback (#54).** Run 2 failed at `phase=verify`: `AN 23 from operation 21 (place_primitive) is missing after PageSave re-enumeration` — grouping absorbs children into the Group on save, so their placement ANs legitimately vanish from re-enumeration (children `present=False` confirmed verbatim in the passing run). Fix in `GraphicsBuilderBridge` verify phase: ANs consumed by a same-batch `group_objects` are exempt (the Group AN itself stays presence-checked; same precedent as the lock exemption). Regression: `BridgeBatchVerifyExemptsGroupedChildrenAbsentAfterSave` (LayoutGroupingAndPagePropsTests) — **verified red without the fix, green with it**.
2. **`display_format` read back null on Text-class KPIs (#52).** Run 3 failed `Assert.Equal("###.#", null)`: the ADR-0008 heuristic maps Text-class objects to display type 4 (string), but `display_format` is only coherent/readable under numeric type 3. Fix in `DisplayTypeFromBag`: a present `display_format` selects Numeric (3) unless an explicit `display_value_type` was given. Regression: `BridgeDisplayValueWithFormatOnTextClassUsesNumericType` (VisualDesignStylingTests) — **verified red without the fix, green with it**; live KPI now round-trips `display_value={"type":3,...}` + `###.#`.

### Harness iterations (test-only defects found and fixed in-run; no production code involved)

1. Run 1 (FAIL at Studio bind, 1 m): modal `Could not initialize Tag Interface System` and no Builder child spawned. Root cause: the Spike §10 `Config=` redirect pointed Builder at an **empty** temp Config dir — the real Config dir carries `tagdriv.ini` + driver formats the Tag Interface reads at init. Harness now seeds the temp `Data\Config` with copies of the real (read-only-source) Config files before writing the temp ini over the copy (window-position transients still land temp-only). Note: copied files inherit read-only attributes, which blocked fixture-Dispose deletion in run 2 (`UnauthorizedAccessException on 'OFS.fmt'`) — seeding now clears attributes to `Normal`; one deferred root from an iteration run was deleted manually (final state: zero temp roots).
2. Run 3 (FAIL at KPI inspect): the `display_format` null above → production fix #2.
3. Run 4 (FAIL at compile): sole diagnostic `E2026 Invalid font name (PGBUTTON.DBF FONT, Line[1]:{Segoe} UI)`. Per the Citect compile-error help, PGBUTTON.FONT must name a **project-defined logical font** (`fonts.DBF` chain: `SA_Button`, `ButtonFont`, `System`, …); a literal face name is invalid there, while page typography fonts are not compile-validated (run 4 diagnostics=1 named PGBUTTON only). The gate therefore uses the chain-defined logical font `SA_Button` for the styled button (page typography keeps `Segoe UI`); documented in-code and here as a deviation from the literal ticket text — the 0-diagnostic compile gate wins. (A future hardening could fail-fast button fonts that are not chain-defined logical fonts.)
4. Run 5 (FAIL at Runtime polls): CtAPI reads returned `not_found` (status 424) for every tag with **0 simulator requests** — `ctOpen(NULL,NULL,NULL,0)` binds the machine's single kernel, which was owned by the pre-existing foreign `ReactorOverview` session (PID 10912, orphaned since 11:01). The user explicitly authorized closing PID 10912; it was closed (graceful close attempted first), real hashes verified byte-identical after the close, pump simulator untouched. Run 6 (clean kernel) is the recorded gate run.

### Offline closure

- Full offline suite (`CITECHMCP_LIVECITECT` unset): `dotnet build CitechMcp.sln -p:Platform=x86` **0 warnings / 0 errors**; `dotnet test …` **Passed: 1352, Skipped: 10 (live gates incl. the new V3.2 gate), Failed: 0, Total: 1362**.
- Live TRX: `v32-live-6.trx` — `Passed: 1, Duration: 2:33.271` (gate run 6; runs 1–5 are the harness iterations above).

### Remaining limitations (honest)

- **Keyless headless Runtime start still cannot complete cleanly**: `runtime_start` reports the CtAPI `ctOpen` probe timeout behind the demo-licence modal; spawn tree + owned-modal dismissal + tracked `runtime_stop` (which succeeded here) remain the bounded workaround on this machine class (Spike A / #41 / #48 verdict unchanged).
- **Single-kernel machine constraint**: CtAPI Lane A (`ctOpen(NULL,NULL,NULL,0)`) binds whichever kernel owns the machine; a foreign runtime session makes temp-runtime tag reads hit the foreign project. The gate now records the Citect before-set and preserves it; a foreign kernel must be closed (with owner consent) for the two-screenshot proof.
- **Button font must be a project-defined logical font** (`fonts.DBF` chain) or compile fails E2026; literal face names work only for page typography. Button custom fills remain write-only (ADR-0021 spike §5).
- **Visual polish notes**: pump symbol slightly overlaps its card header; pipe/polygon TrueColor fills are stored/inspect-proven but render dark in Runtime; Trend Object curves were not discernible in the stills (flat-line early samples). Aesthetic only; all values proven via CtAPI polls and inspect.
- Runtime side effects of the Step H launch (disclosed like #41/#48): log/trend artefacts under the real install `Data\`/`Logs\` roots referenced by the temp ini; no file under the real `User\` root was modified and both hashed production files are byte-identical.
