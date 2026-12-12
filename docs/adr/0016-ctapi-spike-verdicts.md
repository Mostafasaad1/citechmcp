# CtAPI Phase-0 Spike Verdicts (Ticket #28)

Phase-0 spike for the Runtime subsystem (ADR 0012, spec 0002 stories 19–25): whether in-process 32-bit `ctapi.dll` P/Invoke from the x86 server can load, connect to a running Citect Runtime, read/write tags, execute `ctCicode`, and shut down cleanly. **Outcome: the load path, disconnected semantics, and — after the user launched Runtime from Studio for `PumpDemoLive` — every connected lane needed by #29–#31 are proven live** (connect via `ctOpen` lane, tag read ×2 samples, single gated tag write with immediate read-back + restore, `ctCicode("Version(0)")`, tag enumeration, unknown-tag status, clean disconnect). Still unproven: the `ctOpenEx` *connected* lane (Lane A was used), `ctTagReadEx` quality struct, overlapped operations, and any project-name accessor (none documented; none found). `runtime_start` remains blocked as a launch mechanism (Studio-launched only, Lane C). Static evidence is complete (PE export table parsed directly; `ctapi.h` + Extensibility help read in full for the connect/tag/Cicode families). No production code was changed; the throwaway harness has been deleted after its verbatim outputs were recorded below (Lane D addendum, 2026-12-12, times local).

Install under test: `D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\ctapi.dll` (121352 B, PE32 `machine=0x14c`, internal name `CTAPI.dll`). Sources: `Bin\ctapi.h` (273 lines, all `CTAPICALL __stdcall`), help pages `ctOpen`, `ctClose`, `ctOpenEx`, `ctCloseEx`, `ctClientCreate`, `ctClientDestroy`, `ctTagRead`, `ctTagReadEx`, `ctTagWrite`, `ctTagWriteEx`, `ctCiCode`, `ctGetOverlappedResult`, `ctFindFirst`, `ctGetProperty`, `ctTagGetProperty`, `CtAPI_Functions`, `Reading_Data_Using_the_CTAPI_Functions`, `CitectSCADAVijeo_Citect_API_Synchronous_Operation`, `Error_Codes`, `Using_an_Alternative_INI_File`, `Run_a_Project` (all under `Bin\Help\Citect SCADA\Content`, "Published 2019").

## Static findings

