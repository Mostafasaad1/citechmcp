# 61: V3.3 live hardening & done gate (Guided 1920x1080 HMI, uncropped preview & live trends)

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/61](https://github.com/Mostafasaad1/citechmcp/issues/61)
**Parent:** [CitechMCP V3.3 Specification — Modular Skill Library, Visual QA Diagnostics & Runtime Fidelity](../specs/0006-citechmcp-v3-3-skills-visual-qa-and-fidelity.md) (spec 0006), ADR-0022 (with Phase-0 Spike Addendum)
**What to build:** Prove CitechMCP V3.3 end-to-end against real Citect SCADA 2018 R2 and an in-process Modbus TCP simulator (isolated temp `--user-root`, zero touches to real `MASTER.DBF`, real `citect.ini`, or the running user pump simulator on `127.0.0.1:1504`) via a new opt-in `[LiveFact]` test driving the real `CitechMcp.Server.exe` over stdio JSON-RPC — initialize/tools/resources/prompts protocol gate, `create_graphics_page(set_as_startup: true)`, ONE atomic guided `1920x1080` dark-theme batch (flat `SquareV3` buttons, real `TREND.DBF` pens, segmented arc gauge, pipe/polygon, Symbol Set, tank `fill_level`, `###.#` KPIs), `layout_diagnostics` QA, uncropped `preview_graphics_page(mode: "full")`, 0-error compile, and live Runtime proof with **visible plotted trend curves** from an oscillating simulator.
**Blocked by:** #57 (Phase-0 spike), #58 (guides/prompts), #59 (trend warnings / layout_diagnostics / set_as_startup), #60 (uncropped preview + pg index audit)
**Status:** ready-for-agent

- [x] Opt-in `[LiveFact]` `Live_V33_GuidedFullCanvasAndLiveTrendDoneGate` builds the isolated project `GuidedDemoV33` (SA starter) entirely through real `CitechMcp.Server.exe` stdio calls and passes live — **PASSED live 2026-12-14, Duration 4 m 12 s** (`CITECHMCP_RUN_LIVE_TESTS=1`, TRX `v33-live.trx`; Steps below)
- [x] Protocol gate: `initialize` advertises `tools`/`resources`/`prompts`; `tools/list` == **55** exactly; `resources/list` advertises all **6** `citech://guides/*` URIs and `resources/read` succeeds for each; `prompts/list` == the **4** prompts and `prompts/get` succeeds for `design_hmi_page` + `qa_graphics_page`
- [x] `create_graphics_page(set_as_startup: true)` writes BOTH `(Page, Startup)` and `(MultiMonitors, StartupPageScreen1)` with a `param.dbf` Snapshot Backup (verified via `list_parameters`)
- [x] One atomic **42-op** guided batch spans the true `1920x1080` canvas: flat dark `SquareV3`+`touch`+`Text` buttons, `place_trend` bound to real `TREND.DBF` tags with **zero** trend-pen warnings (Variable-Tag scratch pen proves the `did you mean Trend Tag 'Tr_V33_Level'` warning), clockwise-from-12° segmented arc gauge, multi-bend pipe + closed polygon, scaled Symbol Set, tank `fill_level`, `###.#` KPIs
- [x] `layout_diagnostics`: canvas **1920x1080**, coverage **82.3%**, `out_of_bounds=[]`, `clipped_objects=[]`, `text_overlaps=[]` (`text_overlap_count=0`)
- [x] Uncropped preview: `capture_source=clipboard_full`, `image/png`, **1920x1080**, `cropped=false`; bottom-right/right card pixels present
- [x] `pack_project` → `compile_project`: `success=True, diagnostics=0` (0 ERROR/FATAL, 0 `F4019`); `configure_computer_setup` dry-run byte-identical then live
- [x] Live Runtime with oscillating simulator: CtAPI served 15 distinct Level values; State1→State2 screenshots differ by **11,407 pixels (0.86%)**; exact pen-colour pixels inside the scaled Trend rect: State1 `#06B6D4=415, #F59E0B=1380`, State2 `#06B6D4=468, #F59E0B=1667` — **visible live plotted trend curves**
- [x] Production fixes exposed by this gate landed with offline regression tests (companion-aware startup lockout; preview lane-failure logging; EXCEPINFO scode capture — see below)
- [x] Full offline suite passes (`dotnet build`/`dotnet test` x86, **1578 passed, 11 skipped, 0 failed, 1589 total**)
- [x] Machine left clean: zero leftover Citect processes, real `MASTER.DBF`/`citect.ini` SHA-256 byte-identical before/after, pump simulator PID 9904 on `:1504` untouched, all temp roots deleted

## Close-out evidence (2026-12-14, this machine)

Starting state (recorded before anything ran): pump simulator `python` PID 9904 listening on `127.0.0.1:1504`; zero `CtDraw32`/`CitectIDE`/`CtCmp32`/`Citect32`/`RuntimeManager`. Real `User\MASTER.DBF` SHA-256 `EC071363A096A504D0864F854316C1BD884A79DD41ABBEDDF8479010FC1144FD`; real `Config\citect.ini` SHA-256 `D8138AC57C17D4768D792972B5584BF83932CF9142366CDDD718BAAE134D75A1` (4,898 B; both identical to the ADR-0022 Spike-recorded hashes). The passing run (run 19, TRX `v33-live.trx`, Duration **4:12.298**) used a fresh disposable temp root (`%TEMP%\CitechMcpLive17-<guid>\Data\User` + sibling `Data\Config\citect.ini`, `RegistryVariant.DesignDemoV32` lane reused under the `GuidedDemoV33` project name **plus** the Spike §10 hygiene redirect: temp-ini `[CTEDIT] Config=` → temp `Data\Config`, `DATA=` → temp `Data`, `RUN=` → temp Project directory, alongside `USER=`/`Logs=`/`LASTDATABASE*`) and an in-process C# Modbus TCP simulator on an OS-ephemeral `127.0.0.1` port (passing run: `53566`; asserted outside the Hyper-V excluded range 55123–55222 and never `:1504`). Final state: zero Citect processes (before-set `[]` == after-set `[]`), simulator untouched (same PID/start time), both hashes unchanged, all temp roots deleted.

New opt-in test added to `tests/CitechMcp.Tests/LiveCitectTests.cs`: `Live_V33_GuidedFullCanvasAndLiveTrendDoneGate` (`[LiveFact]`, self-skips unless `CITECHMCP_RUN_LIVE_TESTS=1` or `CITECHMCP_LIVECITECT=1` + Studio/Builder closed; default offline run now skips **11** live tests). `LiveStdioClient` gained `InitializeResult`, `ListPrompts`, `GetPromptResult`; `V31ModbusSimulator` gained the ticket #61 wave mode (`StartOscillation`/`SetPumpOn`: Level `50+35·sin(2πt/12s)`, Pressure `50+35·cos(2πt/12s)`); `LiveFixture` gained `LaunchStandaloneBuilderOnlyAndPoll` (+ `DismissBuilderDialogsContaining`) and the `DATA=` temp redirect.

### Protocol, guides & prompts gate — PROVED LIVE

- `V33 initialize capabilities={"logging":{},"prompts":{},"resources":{},"tools":{}}.`
- `V33 tools/list count=55 (expected exactly 55).`
- `V33 resources/list uris=[citech://guides/hmi-design, citech://guides/scada-bootstrap, citech://guides/hmi-layout-theme, citech://guides/pid-graphics, citech://guides/instrumentation-trends-alarms, citech://guides/visual-qa].`
- `resources/read` chars: hmi-design=4866, scada-bootstrap=7211, hmi-layout-theme=8548, pid-graphics=7702, instrumentation-trends-alarms=6484, visual-qa=5301.
- `V33 prompts/list names=[bootstrap_scada_project, design_hmi_page, wire_pid_and_animations, qa_graphics_page] (expected 4).`
- `V33 prompts/get design_hmi_page: chars=1293 (1920x1080 + layout guide present).` / `V33 prompts/get qa_graphics_page: chars=1160 (layout_diagnostics + visual-qa guide present).`

### Project bootstrap & `create_graphics_page(set_as_startup: true)` — PROVED LIVE

`create_project(starter_style=situational_awareness)` → `starter_name='SA_Style_1_MultiRes'`, directory=temp `GuidedDemoV33`; standalone topology (`Cluster1`/`GuidedServer`); `provision_io_device(preset=modbus_tcp)` → MODNET/TCPIP `GuidedBoard`/`GuidedPort` with `OPTIONS=-I127.0.0.1 -P53566 -T`, unit `ADDR=1`; equipment `Plant` → `Plant.Guided01`; tags `V33_PumpRun` (DIGITAL `00001`), `V33_Level` (INT `40001`), `V33_Pressure` (INT `40002`) on `GuidedPLC`; Trend Tags via `bulk_upsert_trends`: `Tr_V33_Level` (`EXPR=V33_Level`, `SAMPLEPER 00:00:01`), `Tr_V33_Pressure` (`EXPR=V33_Pressure`, `SAMPLEPER 00:00:01`); Cicode `GuidedPump.ci` (`V33PumpSet`/`V33PumpStop`, 149 bytes). Template search `total_count=636`; chosen `situational_awareness.blank@-HD1080` (source `SA_Include`). Symbol search (kind=symbol, query=pump) `total_count=182`; mandated pair verified: **`left_grey@pumps_base_large` (state 0) vs `left_green@pumps_base_large` (state 1)**.

Session lane (see Production fix 1 for why): Studio-first temp-ini session verified `ProjectSelected='GUIDEDDEMOV33'`, then fully closed; Builder relaunched **standalone** on the same temp ini and bind-only verified (`V33 standalone Builder lane: CitectIDE(companion)=1 CtDraw32=1 Citect32=0`). Then:

- `V33 create_graphics_page(set_as_startup:true): written=[{"section":"Page","name":"Startup","value":"GuidedMain"},{"section":"MultiMonitors","name":"StartupPageScreen1","value":"GuidedMain"}] param_backup_present=true operation_id='5e1c0444a1084bc9bf553e623fbf60d7'.`
- `V33 list_parameters (Page,Startup): value='GuidedMain' (own row).` / `V33 list_parameters (MultiMonitors,StartupPageScreen1): value='GuidedMain' (own row).`

### Guided full-canvas batch (42 ops, ONE atomic batch) — PROVED LIVE

Fresh-template geometry: `content_top=170 bottom_limit=1060`, `page_appearance` 1920x1080 template `blank` preserved. Batch: `set_page_properties` (bg `#0F172A`, title `V3.3 Guided Full-Canvas SCADA`); three full-canvas cards (process `x24 w640`, telemetry `x680 w1216` → right edge 1896, trend card `x24 w1872` to `y1052`); title/headers; multi-bend `place_pipe` (cyan `#06B6D4`, line 6, raised) + closed `place_polygon` arrow (`#38BDF8`); scaled Symbol Set (`scale 1.5`, extent 88x97) on `V33_PumpRun`; tank `fill_level` on `V33_Level`; segmented arc gauge (`CircleV2` arc `270..20` `#22C55E`, `20..60` `#F59E0B`, `60..90` `#EF4444`, line 10 — inspect round-trips `ellipse_style=arc start=270 end=20` verbatim for the green segment); KPIs (`Segoe UI` bold centered `###.#` `#F8FAFC`); `display_states` STOPPED/RUNNING; **flat dark buttons** `SquareV3` fill `#334155` / border `#475569` / `corner_radius 6` + `touch` (`V33PumpSet()` / `V33PumpStop()`) + centered bold `Text` labels at the `AttributeX` centre; **`place_trend` 60 samples × 10 px = 600px** bound to `Tr_V33_Level #06B6D4` / `Tr_V33_Pressure #F59E0B`.

Verbatim verdicts:

- `V33 guided batch refs: [process_card=4, telemetry_card=5, trend_card=6, page_title=7, pump_header=8, process_pipe=9, flow_arrow=10, pump_set=13, tank_vessel=16, kpi_level=17, tele_header=19, gauge_green=20, gauge_amber=21, gauge_red=22, gauge_num=24, kpi_pressure=27, state_text=28, btn_on=29, btn_on_label=30, btn_off=31, btn_off_label=32, live_trend=43].`
- `V33 guided batch applied=42 ops OK (single atomic batch).`
- `V33 guided batch trend-pen warnings: ZERO (asserted absent from envelope).`
- Variable-Tag scratch proof (temporary trend + delete, no residue): `V33 variable-tag pen warning PROVED: "did you mean Trend Tag 'Tr_V33_Level'" present in mutate envelope.` / `V33 temp Variable-Tag trend AN=44 deleted`.
- `V33 inspect live_trend: rect=(1281,796,591x242) samples=60 pps=10 pens [Tr_V33_Level #06B6D4, Tr_V33_Pressure #F59E0B] round-trip OK.` (591px read-back width = right-edge-anchored `samples×pps` minus border, per ADR-0022 Probe 3.)
- `V33 inspect btn_on (flat button): corner_radius=6 fill=#334155 line=#475569 round-trip OK. touch={"action":1,"expression":"V33PumpSet()",...,"down":{"expression":"V33PumpSet()",...}}.`

### `layout_diagnostics` & uncropped preview — PROVED LIVE

Verbatim (post-delete inspect):

```json
{"object_count":38,"content_bounds":{"min_x":21,"min_y":148,"max_x":1900,"max_y":1056},"text_overlaps":[],"text_overlap_count":0,"canvas_width":1920,"canvas_height":1080,"canvas_coverage_pct":82.3,"out_of_bounds":[],"clipped_objects":[]}
```

`V33 layout_diagnostics verdict: canvas=1920x1080 coverage=82.3% out_of_bounds=0 clipped=0 text_overlaps=0 (all asserted).` Content spans `x 21..1900, y 148..1056` — full-canvas fill, zero 20% dead margin (template header furniture supplies the top band).

Preview (captured in the relaunched Studio-first session after `pack_project`, before compile — see Harness iterations; attempt 1 hit the documented stale-RCW `0x800706BA`, attempt 2 rebound cleanly):

- `V33 preview data={"page_name":"GuidedMain","source_project":"GuidedDemoV33","mime_type":"image/png","width":1920,"height":1080,"capture_source":"clipboard_full","capture_width":1920,"capture_height":1080,"page_width":1920,"page_height":1080,"cropped":false}.`
- `V33 preview pixel proof: non-background px bottom-right(1600<x,900<y)=3442 right(1600<x)=92945 (both must be > 1000; bottom/right cards uncropped).`
- Saved to `…\scratch\v33-builder-preview.png` (56,365 bytes) and read back in-run: full 1920x1080 canvas with title, both top cards, segmented gauge, flat buttons, and the complete bottom trend card — no cropped rows.

### Pack, compile & configure — PROVED LIVE

- `V33 pack_project: removed_records=1.`
- `V33 compile: success=True, diagnostics=0, verbatim=[].` — zero diagnostics total (0 ERROR/FATAL, 0 `F4019` asserted).
- `configure_computer_setup` on the temp ini: dry-run `startup_page_from_param='GuidedMain', change_count=5` with temp-ini SHA-256 byte-identical (asserted); live `operation_id='567f476ab50149cdb9e538acb1079544', change_count=5`. (The seeded stale `[Page]Startup=OldStalePage` had already converged away during Studio relaunches — logged verbatim `contains stale …: False` — so the conditional-clearing assert is guarded on presence, as in prior gates.)

### Live Runtime + visible trend curves — PROVED LIVE

`runtime_start` returned the known keyless-machine pattern verbatim (`validation_failed … CtAPI operation 'ctOpen probe' timed out after 15s … launched_pid=18704`, `ini_switched=false`). The harness clicked **OK only on our own tracked Runtime's demo modal** (`title='Error' texts=[OK | Cancel | No protection key found …]`, `dialog gone=True`). The simulator wave was started before `runtime_start`; CtAPI then served live oscillating values:

- `V33 State1 SERVED: live oscillating CtAPI reads (distinct Level values=10: [16, 20, 23, 30, 41, 54, 63, 74, 82, 85]) after >=18s of Trend sampling.`
- Screenshot 1 (no-filter lane): `dims=1536x864`, saved to `…\scratch\v33-runtime-state1.png` (37,111 bytes).
- `V33 State1 trend pixels (scaled rect x=1025..1498 y=637..830 of 1536x864): #06B6D4=415px #F59E0B=1380px.`
- Pump flipped ON; `V33 State2 SERVED: V33_PumpRun=1 via live Modbus TCP; distinct Level values total=15.` Screenshot 2 saved to `…\scratch\v33-runtime-state2.png` (38,297 bytes).
- `V33 State2 trend pixels (same scaled rect): #06B6D4=468px #F59E0B=1667px.`
- `V31 pixel-diff [V33 State1 vs State2]: changed_pixels=11407 of 1327104 (0.86% changed).`
- `V33 RUNTIME_TREND_PROVED: State1 vs State2 differ by 11407 pixels (0.86%); trend pen pixels State1 [#06B6D4=415, #F59E0B=1380] State2 [#06B6D4=468, #F59E0B=1667] — visible live plotted curves at Runtime.`
- `runtime_stop: ok=True`; teardown left the before-set exact (`[]`); simulator total: **212 Modbus requests**.

**Visual verdict (all three PNGs read back in-run and inspected):** Builder preview shows the complete dark `#0F172A` 1920x1080 page — cyan title, process card (grey pump Symbol, multi-bend pipe + arrow, cyan tank), telemetry card (green→amber→red top-semicircle gauge, `###.#` KPI placeholders in Builder, STOPPED state text, two flat dark `PUMP ON`/`PUMP OFF` buttons with no Win32 grey chrome), and the full-width Live Trends card. Runtime State 1: grey pump, `STOPPED`, tank at 72%, KPIs `72`/`22`, trend pens plotted at bottom-right. Runtime State 2: **green** pump, `RUNNING`, tank fuller, KPIs `85`/`46`, trend pens still plotted with grown curves. Known visual limitations (honest): the pump symbol (bottom-anchored) slightly overlaps its card-header text baseline; the pipe renders dark in Builder/Runtime despite inspect-proven `#06B6D4` TrueColor (same rendering note as #55); the plotted trend curves look stepped/aliased in the stills (1 s SAMPLEPER vs 12 s wave + INT quantization — the cyan level pen is mostly a flat segment with one step in both stills, while the amber pressure pen shows a clear repeating wave); Builder KPIs show `###.#` placeholders (expected pre-Runtime).

### Production fixes exposed by this gate (live rule applied)

1. **Companion-aware `set_as_startup` Studio Lockout (runs 1–6).** Six live probes proved a bound Graphics Builder session on Citect 2018 R2 ALWAYS carries a `CitectIDE` Project Editor companion parented by `CtDraw32`: graceful Studio close took the Builder down (run 1), both standalone launch forms auto-spawned the companion (runs 2/5), force-killing Studio (run 3) or the companion (run 4), and gracefully closing the companion (run 6) all killed the Builder through the shared kernel. The plain any-`CitectIDE` lockout therefore made `create_graphics_page(set_as_startup: true)` unusable against any pre-bound Builder session (only the bridge-launch flow, which checks before launching, could pass — and that flow cannot bind a temp-registry project in isolation). Fix: scoped to the startup lane only, `ThrowIfStudioLockoutForStartup` now keys on the new `ICitectHostEnvironment.IsCitectStudioRunningOutsideGraphicsBuilder()` probe — a `CitectIDE` whose parent (via `NtQueryInformationProcess`) is `CtDraw32` is the Builder's companion, not an independent Studio session; any other/unprovable `CitectIDE` still blocks (conservative). All other Studio Lockout lanes keep the plain probe unchanged. *Consistency:* the accepted #59 bridge-launch flow already writes `param.dbf` with a companion alive inside the same call. Regressions: `SetAsStartupTrueWithOnlyGraphicsBuilderCompanionStudioPassesLockout` + `SetAsStartupTrueWithIndependentStudioStillBlockedWhenBuilderRunning` (`V33CoreFeaturesTests`) — **verified red without the fix (companion test fails `studio_lockout`), green with it**.
2. **Preview lane-failure logging (run 9).** `clipboard_full` failures were silently swallowed by the lane fallback (only surfaced when every lane failed), making the run-9 `0x80020009` undiagnosable. `CapturePreview` now logs accumulated lane failures (`LogWarning`) before falling through to `full_window`.
3. **EXCEPINFO scode capture (run 16).** Citect's VB6 components raise `DISP_E_EXCEPTION` with no BSTR description; `RawComDispatchInvoker.ReadExcepInfoDescription` now falls back to the EXCEPINFO `scode` (x86 offset 28), which named the failure `scode=0x80070006` (ERROR_INVALID_HANDLE) and led straight to the wedged-clipboard root cause below.

### Harness iterations (test-only defects found and fixed in-run; no production code involved beyond the three fixes above)

1. Runs 1–6 (session-shape probes documented in Production fix 1): closed-standalone, `/e` standalone, kill/close companion variants — all safe-failed BEFORE any create call (hashes verified unchanged after every run); resolved by the companion-aware lockout + standalone-Builder lane.
2. Run 7 (FAIL at `layout_diagnostics`): one `text_overlap` (Pressure label vs KPI, 56×13) — nominal 4px gaps read back as overlaps because Builder geometry shifts boxes (~13px). All Text/number_display pairs now keep ≥20px nominal gaps; run 8+ diagnostics clean.
3. Runs 8–18 (FAIL at preview `clipboard_full`): `PageThumbnailToClipboard` raised `0x80020009`/`scode=0x80070006` in every session form (standalone no-`/e`, standalone `/e`, relaunched Studio-first; short/int sizes; clean and dirty pages). Root cause isolated by spike-style STA probes in-test: the **machine clipboard was wedged open by an unrelated app** — `OpenClipboard` failed from every process (sequence stuck at 563 across an hour, ownerless, `clip.exe` = Access denied), while the ADR-0022 spike had succeeded hours earlier. The user freed the clipboard on request; run 19 probes then show `thumbnail OK return=(null/VT_EMPTY)` with the sequence advancing 563→583, and the production lane captured `clipboard_full` 1920x1080 verified. (The in-test probes' unsaved `DrawRectangle`s existed only in the relaunched editor session, were never saved, and the subsequent disk compile is `diagnostics=0`.)
4. Run 11+ (preview placement): first preview after the pack/relaunch split hits the documented stale-RCW `0x800706BA` (bridge resets by design); the gate now retries preview on that verbatim error (attempt 2 binds the relaunched Studio-first session — the spike-proven session form) and captures the preview there, after `pack_project` and before `compile_project`. This is a harness ordering detail only; the page content, diagnostics, and compile are unaffected.

### Offline closure

- Full offline suite (live env unset): `dotnet build CitechMcp.sln -p:Platform=x86` **0 warnings / 0 errors**; `dotnet test CitechMcp.sln -p:Platform=x86 --no-build` **Passed: 1578, Skipped: 11 (live gates incl. the new V3.3 gate), Failed: 0, Total: 1589**.
- Live TRX: `v33-live.trx` — `Passed: 1, Duration: 4:12.298` (gate run 19; runs 1–18 are the harness iterations above).

### Remaining limitations (honest)

- **Keyless headless Runtime start still cannot complete cleanly**: `runtime_start` reports the CtAPI `ctOpen` probe timeout behind the demo-licence modal; spawn tree + owned-modal dismissal + tracked `runtime_stop` (which succeeded here, `ok=True`) remain the bounded workaround on this machine class (#41/#48/#55 verdict unchanged).
- **Builder↔Studio companion coupling** (now handled for the scoped startup lane): any bound Graphics Builder carries a `CitectIDE` companion; the companion-aware probe is scoped strictly to `create_graphics_page(set_as_startup: true)` — all other Studio Lockout lanes remain plain-probe conservative, and parentage lookup failures fall back to blocking.
- **Machine clipboard health is an external precondition** for the `clipboard_full` lane: a wedged-open clipboard (third-party app) fails the lane with `ERROR_INVALID_HANDLE` and the fallback silently yields the cropped `full_window` capture — now logged with the scode, but the lane itself still needs a free clipboard (as the ADR-0022 spike had).
- **Visual polish notes**: pump symbol slightly overlaps its card header (bottom-anchor placement); pipe TrueColor fill is stored/inspect-proven but renders dark; trend curves are visibly plotted but stepped/aliased in stills (1 s sampling vs 12 s wave). Aesthetic only; all values proven via CtAPI polls, inspect, and exact-colour pixel counts.
- Runtime side effects of the launch lane (disclosed like #41/#48/#55): log/trend artefacts under the real install `Data\`/`Logs\` roots referenced by the temp ini; no file under the real `User\` root was modified and both hashed production files are byte-identical.
