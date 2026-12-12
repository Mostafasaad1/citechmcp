# 32: Live hardening & V2 done gate

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/32](https://github.com/Mostafasaad1/citechmcp/issues/32)  
**Parent:** [CitechMCP V2 Specification](https://github.com/Mostafasaad1/citechmcp/issues/18) (#18)  
**What to build:** The V2 done gate on the canonical machine: a `LiveCitect` end-to-end run on disposable clones proving every V2 lane in one loop — alarms/categories/trends edits → Cicode file edits with an induced `.ci` compile error parsed to filename+line → compile clean → graphics lifecycle (copy/delete/overwrite) + full-res preview readable → Runtime start → simulator-polled tag verification (values + screenshot) → gated write/Cicode only in an explicitly gate-open run → stop → edit again (lockout lifted). Full offline suite green and the MCP Inspector handshake/list/call/resources check recorded.  
**Blocked by:** #23, #21, #26, #25, #27, #30, #22, #31  
**Status:** ready-for-agent

- [ ] Single live run completes the loop above with the induced `.ci` error and induced tag error each surfacing as structured diagnostics (not timeouts or false-clean)
- [ ] Runtime reads track the simulator's changing values across two samples; screenshot shows the runtime page state
- [ ] Gated-write portion runs only in a server process launched with `--allow-runtime-writes` and the refusal without it is demonstrated first
- [x] Offline suite green (LiveCitect skipped by default), Inspector check recorded, spike verdicts reflected in ADRs/spec, and any remaining limitation is documented in the ticket close-out rather than left implicit

## Close-out evidence (2026-12-12, this machine)

Starting state (re-verified, never disturbed): user Studio `CitectIDE` PID 8296, Builder `CtDraw32` PID 24412, RuntimeManager 13772 + BackEndHost 20604 + Client `Citect32` 20524 (`Demo Mode` title) serving `PumpDemoLive`, pump simulator `python` PID 9904 listening 127.0.0.1:1504. Real `MASTER.DBF` SHA-256 `E21D694F…48429` identical before/after. Final process list identical to the starting list; zero tag writes were performed by this gate (see lane 5).

New opt-in tests added to `tests/CitechMcp.Tests/LiveCitectTests.cs` (all self-skip unless `CITECHMCP_LIVECITECT=1`; lanes 1–3 also require Studio/Builder closed per the existing `[LiveFact]` guard, lanes 4–6 use the new `[RuntimeLiveFact]` guard requiring a Studio-launched Runtime): `Live_V2_AlarmsTrendsCicodeLoop_CompileAndInducedDiagnostics`, `Live_V2_GraphicsLifecycleFullResPreviewAndRichInspect`, `Live_V2_RuntimeReadOnlyLoopAgainstServingRuntime`, `Live_V2_RuntimeGatedWritesAcrossServerProcesses`, `Live_V2_RuntimeLifecycleRefusalsLeaveForeignRuntimeUntouched`. Default category run: 7 skipped (2 V1 + 5 new), 0 run.

### Lane 1 (alarms/trends) + Lane 2 (Cicode) — BLOCKED by user session, test added not run live

Mode attempted: (a) report-blocked + (b) temp-isolated. A subprocess server with `--user-root <temp>` calling `create_project` refused verbatim `studio_lockout` (`Citect Studio is running; configuration-table writes are blocked (Studio Lockout).`, `reason=studio_running`) and created nothing — temp-root isolation does **not** bypass the process-global Studio/Runtime lockouts (by design), and `diagnose_environment` reported `studio_running=true, graphics_builder_running=true, runtime_running=true, studio_lockout_active=true, runtime_lockout_active=true`. The new lane-1/2 test therefore could not execute live without closing the user's Studio/Runtime, which this gate must never do. The test itself encodes: temp G3 project → topology/memory IO (existing DBF sequence) → custom category via `upsert_alarm_categories` → digital+analog+advanced `bulk_upsert_alarms` → plain + expression `bulk_upsert_trends` → valid `write_cicode_file` → pack → Studio-first relaunch → compile clean (success, no ERROR/FATAL) → induced broken `.ci` (assert diagnostic table names the `.ci`, record = line 4 from `E_CONTEXT Line[4]`, raw Errlog rows dumped verbatim) + induced missing-tag trend (tool strict refusal verbatim, then raw-appended row so the compiler surfaces it) → fixes via tools only → compile clean again. **Runbook:** close Studio, Builder and Runtime (user-authorized), then `CITECHMCP_LIVECITECT=1 dotnet test --filter Live_V2_AlarmsTrendsCicodeLoop`. Unproven-live risk inside the test: the exact compiler token for an unknown trend-EXPR tag (assert accepts tag or trend name in the new diagnostics; verbatim rows are printed either way).

### Lane 3 (graphics lifecycle + full-res + rich inspect) — BLOCKED by user Builder, test added not run live

The user Builder (PID 24412, real ini) makes any temp Studio-first launch unsafe (single-instance COM binds to the user session, ADR 0007), so no temp Builder was launched. The new test encodes: style-only create (explicit/blank fallbacks reported if style-only fails live) → `copy_graphics_page` → primitive mutate (Text/SquareV3/Button) → scratch create → session-closed `delete_graphics_page` (the coordinated Core fallback correctly takes Studio Lockout while Studio runs, per its tool contract — delete therefore runs with the temp session closed, files+row gone asserted, source `.ctF` decoy SHA-256 asserted unchanged) → Example/Smoke stage → rich `inspect_graphics_page` gated-field assertions (Text-family fields only on Text, none on SquareV3, button sub-object, Smoke genie identity) → `preview_graphics_page(mode:"full")` asserting `capture_source=full_window`, dims > 200×110, PNG IHDR match (restore-first is the minimized-window behavior, ADR 0015 Lane A) → `mode:"thumbnail"` 200×110 regression → `overwrite:true` recreate. **Runbook:** same closed-machine runbook as lane 1 (`Live_V2_GraphicsLifecycleFullResPreviewAndRichInspect`).

### Lane 4 (Runtime read-only loop) — PARTIAL: screenshot proved live; reads BLOCKED by degraded user Runtime

Against the already-running user Runtime (Studio-Run is the documented launch, ADR 0016 Lane C; no temp-project Runtime was launched — the lane-4-as-written temp-serve path remains blocked-not-proven, and `runtime_start` for a named temp project still has no documented CLI):

- `runtime_status` → `running=true, connected=false`, servers `[RuntimeManager 13772, Citect32 20524 "Demo Mode"]`, `ctapi_load_error="CtAPI operation 'ctOpen probe' timed out after 15s on the MTA worker…"`.
- `runtime_read_tags` (2 samples planned) → `internal_error` / `reason=ctapi_timeout` on every attempt (15s probe; reads 75s/60s/30s across calls and across two fresh server processes).
- `runtime_capture_screenshot` → **proved live**: `capture_source="runtime_window"`, PNG 215×120, 5640 bytes, IHDR dims match.

Root cause is environment state, not the adapter (which timed out honestly, faulted and rebuilt its worker): the PumpDemoLive IO/Alarm/Trend/Report server processes present at ADR 0016 Lane D (17:51) are gone — only RuntimeManager + Client remain, Client title `Demo Mode`, server tracelogs last writing transport-refused errors (`127.0.0.1:2082/2085/2279` actively refused, 18:22). CtAPI connect hangs against this degraded Runtime where Lane D measured 86–124 ms. **Runbook:** user re-runs Runtime from Studio (full server set up), then `CITECHMCP_LIVECITECT=1 CITECHMCP_LIVE_RUNTIME_TAGS=Bool_MotorRun,Real_LevelPct,Real_SpeedRpm dotnet test --filter Live_V2_RuntimeReadOnlyLoopAgainstServingRuntime` (tags env must name the serving Project's tags).

### Lane 5 (gated writes) — refusal PROVED live; gate-on write BLOCKED (same degraded Runtime)

- Server WITHOUT `--allow-runtime-writes`: `runtime_write_tag` and `runtime_call_cicode("Version(0)")` both refused verbatim `validation_failed`, `reason=runtime_writes_disabled`, flag named, zero Runtime contact — proved live twice (scripted subprocess driver and the new xUnit lane, gate-off segment asserts passed inside the test output).
- Server WITH `--allow-runtime-writes`: the gate-on segment never reached a write — its first tag read timed out (`ctapi_timeout`), so by design **no write was attempted** and there is nothing to restore. The earlier ADR 0016 Lane D spike write/read-back/restore proof on `Bool_MotorRun` stands as the connected-lane evidence; the production-path gate-on write remains to re-prove on a healthy Runtime. **Runbook:** healthy Runtime (lane 4 runbook) + `CITECHMCP_LIVE_WRITE_TAG=Bool_MotorRun … --filter Live_V2_RuntimeGatedWritesAcrossServerProcesses`.

### Lane 6 (lifecycle refusals) — PROVED live (scripted driver + xUnit PASS)

Fresh server subprocess (owns nothing) against the user Runtime: `runtime_stop` → `validation_failed` / `reason=runtime_not_owned`; `runtime_start(PumpDemoLive)` → `validation_failed` / `reason=runtime_already_running` (`ini_switched=false`, zero launches). Runtime PID set `{13772, 20524}` identical before/after (plus Studio/Builder/simulator untouched). The xUnit lane `Live_V2_RuntimeLifecycleRefusalsLeaveForeignRuntimeUntouched` **passed live** in 16 s. No actual start/stop of a foreign Runtime was tested (per spec: only a session-owned Runtime may be stopped; none was launched).

### Lane 7 (offline closure + Inspector) — PROVED

- Full offline suite: `Passed: 743, Skipped: 7 (LiveCitect), Failed: 0, Total: 750` (`dotnet test CitechMcp.sln -p:Platform=x86`), including the new subprocess regression `RuntimeStatusCallThenCleanExit`.
- Inspector CLI (`npx -y @modelcontextprotocol/inspector --cli <CitechMcp.Server.exe>`, inspector-cli 2.13.0): handshake/initialize OK (protocol `2025-11-25`, `CitechMCP 0.1.0`), `tools/list` = 49 tools, `tools/call runtime_status` → `ok=true` data envelope, `resources/list` → `[]`. All PASS.

### Production fix exposed live (the only one)

**Server shutdown hang after a faulted CtAPI worker.** After any CtAPI timeout abandons the MTA worker wedged in a native call, the server logged `stdio transport stopped` on stdin close but the process did not exit (still running after 90 s; died only by host kill, exit code 1). Minimal fix in `src/CitechMcp.Server/Program.cs`: capture the transport exit code and `Environment.Exit(exitCode)` (transport already stopped; logger writes synchronously per line). Verified live: same probe exits `0` in 0.1 s after stdin close. Regression: `ProtocolStdioTests.RuntimeStatusCallThenCleanExit` (subprocess status call → clean exit 0). Flagged here and in the commit/PR description; no other production code changed.

### Docs disposition

No ADR/spec/glossary edits: no verdict contradicts ADR 0009/0012–0017. The degraded-Runtime CtAPI hang and the shutdown hang are environment/implementation findings recorded above, not changes to the spike verdicts (ADR 0016 Lane D remains the healthy-Runtime evidence; lane 4/5 above explain why it could not be reproduced verbatim at gate time). V1 mirrors 04/12/14/16/17 keep their remaining unchecked items: none of those specific items was live-proved by this gate (lane 3's full-res/restore behavior is covered by the new blocked test + ADR 0015 Lane A spike, not re-run live here).