- **Exports**: 62 named exports (PE export directory parsed with a Python `struct` reader; ordinal base 13). Every `ctapi.h` declaration is exported. Exports **without** a header declaration and **without** any help page (whole-help text search: 0 hits for `ctIsConnected`): `ctIsConnected`, `ctGetConnectCount`, `ctSetLastError`, `ctGetNumberOfLicenses`, `ctGetLicenceInfoString`, `ctGetProductInfoString`, `ctGetNrPocketReadOnlyLicenses`, `ctGetNrPocketReadWriteLicenses`, `ctIsWebServiceReadOnly`, `ctIsWebServiceReadWrite`, `ctLocaleInfo`, `ctTimeZoneInfo`, `ctUtcTime`, `ctUtcTimeStamp`, `ctOpenEventLog`/`ctCloseEventLog`/`ctSetEventLogLevel`, `ctPointNew`. Their stdcall arity is undocumented — **do not call them** (a wrong-arity stdcall guess corrupts the stack).
- **`ctPoint*` family looks like stubs in this build**: `ctPointRead` and `ctPointWrite` share RVA `0x94c0`; `ctPointToStr`, `ctStrToPoint`, `ctPointGetProperty` share RVA `0x9490`; `ctPointCopy`/`ctPointDataSize` share `0x9500`. Ruled out for the V2 seam regardless (the `ctTag*` string lane is the documented simple interface).
- **Connect semantics** (`ctOpen` help): `sComputer=NULL` = local connection; `sUser`/`sPassword` only needed remotely; `nMode=0` normal, flags `CT_OPEN_RECONNECT(0x2)`, `CT_OPEN_READ_ONLY(0x4)`, `CT_OPEN_BATCH(0x8)` (no message boxes), `CT_OPEN_EXTENDED(0x10)` (encrypted/platform IPC). If Citect is not running and RECONNECT is **not** set, the function "will exit and report an error"; with RECONNECT a valid handle is returned despite `GetLastError`. Session-isolation note: a service-context CtAPI app cannot connect locally; use `127.0.0.1`+credentials there (irrelevant for the interactive desktop server).
- **Tag functions block**: `ctTagRead`/`ctTagWrite` are synchronous-only; the calling thread "is blocked until the read is completed" and a read "can take several seconds" (`Reading_Data_Using_the_CTAPI_Functions`; client read-on-demand against the I/O Server cache/device). Values are **strings** (formatted engineering values, scaled). `ctTagReadEx` adds a `CT_TAGVALUE_ITEMS*` (quality/timestamps; `dwLength` must be preset to `sizeof` first per the help example; pass `NULL` to skip). `ctTagWriteEx` adds optional `CTOVERLAPPED*` (NULL = synchronous).
- **`ctCicode` is a function call, not an expression evaluator** (`ctCiCode` help): "The function name and arguments to that function are passed as a single string"; documented examples `AlarmAck(0,)`, `PageInfo(0)`, `Prompt("Hello Citect")`, `PageDisplay(Menu)`, and (in `ctGetOverlappedResult`) `Version(0)`. Functions taking pointers/arrays are unsupported. **Spec-vs-evidence flag**: spec 0002 line 80 describes `runtime_call_cicode` as "one verbatim expression string" — vendor semantics are function-call-shaped, so the tool must forward the string verbatim and surface the Citect error for non-call input, not promise expression evaluation.
- **Overlapped/async**: `ctCicode`, `ctListRead`, `ctListWrite`, `ctTagWriteEx` accept a `CTOVERLAPPED*` (packed-1 struct in `ctapi.h`: `dwStatus, dwLength, pData, OffsetHigh, hEvent`); NULL = synchronous. Pending ⇒ return FALSE + `GetLastError()==ERROR_IO_PENDING`; complete via `ctGetOverlappedResult(h, ov, &bytes, bWait)` with a **manual-reset** event; `ctHasOverlappedIoCompleted` is a header macro (`dwStatus != STATUS_PENDING`), not an export. `ctCancelIO(h, ov)` cancels pending I/O; `ctClose` cancels pending commands.
- **Enumeration**: `ctFindFirst(h, "Tag", NULL, &objHnd, 0)` + `ctFindNext` + `ctGetProperty(objHnd, "Tag"/"Name", buf, len, NULL, DBTYPE_STR=129)` + `ctFindClose` (help example verbatim; filter `NULL`/`""`/`"*"` = all; `dwFlags` must be 0). `LocalTag` is a separate table for local tags. No documented accessor returns the **name of the currently running project** (`ctGetProperty` is search-handle-scoped; `ctTagGetProperty` is tag-scoped) — `runtime_status` project identification stays blocked (see seam notes).
- **Error model** (`ctapi.h` + `Error_Codes` help): `GetLastError` after a failed call. Win32 codes (< `0x10000000`) mean transport/connection trouble (close + reopen per help guidance; code **233** `ERROR_PIPE_NOT_CONNECTED` "typically means the connection … is not established … may also mean the client has not logged in correctly"). Citect codes are offset: `gle = 0x10000000 + status`; `IsCitectError(gle) ≡ gle > 0x10000000`, `status = gle - 0x10000000`. (The `Error_Codes` page's inline example has typos — `ERROR_USER_DEFINE_BASE`, a subtraction — the header macros and the page's prose are authoritative.) A Citect status error leaves the connection usable; a Win32 error does not.

## Lane A — DLL load path: PROVEN (and it is not plain P/Invoke)

Throwaway x86 net48 harness (`CtSpike.exe`, 32-bit confirmed in-process), run 1 (no preparation):

```
LoadLibrary(ctapi.dll full path, setDllDir=False) = 0x0 gle=126 (0x0000007E)
WORKER EXCEPTION System.IO.FileNotFoundException: Could not load file or assembly
  'Citect.Platform.Transport.Interfaces, Version=8.20.0.0, Culture=neutral,
   PublicKeyToken=13aaee2494f61799' … at PlatformTranGetSecurityMode(Byte server)
  at CtSpike … CtOpen … (Program.cs LaneA)
```

Two distinct failures, both reproducible and both fixable from the host process:

1. **Plain full-path `LoadLibrary` fails `gle=126` (`ERROR_MOD_NOT_FOUND`)** — `ctapi.dll`'s own dependencies are not found from the default search path. `SetDllDirectory(<Bin>)` first ⇒ `LoadLibrary = 0x6D120000` (success).
2. **`ctOpen` then throws `FileNotFoundException`** for the managed satellite `Citect.Platform.Transport.Interfaces` (the native→managed helper, `CTUTILMANAGEDHELPER` per `CtAPI_Functions` help): the CLR probes only the AppDomain base, not the Citect Bin dir. An `AppDomain.AssemblyResolve` handler probing `<Bin>\<shortname>.dll` resolved, in order: `Citect.Platform.Transport.Interfaces`, `Citect.Platform.Tasks`, `Citect.Platform.Logging` (all `Version=8.20.0.0`, `PublicKeyToken=13aaee2494f61799`, present in Bin). After that, `ctOpen` returns normally.

