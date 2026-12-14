# 67: V3.4 live hardening & done gate (Operator-Grade HMI & Gold-Standard Reference Showcase)

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/67](https://github.com/Mostafasaad1/citechmcp/issues/67)
**Parent:** [CitechMCP V3.4 Specification — Operator-Grade HMI Geometry, Honest Visual QA & Procedural Skills](../specs/0007-citechmcp-v3-4-operator-grade-hmi.md) (spec 0007), ADR-0023 (with Phase-0 Spike Addendum)
**What to build:** Prove CitechMCP V3.4 end-to-end live on two lanes: (1) an opt-in `[LiveFact]` `Live_V34_OperatorGradeHmiDoneGate` building the isolated temp-`--user-root` project `OperatorDemoV34` entirely through real `CitechMcp.Server.exe` stdio calls (zero `MASTER.DBF`/`citect.ini` edits inside the gate), and (2) the gold-standard showcase `examples/operator-hmi-v34/` (`OperatorHmiV34` in the real workspace, stdlib Modbus simulator on `127.0.0.1:1516`, idempotent driver, saved `overview-batch.json` recipe, Builder + two Runtime screenshots). Both lanes share the same `isa101_dark` operator-grade layout: clean `standard.blank` 1920×1080 canvas, 72 px header / 56 px footer, PolyLineV2 runs, `MovementHorizontal` pointer, full-width TREND.DBF trend, safe START/STOP with privilege + interlock, `UnitOverview` ↔ `UnitControl` — and both must pass `LayoutDiagnostics v2` with zero defects.
**Blocked by:** #63 (Phase-0 spike), #64 (theme.json + diagnostics v2), #65 (geometry ergonomics), #66 (guides/skills/layout_grid)
**Status:** ready-for-agent

- [x] Opt-in `[LiveFact]` `Live_V34_OperatorGradeHmiDoneGate` builds the isolated project `OperatorDemoV34` entirely through real stdio calls and passes live — **PASSED live 2026-12-14, TRX `v34-live.trx`, Duration 4:31.681** (`CITECHMCP_RUN_LIVE_TESTS=1`; evidence below). Default offline run now skips **12** live tests.
- [x] Protocol gate: `tools/list` == **55**; `resources/list` advertises all **7** `citech://guides/*` URIs incl. `theme.json` (tokens asserted) and `resources/read` succeeds for each; `prompts/list` == **5** incl. `layout_grid` (overview header/footer + faceplate_card 896×712 asserted) and `qa_graphics_page` (20-point rubric `>= 16/20` asserted)
- [x] `create_graphics_page(template_name: "standard.blank", set_as_startup: true)` writes BOTH startup keys; second page `UnitControl` from the same locked blank lane; zero 150 px SA band (`template=blank`, full `y=24..1056` content)
- [x] One atomic **98-op** overview batch + one atomic **51-op** faceplate batch: flat cards/buttons (no `effect_3d`), PolyLineV2 runs touching ports, `anchor: "top_left"` grey pump Symbol Set, tank `fill_level` `#0E7490`, `MovementHorizontal` pointer (inspect `0..100 -> 0..536px`), `place_trend fit_width` samples=120 on TREND.DBF pens `Tr_V34_Level #38BDF8` / `Tr_V34_Pressure #C084FC` with **zero** trend-pen warnings, `access` privilege `"2"`, Cicode interlock `V34PumpStart/V34PumpStop`
- [x] `LayoutDiagnostics v2` fully clean on BOTH pages: `object_overlaps=[]`, `text_overlaps=[]` (counts 0), `out_of_bounds=[]`, `clipped_objects=[]`, `pipe_endpoints_unattached=[]`, `off_palette_colors=[]`, `contrast_issues=[]`, `active_theme=isa101_dark`, occupancy **67.6%** (overview) / **36.8%** (faceplate), coverage **93.3%**
- [x] Uncropped preview: `capture_source=clipboard_full`, 1920×1080, `cropped=false` (bottom-right non-background px=42,123 in the isolated gate; driver preview 1920×1080 likewise)
- [x] `pack_project` → `compile_project`: `success=true`, 0 ERROR/FATAL (driver `diagnostic_count=0`); `configure_computer_setup` dry-run byte-identical then live (temp ini in the gate; real ini in the driver lane)
- [x] Live Runtime two-state proof (both lanes): State 1 Quiet Normal → State 2 Active Run + P1 alarm. Pointer centroid moved **188.0 px** (PV 42→86, expected ±1.4 px); banner `#DC2626` px 0 → 11,223; tank `#0E7490` px 16,523 → 33,623 (driver) / 33,433 (gate); trend pens State1 `[388,388]` → State2 `[656,666]` exact-colour px (driver) / `[1067,1108]` → `[1238,1288]` (gate, oscillation warm-up sampled); pixel diff 38,664 px (2.91%)
- [x] Gold-standard showcase `examples/operator-hmi-v34/` complete: `plc_simulator.py --self-test` PASS, driver exit 0, `overview-batch.json` saved, 3 PNGs (Builder + 2 Runtime) visually inspected and iterated (see Harness iterations)
- [x] Full offline suite passes (`dotnet build`/`dotnet test` x86, **1724 passed, 12 skipped, 0 failed, 1736 total**), 0 warnings / 0 errors
- [x] Machine left clean: zero Citect processes, port 1516 free, pump simulator PID 9904 on `:1504` untouched, gate real-file hashes byte-identical before/after, `OperatorHmiV34` compiled clean (0 diagnostics) and ready in Citect Studio

## Close-out evidence (2026-12-14, this machine)

Gate lane: disposable temp root (`%TEMP%\CitechMcpLive17-<guid>\Data\User` + sibling `Data\Config\citect.ini`, `RegistryVariant.DesignDemoV32` under the `OperatorDemoV34` name) + in-process C# Modbus simulator on an OS-ephemeral loopback port. Real `MASTER.DBF` SHA-256 before/after the gate: `3C8074F872456FA1B8833DF04339D2A2C51B55A964234F82E179300633F90860` (identical); real `citect.ini`: `7DD7FCE10E596FE78AC7F475FE58C579177A2AB5435151416DD498E30F724E2D` (identical). (Hashes differ from the ADR-0022-era values because the showcase driver lane legitimately registered `OperatorHmiV34` and ran `configure_computer_setup` against the real ini — the gate itself edits neither.) Pump simulator PID 9904 untouched (same name/start). Final: zero Citect processes.

New test added to `tests/CitechMcp.Tests/LiveCitectTests.cs`: `Live_V34_OperatorGradeHmiDoneGate` reusing the V3.3 isolated stdio harness (`LiveStdioClient.StartIsolated`, temp ini redirection, `V31ModbusSimulator` extended with the #67 frozen state `SetV34State(pump, cmd, alarm, level, pressure, setpoint)` + alarm/cmd coils + setpoint register 40003 — backward-compatible additions).

### Protocol, guides & prompts gate — PROVED LIVE

- `V34 tools/list count=55 (expected exactly 55).`
- `V34 resources/list uris=[citech://guides/hmi-design, citech://guides/scada-bootstrap, citech://guides/hmi-layout-theme, citech://guides/pid-graphics, citech://guides/instrumentation-trends-alarms, citech://guides/visual-qa, citech://guides/theme.json].` (7 resources; theme.json tokens `isa101_dark/#0F172A/#DC2626` asserted)
- `V34 prompts/list names=[bootstrap_scada_project, design_hmi_page, layout_grid, wire_pid_and_animations, qa_graphics_page] (expected 5).`
- `V34 prompts/get layout_grid(overview): chars=1287 (header/footer/rects present).` / `layout_grid(faceplate): chars=1242 (faceplate_card 896x712 present).` / `qa_graphics_page: chars=2904 (20-point rubric >=16/20 present).`

### Pages, batches & diagnostics — PROVED LIVE

- `V34 create_graphics_page(UnitOverview, standard.blank, set_as_startup): both keys written.` + `UnitControl` from `standard.blank` OK. Appearance: `1920x1080 #0F172A template=blank` (zero SA band).
- Template lane evidence: the catalog lists STANDARD.CTT contents with resolution suffixes (`blank@XGA`…); `template_name: "standard.blank"` resolves style `STANDARD` (stem of `STANDARD.CTT` in the Include chain) + template `blank` → `PageNew("Include","STANDARD","blank",2,true,true)` — the ADR-0023 Probe 3 locked form. The driver verifies the STANDARD library is present and uses the locked ref verbatim.
- `V34 overview batch: applied=98 ops, refs=90 resolved, trend-pen warnings ZERO.` / `V34 UnitControl batch: applied=51 ops, refs=47 resolved.`
- `V34 layout_diagnostics[UnitOverview]={"object_count":90,"content_bounds":{"min_x":24,"min_y":24,"max_x":1897,"max_y":1057},"text_overlaps":[],"text_overlap_count":0,"object_overlaps":[],"object_overlap_count":0,"canvas_width":1920,"canvas_height":1080,"canvas_coverage_pct":93.3,"out_of_bounds":[],"clipped_objects":[],"occupancy_coverage_pct":67.6,"card_emptiness":[{…tank 0% empty…}],"pipe_endpoints_unattached":[],"off_palette_colors":[],"active_theme":"isa101_dark","contrast_issues":[]}` (full JSON in TRX output)
- `V34 layout_diagnostics[UnitControl]={…"object_count":47…"occupancy_coverage_pct":36.8…"off_palette_colors":[],"contrast_issues":[]}` — faceplate modal card `empty_area_pct 54.4` is the modal context area by design (populated by the faceplate cluster + tiles + buttons).
- Round-trips: `live_trend rect=(128,744,1310x216) samples=120 pens [Tr_V34_Level #38BDF8, Tr_V34_Pressure #C084FC]` (1310px = 71% of the 1872px trend card, ≥60% asserted); `analog_pointer movement.horizontal V34_Pressure 0..100 -> 0..536px`; `alarm_banner state1 #DC2626`; `btn_start_bg access privilege='2'`; `tank_vessel fill_level V34_Level + fill #0E7490`; `pump_set bounds=(101,216,115x128)` (the +61px anchor landing offset compensated at request time).

### Preview, compile & configure — PROVED LIVE

- Gate: `V34 preview data={…"capture_source":"clipboard_full",…1920x1080…,"cropped":false}` + `preview PROVED clipboard_full 1920x1080 uncropped (bottom-right non-bg px=42123)`.
- Driver: `capture_source=clipboard_full`, PNG 1920×1080, 94,305 bytes.
- `V34 compile verdict: success=true, 0 ERROR/FATAL (asserted).` Driver compile: `success=True diagnostics=0`.
- `V34 configure dry_run left temp ini bytes UNCHANGED (sha256 identical).` Driver configure (real ini, MCP lane): dry-run then live, `startup_page_from_param='UnitOverview'`.

### Live Runtime two-state proof — PROVED LIVE (both lanes)

- Gate: `V34 RUNTIME_TWO_STATE_PROVED: pointer moved 188.0px; banner red 0 -> 11223; tank teal 16523 -> 33433; trend pens S1 [1067,1108] S2 [1238,1288]; pixel diff=41498px.` Pointer centroids: State1 982.6 (expected 983.3, PV=42), State2 1170.6 (expected 1172.0, PV=86). Simulator served 313 Modbus requests.
- Driver (scripted REAL/CDAB): CtAPI State1 `{PumpRun 0, Alarm 0, Cmd 0, Level 38, Pressure 42, Setpoint 50}` → State2 `{1,1,1,76.5,86,50}`; pointer 217 near-white px each state, centroids 982.6/1170.6; trend exact px S1 `[388,388]` S2 `[656,666]`; banner 0 → 11,223; tank 16,523 → 33,623; diff 38,664 px (2.9134%); `runtime_stop ok=True`; 42 s State1 sampling so curves span ~45% of the trend width.

### Visual verdict (Builder + Runtime PNGs read back and inspected)

Builder preview: full 1920×1080 dark page — header with quiet banner + tabs, process card (grey pump, teal PolyLineV2 run + arrows, tank), analog card (bar + SP tick + parked pointer + PV/SP/DEV placeholders), blue START / dark STOP flat buttons with centered labels, commanded/actual/interlock readouts, full-width trend card with labels + legend, footer with COMMS/PRIVILEGE. Runtime State 1: `NO ACTIVE ALARMS`, pointer just left of the SP tick (PV 42.0, DEV −8.0), tank 38%, flat trend pens plotting. Runtime State 2: red `P1 [!] HIGH HEADER PRESSURE — ACK` banner, pointer right of SP (PV 86.0, DEV +36.0), tank 76.5%, RUNNING lamp lit white, `RUNNING — START INHIBITED` permissive, stepped trend curves. 20-point rubric self-score: 19/20, zero 0s (criterion 7 alarm presentation scored 1: steady P1 banner, no unack-flash or bad-quality cue demonstrated live; criterion 8 trend: Builder placeholder weave noted, Runtime curves proven).

### Harness iterations (defects found and fixed in-run; no production code changed)

1. Driver run 1: catalog search for a literal `standard.blank` entry fails (catalog names carry `@resolution` suffixes). Fixed by verifying the STANDARD library and using the locked resolution form `standard.blank` (same lane the bridge resolves).
2. Driver run 2: `off_palette_colors=[#000000 on ANs 25,27,31,87]` — the two open PolyLineV2 runs (default black fill), the pump Symbol Set, and the Trend object all read back default `#000000`. Fixed by giving open runs explicit `fill_color #0E7490 + filled:false`, the Set `fill/line #1E293B`, and the Trend a `set_properties` fill `#0F172A` / line `#334155`. Also compensated the Set anchor landing offset (+61px: requested y=155 lands the pump top at 216; faceplate y=235 → top ≈296, state text moved to 408).
3. Driver runs 3–4: in-session inspect returned `#000000` on 59 ANs (Ex-colour read-lane artifact in the mutating session) while a fresh session read the saved page fully clean. Fixed with a detected-signature session recycle + re-inspect (once); genuine few-object entries still fail loudly. The C# gate has the same retry (plus the documented stale-RCW 0x800706BA retry, run 1 FAIL → run 2 PASS).
4. Driver run 5 screenshot review: (a) START/STOP rendered as hatched light-grey boxes at Runtime — the `access.disable` grayed style (insufficient-privilege) overrides the flat fills. Fixed by dropping the disable block (privilege `"2"` metadata + Cicode interlock + feedback remain; see showcase README). (b) `TO HEADER` label clipped behind the pressure tile — moved to (832,580). (c) Trend curves were a right-edge sliver after 20 s — State1 sampling wait raised to 42 s (State2 20 s).

### Offline closure

- `dotnet build CitechMcp.sln -p:Platform=x86`: **0 warnings / 0 errors**.
- `dotnet test CitechMcp.sln -p:Platform=x86 --no-build` (live env unset): **Passed: 1724, Skipped: 12 (live gates incl. the new V3.4 gate), Failed: 0, Total: 1736**.
- Live TRX: `v34-live.trx` — `Passed: 1, Duration: 4:31.681` (gate run 2; run 1 is the stale-RCW harness iteration).
- Showcase driver: exit 0 (`examples/operator-hmi-v34/driver-result.json` during the run; transient, not committed). Screenshots: `builder-preview.png`, `runtime-state1-normal.png`, `runtime-state2-alarm.png` (+ scratch copies `v34-builder-preview.png`, `v34-runtime-state1.png`, `v34-runtime-state2.png`).

### Remaining limitations (honest)

- **Alarm flash / data-quality cues not live-demonstrated**: the P1 banner is steady red (white-on-yellow flash would fail WCAG contrast checks by design), and the footer badge stays `COMMS: GOOD` under good comms. Rubric criterion 7 therefore scores 1/2.
- **In-session Ex-colour read artifact**: inspecting in the same Builder session that just mutated can return every Ex colour as `#000000`; both harnesses recycle once and re-inspect the saved page (the artifact signature — a single `#000000` entry on >20 ANs — is distinguished from genuine off-palette defects, which still fail).
- **Symbol Set anchor landing offset**: `place_symbol_set(anchor:"top_left")` lands the bbox ~61 px below the requested y on this install (native frame height); the showcase/gate compensate at request time. Root-cause is in the bridge anchor delta math (deferred production follow-up; not changed here).
- **Builder trend placeholder**: the Builder preview draws a sine weave inside the Trend Object; live curves exist only at Runtime (proven). Builder also shows `###.#` placeholders, parked pointer, and full tank — expected per `visual-qa`.
- **Keyless Runtime start** still uses the bounded spawn + owned-modal-dismissal + tracked `runtime_stop` lane (unchanged from #41/#48/#55/#61 verdicts); both lanes passed first-try `runtime_start` this run.
