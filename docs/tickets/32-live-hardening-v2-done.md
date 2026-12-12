# 32: Live hardening & V2 done gate

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/32](https://github.com/Mostafasaad1/citechmcp/issues/32)  
**Parent:** [CitechMCP V2 Specification](https://github.com/Mostafasaad1/citechmcp/issues/18) (#18)  
**What to build:** The V2 done gate on the canonical machine: a `LiveCitect` end-to-end run on disposable clones proving every V2 lane in one loop — alarms/categories/trends edits → Cicode file edits with an induced `.ci` compile error parsed to filename+line → compile clean → graphics lifecycle (copy/delete/overwrite) + full-res preview readable → Runtime start → simulator-polled tag verification (values + screenshot) → gated write/Cicode only in an explicitly gate-open run → stop → edit again (lockout lifted). Full offline suite green and the MCP Inspector handshake/list/call/resources check recorded.  
**Blocked by:** #23, #21, #26, #25, #27, #30, #22, #31  
**Status:** ready-for-agent

- [x] Single live run completes the loop above with the induced `.ci` error and induced tag error each surfacing as structured diagnostics (not timeouts or false-clean) — proved live 2026-12-12 closed-machine (Lanes 1–3 below); the Runtime tail of the loop (Lanes 4–5) remains open, see criteria 2–3
- [ ] Runtime reads track the simulator's changing values across two samples; screenshot shows the runtime page state
- [ ] Gated-write portion runs only in a server process launched with `--allow-runtime-writes` and the refusal without it is demonstrated first
- [x] Offline suite green (LiveCitect skipped by default), Inspector check recorded, spike verdicts reflected in ADRs/spec, and any remaining limitation is documented in the ticket close-out rather than left implicit

## Close-out evidence (2026-12-12, this machine)

Starting state (2026-12-12 close-out run, re-verified and never disturbed): zero Citect processes (`CitectIDE`/`CtDraw32`/`Citect32`/`RuntimeManager` all closed, user-authorized), pump simulator `python` PID 9904 listening 127.0.0.1:1504. Real `MASTER.DBF` SHA-256 `E21D694FDC9AAA6B6799B426B87F97FF31AC245822C8B090D96814BD8B048429` identical before/after. Final state identical: zero Citect processes, simulator untouched, hash unchanged; zero tag writes performed by this gate (see lane 5). (Earlier same-day gate attempt against the then-running user session is recorded in the lane 4/6 history below.)

New opt-in tests added to `tests/CitechMcp.Tests/LiveCitectTests.cs` (all self-skip unless `CITECHMCP_LIVECITECT=1`; lanes 1–3 also require Studio/Builder closed per the existing `[LiveFact]` guard, lanes 4–6 use the new `[RuntimeLiveFact]` guard requiring a Studio-launched Runtime): `Live_V2_AlarmsTrendsCicodeLoop_CompileAndInducedDiagnostics`, `Live_V2_GraphicsLifecycleFullResPreviewAndRichInspect`, `Live_V2_RuntimeReadOnlyLoopAgainstServingRuntime`, `Live_V2_RuntimeGatedWritesAcrossServerProcesses`, `Live_V2_RuntimeLifecycleRefusalsLeaveForeignRuntimeUntouched`. Default category run: 7 skipped (2 V1 + 5 new), 0 run.

### Lane 1 (alarms/trends) + Lane 2 (Cicode) — PROVED LIVE (closed machine, TRX-captured)

`Live_V2_AlarmsTrendsCicodeLoop_CompileAndInducedDiagnostics` **PASSED live** (Duration 1 m 34 s) with `CITECHMCP_LIVECITECT=1` and `--logger trx` (which captures xUnit `<StdOut>` for passing tests). Verbatim key evidence:

- Clean compile: `Live compile [lane1+2 clean]: success=True, diagnostics=1, raw_head='WARNING|Include|FILENAME|D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User\Include\CUSTFILE.DBF|W1018 File does not exist (W1018) {[USER]\Include\AlarmFilter.chm}'` (sole diagnostic is the pre-existing W1018 warning; no ERROR/FATAL).
- Induced `.ci` error surfaced as structured diagnostics naming the file at line 4: `severity=ERROR|code=E2041|table=...Live17Proj\Live32Loop.ci|record=4|field=|message=Operand expected (E2041)|context=Line[4]: x32 = ((1 + {{};} RETURN` (plus E2011 rows at records 4/5 and F4028).
- Raw Errlog rows (verbatim): `E_TYPE='ERROR' E_REC='0' E_PAGE='Live32Loop' E_FIELD='' E_TABLE='...Live17Proj\Live32Loop.ci' E_ERROR='Operand expected (E2041)' E_CONTEXT='Line[4]: x32 = ((1 + {{};} RETURN' E_TAG='Live17Proj'`.
- Induced tag error: tool strict refusal verbatim `validation_failed: Trend batch failed validation; no values were written.` with detail `Field 'expr' value 'Live32MissingTag' is a plain-token reference that does not resolve to a live Variable Tag NAME in the Project or its Include chain.` Trend-only compile verdict (recorded finding): `V2 lane1 trend-only induced verdict: compileSuccess=True, diagnosticMentionsTagOrTrend=False` — the compiler accepts an unknown plain trend EXPR silently, so the structured diagnostic for this class is the tool refusal.
- After-fix compile: `Live compile [lane1+2 after-fix]: success=True, diagnostics=1` (same sole W1018 warning). Fixes were applied via tools only (`bulk_upsert_trends` EXPR corrected to `LiveTag_Run`; valid Cicode restored via `write_cicode_file(overwrite:true)`).

Briefly: temp G3 project → topology/memory IO → custom numeric category `32` via `upsert_alarm_categories` → digital+analog+advanced `bulk_upsert_alarms` (unique equipment+item) → plain + expression `bulk_upsert_trends` → valid `write_cicode_file` → pack → Studio-first relaunch → compile/induce/fix loop above. Criterion 1 ticked on this evidence.

### Lane 3 (graphics lifecycle + full-res + rich inspect) — PROVED LIVE (closed machine, TRX-captured)

`Live_V2_GraphicsLifecycleFullResPreviewAndRichInspect` **PASSED live** (Duration 32 s, same TRX capture). Verbatim key evidence:

- Style-only create: `V2 lane3 main page created via lane='style-only': Live32Main.` → `V2 lane3 copy_graphics_page` → primitives placed `ANs=[4, 5, 6]`.
- Session-closed delete with decoy intact: `V2 lane3 delete_graphics_page: deleted_files=[Live32Scratch.ctg, Live32Scratch.ctF], deleted_pages_row=True.` and `V2 lane3 decoy sha256(after delete)=97F2F9EA83790450927ACF10355AF12334E59F47E47164AA12AB514EB815EFCA (unchanged=True).`
- Rich inspect: `V2 lane3 rich inspect verdict: Text text='Hello', SquareV3 keys-ok (no text fields), Button text='Start', Smoke library='BOILER'.` (genie identity via safe `genie_name` lookup; Text-family fields present only on Text).
- Full-res preview: `V2 lane3 preview full: capture_source='full_window', dims=1137x540, bytes=17385.` Thumbnail regression: `V2 lane3 preview thumbnail: capture_source='com_thumbnail', dims=200x110.` (BMP/PNG-aware dimension assertions.)
- Overwrite recreate: `V2 lane3 overwrite:true recreate: overwritten=True` (with `.bak` backups listed); final `list_graphics_pages` contains main+copy.

### Lane 4 (Runtime read-only loop) — NOT PROVED this run: temp-clone Studio Run spawned no Runtime (2-attempt timebox exhausted)

This run attempted the temp-isolated path only (never touching real `citect.ini`/`MASTER.DBF`): fresh temp clone of `PumpDemoLive` (`lane4b`, MASTER filtered to `[System, Include, Tab_Style_Include, Library_Controls, PumpDemoLive]` + placeholders) with a corrected temp ini (`[CTEDIT] USER`/`RUN`/`LASTDATABASEPATH`/`Logs` all redirected to temp; the prior `lane4a` ini left `RUN`/`LASTDATABASEPATH` pointing at the **real** project — fixed in temp only). Studio launched cleanly — note the launch-script root cause found en route: Python `subprocess.Popen([IDE, '-i"..."'])` list form escapes quotes via `list2cmdline` to `-i\"...\"`, producing the modal `The specified citect.ini file does not exist.`; passing a raw-string command line fixed it (verified `Win32_Process.CommandLine`: `...CitectIDE.exe" -i"C:\...\lane4b\Config\citect.ini"`, zero modal, title `PumpDemoLive - Citect Studio`, PID 7704 + spawned `CtDraw32` 10500).

Two focused Run-trigger attempts, verbatim outcomes:

- Attempt A (DPI-aware pixel click at `AID_RunButton` center 34,533): `SetCursorPos -> 1` but readback `cursor now (429, 762)` — click missed; no `RuntimeManager` after 48 s.
- Attempt B (UIA `InvokePattern` on `AID_RunButton`, rect `9,508,50x50`, help `Run the active project`, `enabled=True`): `INVOKE_OK`, after which `CitectIDE` (7704) + `CtDraw32` (10500) exited cleanly — temp `Logs\syslog.dat`: `2026-12-12 20:26:01.090 +02:00 Queue::Close Mem.Grp.0 0 Length=23` — with **no `RuntimeManager` or `Citect32` spawned** under the temp `-i` config. Temp project files unmodified (newest DBF/RDB 17:42); `Citect Runtime Manager` service `Stopped`; no Application-error events. Per the honesty guard the run stopped here: no further temp launches, real ini/MASTER untouched.

Earlier same-day evidence (user Runtime, since closed): screenshot proved live (`capture_source="runtime_window"`, PNG 215×120) while reads timed out (`ctapi_timeout`) against a degraded Runtime (IO/Alarm/Trend servers gone, `Demo Mode` Client) — see lane 6 history. **Runbook (unchanged):** user launches a healthy Runtime via real Studio Run on `PumpDemoLive` (full server set up, simulator on `:1504`), then `CITECHMCP_LIVECITECT=1 CITECHMCP_LIVE_RUNTIME_TAGS=Bool_MotorRun,Real_LevelPct,Real_SpeedRpm dotnet test --filter Live_V2_RuntimeReadOnlyLoopAgainstServingRuntime`. Criterion 2 stays unticked.

### Lane 5 (gated writes) — refusal PROVED live (earlier); gate-on write NOT RE-PROVED (no serving Runtime this run)

- Server WITHOUT `--allow-runtime-writes`: `runtime_write_tag` and `runtime_call_cicode("Version(0)")` both refused verbatim `validation_failed`, `reason=runtime_writes_disabled`, flag named, zero Runtime contact — proved live earlier (scripted subprocess driver and xUnit lane gate-off asserts).
- Server WITH `--allow-runtime-writes`: gate-on segment never reached a write — earlier its first tag read timed out (`ctapi_timeout`) against the degraded Runtime, and in this close-out run no Runtime was serving at all (lane 4 diagnostic), so by design **no write was attempted** and there is nothing to restore. The ADR 0016 Lane D spike write/read-back/restore proof on `Bool_MotorRun` stands as the connected-lane evidence; the production-path gate-on write remains to re-prove on a healthy Runtime. **Runbook:** healthy Runtime (lane 4 runbook) + `CITECHMCP_LIVECITECT=1 CITECHMCP_LIVE_WRITE_TAG=Bool_MotorRun dotnet test --filter Live_V2_RuntimeGatedWritesAcrossServerProcesses`. Criterion 3 stays unticked.

### Lane 6 (lifecycle refusals) — PROVED live (scripted driver + xUnit PASS)

Fresh server subprocess (owns nothing) against the user Runtime: `runtime_stop` → `validation_failed` / `reason=runtime_not_owned`; `runtime_start(PumpDemoLive)` → `validation_failed` / `reason=runtime_already_running` (`ini_switched=false`, zero launches). Runtime PID set `{13772, 20524}` identical before/after (plus Studio/Builder/simulator untouched). The xUnit lane `Live_V2_RuntimeLifecycleRefusalsLeaveForeignRuntimeUntouched` **passed live** in 16 s. No actual start/stop of a foreign Runtime was tested (per spec: only a session-owned Runtime may be stopped; none was launched). Not re-run in the 2026-12-12 close-out run (no Runtime serving; `[RuntimeLiveFact]` correctly skips) — prior PASS stands as the lane-6 evidence.

### Lane 7 (offline closure + Inspector) — PROVED

- Full offline suite (post-review close-out, `CITECHMCP_LIVECITECT` unset): `Passed: 757, Skipped: 7 (LiveCitect), Failed: 0, Total: 764` (`dotnet build` + `dotnet test CitechMcp.sln -p:Platform=x86`, 0 warnings, 0 errors, 43 s), including the three live-exposed regressions and 12 post-gate review regressions below.
- Inspector CLI (`npx -y @modelcontextprotocol/inspector --cli <CitechMcp.Server.exe>`, inspector-cli 2.13.0): handshake/initialize OK (protocol `2025-11-25`, `CitechMCP 0.1.0`), `tools/list` = 49 tools, `tools/call runtime_status` → `ok=true` data envelope, `resources/list` → `[]`. All PASS.

### Production fixes exposed live (three)

1. **Server shutdown hang after a faulted CtAPI worker** (`src/CitechMcp.Server/Program.cs`, earlier same-day). After any CtAPI timeout abandons the MTA worker wedged in a native call, the server logged `stdio transport stopped` on stdin close but the process did not exit (still running after 90 s; died only by host kill, exit code 1). Minimal fix: capture the transport exit code and `Environment.Exit(exitCode)` (transport already stopped; logger writes synchronously per line). Verified live: same probe exits `0` in 0.1 s after stdin close. Regression: `ProtocolStdioTests.RuntimeStatusCallThenCleanExit`.
2. **Trend create-time `STORMETHOD` blank → compiler E2140** (`src/CitechMcp.Core/Trends/TrendService.cs`). Live compiler error `E2140` ("The Storage Method is not defined") on tool-created trends: the lean domain shape exposes no `STORMETHOD`, so created records shipped it blank. Minimal fix: default `STORMETHOD = "Floating Point (8-byte samples)"` (majority shipped format) on **create only** (patches keep the existing value), written into both the merged record and raw DBF bytes. Regression: `TrendToolTests` create-default test. With this fix, Lane 1 trends compile clean live (above).
3. **`VerifyActivePage` stale-cache false-positive after Builder exit** (`src/CitechMcp.Server/GraphicsBuilder/GraphicsBuilderBridge.cs`). Cached `_verifiedPage` returned true after the Builder process had exited, so `delete_graphics_page` refused on a dead COM session (RPC `0x800706BA`) instead of taking its Core fallback. Minimal fix: always re-read live (unreachable Builder → "not the active page" + unverified). Regression: `GraphicsBuilderBridgeTests` stale-cache test. Lane 3 delete then passes live with decoy hash intact (above).

### Post-gate adversarial review fixes (seven, all with offline regressions)

1. **Dead COM RCW reset on RPC session loss + `VerifyActiveProject` cache removal** (`GraphicsBuilderBridge.cs`): `ResetComSessionOnSta()` releases/clears `_application` and session fields on `0x800706BA`/`0x800706BE` so subsequent Builder calls re-bind instead of invoking a dead RCW; stale cache fast-path removed from `VerifyActiveProject`.
2. **Bind-only `VerifyActivePage` / `VerifyActiveProject`** (`GraphicsBuilderBridge.cs`): never launches `CtDraw32.exe` when Builder is closed (e.g. `delete_graphics_page` on a closed machine).
3. **`--user-root` / `CITECHMCP_USER_ROOT` ini isolation** (`CtApiRuntimeAdapter.Lifecycle.cs`): `ResolveDefaultIniPath` honors CLI/env user-root overrides before Windows Registry `DefaultIniPath` and never falls back to the production registry INI when an override is active.
4. **PID-recycling guard in `runtime_stop`** (`RuntimeLifecycle.cs`, `CtApiRuntimeAdapter.Lifecycle.cs`): records `OwnedProcessIdentity` (PID, process name, UTC start time) and verifies identity before `IsRunning`/`RequestCloseMainWindow`/`Kill`.
5. **STA timeout late-completion guard** (`StaComQueue.cs`): guards `done.Set()` against `ObjectDisposedException` after caller timeout (mirroring `MtaWorkerQueue`).
6. **Clipboard preview Lane 2 P/Invoke + catch** (`ClipboardImageReader.cs`, `GraphicsBuilderBridge.cs`): fixed `IsClipboardFormat` → `IsClipboardFormatAvailable` and caught `Exception` around `_clipboardReader()` so failures fall through to `preview_failed`.
7. **UTF-8 BOM handling in `citect.ini`** (`CtApiRuntimeAdapter.Lifecycle.cs`): `DecodeIniBytes` strips UTF-8 BOM (preventing first-line `[CtEdit]` miss) and `EncodeIniBytes` preserves the BOM byte-for-byte.

### Docs disposition

No ADR/spec/glossary edits: no verdict contradicts ADR 0009/0012–0017. Lanes 1–3 are now proved live closed-machine (TRX-captured verbatim above), superseding their earlier blocked records; lane 3's full-res/restore behavior is thereby re-proved live beyond the ADR 0015 Lane A spike. The degraded-Runtime CtAPI hang, the temp-`-i` Studio-Run no-spawn diagnostic (lane 4), and the three production fixes are environment/implementation findings recorded above, not changes to the spike verdicts (ADR 0016 Lane D remains the healthy-Runtime evidence; lanes 4/5 explain why the production-path read/write loop could not be re-proved verbatim at gate time and give the exact re-run commands). V1 mirrors 04/12/14/16/17 keep their remaining unchecked items except where lanes 1–3 above directly prove them.