**Consequence for #29–#31**: the seam's one-time init must (a) `SetDllDirectory(Bin)`, (b) `LoadLibrary` the **full path** to `<Bin>\ctapi.dll` and resolve exports with `GetProcAddress` (or P/Invoke by full path *after* the same preparation — the AssemblyResolve handler is needed either way), and (c) install the Bin-probing `AssemblyResolve` handler **before first connect**. A naive `[DllImport("ctapi.dll")]` in the server (whose base dir is the repo build output) hits failure (1) at first call and failure (2) inside `ctOpen`. All 20 probed exports resolved (`ctOpen 0x…11C0`, `ctTagRead 0x…1C00`, `ctCicode 0x…19B0`, … matching the PE RVAs + module base).

## Lane B — Disconnected baseline: PROVEN (both apartments, both connect lanes)

No `CitectIDE`/`CtDraw32`/`Citect32`/`RuntimeManager` process existed at start (verified via `Get-Process` + CIM before every run). Harness run 2 (MTA worker) and run 3 (`--sta` worker) were identical in substance:

```
[MTA] LaneA ctOpen(NULL,NULL,NULL,0)        elapsedMs=3367 handle=0x0 gle=2 (0x00000002)
[MTA] LaneB ctClientCreate()                elapsedMs=3    handle=0x8AFC28 gle=0
[MTA] LaneB ctOpenEx(NULL,NULL,NULL,0,client) elapsedMs=3074 ok=False gle=2
[MTA] LaneB ctClientDestroy(after failed open) ok=True
[MTA] RESULT disconnected: no handle from either lane … process exit code=0
[STA] LaneA ctOpen(NULL,NULL,NULL,0)        elapsedMs=3157 handle=0x0 gle=2
[STA] LaneB ctOpenEx(NULL,NULL,NULL,0,client) elapsedMs=3073 ok=False gle=2
```

- `ctOpen(NULL,NULL,NULL,0)` with no Runtime ⇒ **NULL handle, `GetLastError=2` (`ERROR_FILE_NOT_FOUND`)**, taking **~3.2–3.4 s** (not instant — budget timeouts accordingly). Same for `ctOpenEx`. `ctClientCreate`/`ctClientDestroy` succeed offline (`gle=0`).
- Apartment makes no difference to the disconnected lane (MTA ≡ STA, same codes/timings) — evidence that CtAPI does **not** need the Graphics BA STA thread; see seam notes. (Connected-lane apartment behaviour remains unproven; the harness `--sta` flag exists for the resume run.)
- No modal appeared; the harness exited 0 with clean disconnect-in-finally structure (nothing to close on the null-handle path).

## Lane C — `runtime_start` launch forms: BLOCKED (no documented form starts a named project)

Evidence assembled without inventing Computer Setup data:

- Help documents **no project-name switch** for `Citect32.exe`. The only documented command-line form is `-i"<ini>"` to select an **ini file** (`Using_an_Alternative_INI_File`: `…\bin\citect32.exe" -i"c:\citect\user\myproj\MY.INI"`). The documented way to run a project is Studio: project selected as active → Activity Bar → **Run** (`Run_a_Project`), after compile + Setup Wizard.
- Current ini state at spike time (read-only inspection of `D:\ProgramData\AVEVA\Citect SCADA 2018 R2\Config\citect.ini`): `[CtEdit] RUN=…\User\PumpDemoLive`, `LASTDATABASE=PumpDemoLive` — i.e. **PumpDemoLive**, not a spike-approved demo project. The ini was not mutated.
- Prior WS2 evidence (`examples/valve-demo/README.md` Task B): plain `Citect32.exe` delegates to `RuntimeManager` and exits with `Failed_NoProjectSelected` / *"No Project is currently selected. To select a project, run it from Citect Studio."* in the RuntimeManager tracelogs, even with `LASTDATABASE=ValveDemoLive` verified in the ini.
- **This spike's single permitted confirmation** (2026-12-12, documented form, our own PID only): launched `Citect32.exe -i"D:\ProgramData\AVEVA\Citect SCADA 2018 R2\Config\citect.ini"` (pid **22420**). Within **30 s** it spawned **no `RuntimeManager` child**, produced **no new/changed `tracelog.RuntimeManager.*`** file, and was still running when the window closed; pid 22420 (ours) was closed and is gone. This run therefore neither reproduced WS2's quick delegation nor started any Runtime (divergence vs WS2 is recorded as-is — argv quoting/ini state differ — and was **not** re-probed: instructions permit at most one confirmation). No Citect process remains.

**Verdict**: `runtime_start` cannot be implemented as "launch `Citect32` for a named project" on this evidence. It stays a Studio-Play-button operation the server cannot perform; #29 must treat start as best-effort-at-most (see seam notes) and must not synthesize ini/Computer Setup data.

## Lane D — Connected read/write/Cicode/enumerate/close: PROVEN live against PumpDemoLive (addendum 2026-12-12)

The user launched Runtime from Studio; verified before connecting (CIM command lines + window title `PumpDemo` on the Client `Citect32`, all `/I"…\Config\citect.ini"`): `RuntimeManager` 13772 + BackEndHost 20604 serving `PumpDemoLive` — Client 20524 `/R[C:Client]`, IO `Cluster1.PumpComputer` 21428, `Cluster1.IOServer1` 14040, Alarm 23628, Trend 7648, Report 12380; Pump simulator `python` 9904 listening `127.0.0.1:1504`. (The original ValveDemoLive runbook assumption was superseded by the orchestrator: the live serving project was PumpDemoLive; the one authorised write tag was `Bool_MotorRun`.) Harness modes `--pump-readonly` / `--pump-write` (Lane A `ctOpen` succeeded both times, so Lane B was not exercised connected):

```
17:51:39.255 sample1
pump-read1a elapsedMs=24 ctTagRead(Bool_MotorRun)  ok=True value='1'
pump-read1b elapsedMs=3  ctTagRead(Real_LevelPct) ok=True value='0'
pump-read1c elapsedMs=0  ctTagRead(Real_SpeedRpm) ok=True value='1.42031000505912E+31'   ← anomaly, see below
ts=17:51:41.300 sample2 (after 2 s sleep)
pump-read2a elapsedMs=0  ctTagRead(Bool_MotorRun)  ok=True value='0'
pump-read2b elapsedMs=0  ctTagRead(Real_LevelPct) ok=True value='0'
pump-read2c elapsedMs=0  ctTagRead(Real_SpeedRpm) ok=True value='-0'
ctCicode Version(0) elapsedMs=0 ret=1 result='8' gle=0 (0x00000000)
bogus-tag-read elapsedMs=2 ctTagRead(__NoSuchTag__) ok=False value='' gle=268435880 (0x100001A8, CitectStatus=424)
ctFindFirst(Tag,NULL) searchHandle=0x7586E10 obj=0x7588588
  tag[0] ctGetProperty('Tag') ok=True name='Bool_MotorRun'  len=13
  tag[1] ctGetProperty('Tag') ok=True name='Real_LevelPct' len=13
  tag[2] ctGetProperty('Tag') ok=True name='Real_SpeedRpm' len=13
  ctFindNext -> False gle=268435803 (0x1000015B, CitectStatus=347)
ctFindClose ok=True
ctClose ok=True

LaneA ctOpen(NULL,NULL,NULL,0) elapsedMs=124 handle=0xA177E8 gle=0   (readonly run)
LaneA ctOpen(NULL,NULL,NULL,0) elapsedMs=86  handle=0x1548588 gle=0  (write run)
```

```
ts=17:51:46.780 write-sequence tag=Bool_MotorRun mode=pump-write
read-original          elapsedMs=1  ctTagRead(Bool_MotorRun)        ok=True value='1'
ts=17:51:46.782 write-opposite        elapsedMs=88 ctTagWrite(Bool_MotorRun,'0') ok=True
ts=17:51:46.870 read-back-after-opposite elapsedMs=3 ctTagRead(Bool_MotorRun) ok=True value='0'
ts=17:51:46.876 restore-original      elapsedMs=2  ctTagWrite(Bool_MotorRun,'1') ok=True
ts=17:51:46.876 read-back-after-restore elapsedMs=0 ctTagRead(Bool_MotorRun) ok=True value='1'
ctClose ok=True … process exit code=0
```

Findings:

- **Connect (Lane A)**: `ctOpen(NULL,NULL,NULL,0)` succeeds against a live Runtime in 86–124 ms, `gle=0` (vs ~3.4 s/`gle=2` failure when down). Synchronous tag calls on the cached values are fast (0–24 ms; first write 88 ms, restore write 2 ms) — the multi-second blocking the help warns about did not materialise against this simulator-backed project, but budgets should still assume device-paced reads.
- **Reads move**: `Bool_MotorRun` `'1'`→`'0'` across the 2 s sample gap (simulator 5 s on / 3 s off cycle). `Real_LevelPct` read `'0'` in both samples (recorded as-is). **Anomaly**: first `Real_SpeedRpm` read returned `'1.42031000505912E+31'` (implausible; second read `'-0'`) — a torn/garbage float on that one call, not reproduced in sample 2. The seam must not silently sanitise this; per-tag results carry the raw string, and a garbage-but-`ok=True` value is a documented possibility of this lane.
- **`ctCicode("Version(0)")`**: `ret=1`, result string `'8'`, `gle=0`, 0 ms, synchronous (NULL overlapped). Proven harmless-call shape; the `'8'` is the function's returned major-version string on this install (recorded verbatim, not interpreted beyond that).
- **Write proof**: `ctTagWrite` opposite (`'1'`→write `'0'`) ⇒ **immediate read-back `'0'`** (3 ms later) ⇒ write back original `'1'` ⇒ read-back `'1'`, then clean `ctClose`. (Simulator auto-cycles the motor, so a *later* read may legitimately differ; the immediate read-backs are the proof, all timestamps above.) This was the only write performed.
- **Unknown tag**: `ctTagRead(__NoSuchTag__)` ⇒ `ok=False`, `gle=0x100001A8`, **CitectStatus 424** — the frozen unknown-tag mapping (see seam notes). `ctFindNext` at end-of-table ⇒ status **347**.
- **Enumeration**: `ctFindFirst(h,"Tag",NULL,…)` + `ctGetProperty(obj,"Tag",…,DBTYPE_STR)` works exactly as the help example; PumpDemoLive's Tag table yields precisely `Bool_MotorRun`, `Real_LevelPct`, `Real_SpeedRpm`. `ctFindClose`/`ctClose` both `ok=True`; harness exit 0; all Runtime/Studio/simulator PIDs unchanged and still running afterwards.
- **Project-name accessor: still none.** Enumeration returns tag names only; no documented CtAPI call names the serving project, and none was found. `runtime_status` cannot report the serving project from CtAPI on this evidence (the spike identified PumpDemoLive from process command lines/titles instead — a host-side observation, not a CtAPI result).

## Per-function verdict table

`CTAPICALL` = `__stdcall` throughout (`ctapi.h`); handles are `HANDLE`; all strings ANSI `LPCSTR` unless noted.

| Function | Signature | Verdict | Evidence |
|---|---|---|---|
| `ctOpen` | `HANDLE (LPCSTR,LPCSTR,LPCSTR,DWORD)` | **PROVEN connected + disconnected** | Connected: handle/`gle=0`/86–124 ms against live PumpDemoLive. Disconnected: NULL/`gle=2`/3.4 s (both apartments). Local form `ctOpen(NULL,NULL,NULL,0)`. |
| `ctOpenEx` | `BOOL (LPCSTR,LPCSTR,LPCSTR,DWORD,HANDLE)` | Disconnected PROVEN; **connected not exercised** (Lane A succeeded first) | FALSE/`gle=2`/3.1 s offline. Still the preferred production lane (cancellable via `ctCancelIO`, help `ctClientCreate`) — its connected path is by-analogy only until someone runs it live. |
| `ctClientCreate` / `ctClientDestroy` | `HANDLE ()` / `BOOL (HANDLE)` | **PROVEN offline** | Create `gle=0` 3 ms; destroy after failed open `ok=True`. |
| `ctClose` | `BOOL (HANDLE)` | **PROVEN live** | `ok=True` after connected read/write/enumerate sequence. |
| `ctCloseEx` | `BOOL (HANDLE,BOOL)` | Signature PROVEN; **not called** (Lane A used `ctClose`) | `bDestroy=FALSE` + `ctClientDestroy` is the Ex-lane teardown. |
| `ctTagRead` | `BOOL (HANDLE,LPCSTR,LPSTR,DWORD)` | **PROVEN live** | Moving values across 2 samples (`Bool_MotorRun '1'→'0'`); 0–24 ms cached; one garbage-float anomaly (`Real_SpeedRpm '1.42E+31'` then `'-0'`); unknown tag ⇒ CitectStatus **424** (below). |
| `ctTagWrite` | `BOOL (HANDLE,LPCSTR,LPCSTR)` | **PROVEN live (one gated write)** | `Bool_MotorRun`: write `'0'` (88 ms) ⇒ immediate read-back `'0'` ⇒ write `'1'` ⇒ read-back `'1'`. Only write performed. |
| `ctTagReadEx` | `BOOL (HANDLE,LPCSTR,LPSTR,DWORD,CT_TAGVALUE_ITEMS*)` | Resolved; **not called live** | Quality/timestamp struct unproven; kept off the critical path. |
| `ctTagWriteEx` | `BOOL (HANDLE,LPCSTR,LPCSTR,CTOVERLAPPED*)` | Resolved; **not called live** | NULL overlapped = sync. Not needed for V2 sync design. |
| `ctCicode` | `DWORD (HANDLE,LPCSTR,DWORD,DWORD,LPSTR,DWORD,CTOVERLAPPED*)` | **PROVEN live** | `ctCicode(h,"Version(0)",0,0,buf,256,NULL)` ⇒ `ret=1`, result `'8'`, `gle=0`, 0 ms. |
| `ctGetOverlappedResult` | `BOOL (HANDLE,CTOVERLAPPED*,DWORD*,BOOL)` | Resolved; **not called** | Only needed for overlapped calls; V2 design is synchronous (NULL overlapped). |
| `ctCancelIO` | `BOOL (HANDLE,CTOVERLAPPED*)` | Resolved; **not called** | Timeout discipline for the Ex lane (cancel a stuck `ctOpenEx`) — still unproven connected. |
| `ctFindFirst`/`ctFindNext`/`ctFindClose` | `HANDLE(HANDLE,LPCSTR,LPCSTR,HANDLE*,DWORD)` / `BOOL(HANDLE,HANDLE*)` / `BOOL(HANDLE)` | **PROVEN live** | Enumerated exactly the 3 PumpDemoLive tags; end-of-table `ctFindNext` ⇒ CitectStatus **347**; `ctFindClose ok=True`. |
| `ctGetProperty` | `BOOL (HANDLE,LPCTSTR,void*,DWORD,DWORD*,DWORD)` | **PROVEN live** (property `"Tag"`, `DBTYPE_STR`) | Search-handle scoped only — **not** a project-name accessor (still none found). |
| `ctTagGetProperty` | `BOOL (HANDLE,LPCTSTR,LPCTSTR,void*,DWORD,DWORD)` | Signature PROVEN; **not called** | Tag type/units/scales; out of #29–#31 scope unless resume proves a need. |
| `ctList*` (`New/Add/AddEx/Read/Write/Data/Event/Item/Delete/Free`) | header signatures | **Ruled out for V2** | Polling/performance lane; sync tag functions suffice for explicit-name tools (spec story 22). Revisit only if read latency forces it. |
| `ctPoint*` (`Read/Write/ToStr/StrToPoint/GetProperty/BitShift/DataSize/New/Copy/Close/ToPoint`) | header signatures | **Ruled out** | Shared stub RVAs in this build (see Static findings); undocumented behaviour risk. |
| `ctIsConnected`, `ctGetConnectCount`, `ctSetLastError`, licence/product getters, `ctLocaleInfo`, `ctUtcTime*`, event-log exports | exported, **no header, no help** | **Ruled out — do not call** | Presence-only resolved. Unknown stdcall arity. `runtime_status` must derive connectedness from `ctOpen` outcome + process presence, not `ctIsConnected`. |
| `ctEngToRaw` / `ctRawToEng` | `BOOL (double*,double,CTSCALE*,DWORD)` | **Not needed** | Server speaks engineering strings end-to-end (tag read/write + Cicode result are strings). |

## Recommended seam design for #29–#31

New seam in Server, analogous to `IGraphicsBuilderBridge` (spec line 85: fakeable offline for connect/read/write/call/start-stop outcomes incl. not-running and gate-closed), backed by a production `CtApiRuntimeAdapter`. Core stays ctapi-free.

**Initialisation (once, proven necessary)** — resolve Bin from the existing host-environment seam (registry tier, as `diagnose_environment` does), never hardcode beyond the install layout: `SetDllDirectory(Bin)` → `LoadLibrary(Bin\ctapi.dll)` → `GetProcAddress` for the table above → install `AssemblyResolve` probing Bin (only for `Citect.Platform.*` names; return null otherwise). If the DLL is absent ⇒ `internal_error` naming the expected path. x86 only (ADR 0001); the same preparation is required in the *test* host if a live test ever loads the real DLL.

**Threading discipline** — one dedicated, long-lived **MTA** worker thread per adapter instance; all CtAPI calls for the single connection handle execute sequentially on it. Rationale: MTA proven **connected** (Lane D ran entirely on an MTA worker: connect/read/write/Cicode/enumerate/close, exit 0) and MTA≡STA offline; CtAPI calls can block (help; device-paced reads), so they must never run on MCP dispatch threads or the Graphics STA thread (which would stall COM work). Observed live latencies on this simulator-backed project were small (connect 86–124 ms; cached reads 0–24 ms; first write 88 ms) versus 3.4 s to *fail* a connect offline — keep watchdog budgets at connect 15 s / tag 15 s / Cicode 30 s (a long Cicode may legitimately outrun its result buffer per help) regardless. On timeout the thread cannot be aborted safely: mark the connection **suspect**, cancel via `ctCancelIO` (Ex lane), close (`ctCloseEx(..,FALSE)`+`ctClientDestroy`), and rebuild on a fresh worker thread — never reuse a wedged handle. The `ctClientCreate`+`ctOpenEx` lane remains the preferred production choice because the pre-obtained handle makes `ctCancelIO` possible during a stuck open (help `ctClientCreate` rationale; both lanes proven to fail identically offline) — but note honestly: **the connected proof in Lane D used Lane A (`ctOpen`)**, because Lane A succeeded first; the Ex lane's connected path is unproven and #29's live test should exercise it once.

**Tool → CtAPI mapping**

| Tool (spec) | CtAPI sequence | Notes |
|---|---|---|
| `runtime_status` (19) | process presence (`Citect32`/`RuntimeManager`) → if present, `ctOpenEx` probe (no tag traffic) → close | Returns **data, never an error**: `{running, connected, last_error}`. `project_name`: **omit/null — confirmed none exists**: no documented accessor, and Lane D enumeration returns tag names only. Do not infer from `LASTDATABASE` (it happened to read `PumpDemoLive`, but that is an ini coincidence, not a CtAPI result). Serving-project identification in the spike was by process command line/title (host observation). |
| `runtime_read_tags` (22) | connect (cached handle) → per tag: `ctTagRead(h, name, buf, 256)` (grow buffer on failure? help: too-small ⇒ fail — retry once at 1024 before reporting per-tag error) | Per-tag partial results: `{tag, ok, value?, error?, gle?, citect_status?}`; one bad name never fails the call. Optional `ctTagReadEx` quality/timestamp fields only if the resume run proves the struct shape. |
| `runtime_write_tag` (23, gated) | gate check → `ctTagWrite(h, tag, valueString)` → read back `ctTagRead` and return both | Single tag per call (spec). Value forwarded as the caller's string verbatim. |
| `runtime_call_cicode` (23, gated) | gate check → `ctCicode(h, expr, 0, 0, buf, sizeof, NULL)` | Forward verbatim; **function-call-shaped input only in practice** (see flag above) — surface the Citect status for anything else. No overlapped mode in V2. |
| `runtime_start` (20) | read-only ini preflight; **no launch promise** | See below. |
| `runtime_stop` (21) | stop only a PID this server session started (tracked at start) | With start blocked, this is refusal-only in practice: a user/Studio-launched Runtime ⇒ refuse with `validation_failed` + reason. |
| `runtime_capture_screenshot` (24) | PrintWindow on the Runtime PID's main window (Graphics-lane technique, ADR 0015) | No CtAPI involvement; window must exist (RuntimeManager-only state ⇒ `validation_failed`/`runtime_not_running`). |

The **Runtime Write Gate** (`--allow-runtime-writes`, ADR 0012) is checked in the adapter/Core before any `ctTagWrite`/`ctCicode` call — fail closed with frozen `validation_failed` (+ a `reason` detail such as `runtime_writes_disabled`; the reason vocabulary is #30/#31's to freeze). Read-only-default servers should open with `CT_OPEN_READ_ONLY`? — **not recommended as the mechanism**: the gate is ours, a read-only handle would make status/write behaviour diverge by launch flag, and `ctOpen` mode semantics against a live Runtime are unproven. Keep mode 0 and enforce the gate in-process (help: READ_ONLY mode also blocks Cicode entirely, which would corrupt the error shape for gated-off calls).

**Error-code mapping to the frozen vocabulary** (`ToolErrorCode`: `validation_failed`, `not_found`, `internal_error`, `runtime_lockout` is the only additive code — no new code may be invented):

- No Runtime process / `ctOpen`(Ex) NULL with `gle=2` / `gle=233`: `runtime_status` ⇒ `{running:false,…}` data; every other Runtime tool ⇒ `validation_failed` with `reason=runtime_not_running` (spec story 25 — **proven trigger**: `gle=2` is the disconnected signature on this install).
- `ctTagRead`/`ctTagWrite` per-tag failure with a Citect status (`gle > 0x10000000`): keep the connection (a Citect status does not kill the handle — Lane D's bogus read was followed by successful enumeration/close on the same handle). **Frozen from Lane D: unknown tag ⇒ `gle=0x100001A8`, CitectStatus 424 ⇒ per-tag `not_found`** (with raw `gle`/`citect_status` still in details). Other Citect statuses ⇒ per-tag `validation_failed` + raw codes in details. Whole-call failure never happens for multi-tag reads. End-of-enumeration status 347 is internal to `ctFindNext` termination, not a tool error.
- Win32 transport error mid-session (`gle < 0x10000000`, ≠ pending): connection is dead (help guidance) ⇒ tear down, report that tag `validation_failed`/`reason=runtime_not_running` if reconnect also fails with `gle=2/233`, else `internal_error` with raw codes in details. Always include raw `gle` (and derived `citect_status`) in details — the frozen code alone is not diagnosable.
- Load failure (DLL missing after correct Bin resolution, or AssemblyResolve miss): `internal_error` at first Runtime use, naming the missing file. (The run-1 `FileNotFoundException` must be caught by the adapter and mapped, never propagated as a crash.)
- `runtime_start` when the prerequisite is unmet: `validation_failed` + reason naming the Studio prerequisite (exact string #29's to freeze), after the read-only ini preflight. `runtime_start` must never synthesize `[CtEdit]Run`/Computer Setup sections; the `[CtEdit]Run` mutation on `switch_active_project:true` (spec 20) requires a Snapshot Backup first — and the resume run should verify whether setting `[CtEdit]Run` + launching `Citect32 -i` actually starts anything before #29 promises it. Until then, design `runtime_start` as: preflight → if a Runtime for the named project is already up, report it; else launch `Citect32.exe -i"<ini>"` **only** if preflight shows a complete setup, wait a bounded interval polling for `RuntimeManager`+`Citect32` serving processes, and report the honest outcome (this spike's launch stayed up ≥30 s with no RuntimeManager child — a supervisor must not hang or leak that PID; track and report it).

## Harness (deleted after recording)

- Was: `C:\Users\DELL\AppData\Local\Temp\opencode\ctspike\harness\` (`CtSpike.csproj`, `Program.cs`; x86 net48). Verbatim logs (`baseline-run1.txt`, `baseline-run2.txt`, `baseline-sta.txt`, `launch-confirm1.txt`, `pump-readonly1.txt`, `pump-write1.txt`) were recorded into Lanes A–D above. Modes: default = disconnected baseline; `--live-readonly`/`--live-write <ValveDemoLive|BoolDemoLive>` (Valve tags, superseded); `--pump-readonly` (PumpDemoLive: 2 samples of `Bool_MotorRun`/`Real_LevelPct`/`Real_SpeedRpm` 2 s apart, `ctCicode("Version(0)")`, bogus-tag read, enumerate 5); `--pump-write` (the one authorised `Bool_MotorRun` write proof); `--live-enumerate`; `--sta`. Every mode: 150 s bounded worker join, `GetLastError` immediately after each call, per-call timing, disconnect in `finally`, restore-in-`finally` for writes. **The whole `ctspike\` temp directory has been deleted** (verified in the completion report).

## Remaining live steps — COMPLETED (history)

The original runbook assumed the user would Studio-launch `ValveDemoLive`/`BoolDemoLive` and writes would be gated to those projects' `Bool_ValveOpen`. The user in fact launched **`PumpDemoLive`** from Studio; the orchestrator re-scoped the authorised write to `Bool_MotorRun` on that project (values move under the Pump simulator's 5 s-on/3 s-off motor cycle). Steps 4–8 of the original runbook were executed in adapted form as Lane D above: process verification first (PIDs/cmdlines/title matched the orchestrator's verified state exactly), readonly proof, single gated write + immediate read-back + restore, unknown-tag read, clean disconnect, post-run process check (all PIDs unchanged, still running), ADR amendment, harness deletion. `runtime_start` (Lane C) remains the one permanently blocked lane: Studio-launch is the only documented way to start a Runtime for a named project.

## Safety & hygiene disclosures

- Writes performed: **exactly one tag sequence** (Lane D addendum): `Bool_MotorRun` on the user-launched PumpDemoLive Runtime — write opposite (`'0'`), immediate read-back `'0'`, write back original (`'1'`), read-back `'1'`. No other tag was written; `Bool_ValveOpen` was never written (ValveDemoLive was never the serving project). `ctCicode` was called once with the documented harmless `Version(0)`.
- Project/ini files mutated: **none** (ini read-only; no `.dbf`/`.ci`/graphics touched).
- Processes launched by this spike: harness ×5 total across both phases (all exited; baseline run 1 exit 5 = the disclosed AssemblyResolve-missing failure, all other runs exit 0) and `Citect32.exe` pid 22420 (Lane C confirmation, closed — own PID only). Foreign processes: none touched in either phase. Final state after Lane D: **user Runtime (PumpDemoLive), Studio, Builder, and Pump simulator all still running, PIDs unchanged**.
- `git status` at completion: only this ADR file added. Solution rebuilds clean (`dotnet build CitechMcp.sln -p:Platform=x86`: 0 warnings, 0 errors); offline suite untouched (no repo code changed).
