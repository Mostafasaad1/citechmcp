# CtAPI Phase-0 Spike Verdicts (Ticket #28)

Phase-0 spike for the Runtime subsystem (ADR 0012, spec 0002 stories 19–25): whether in-process 32-bit `ctapi.dll` P/Invoke from the x86 server can load, connect to a running Citect Runtime, read/write tags, execute `ctCicode`, and shut down cleanly. **Outcome: the load path and the disconnected connect semantics are proven live; every connected lane (tag read/write, `ctCicode`, enumeration, clean close of a live handle) is BLOCKED** because no Citect Runtime was running at spike time and none could be started by a documented launch form — the exact manual prerequisite and the ready-to-run live sequence are in "Remaining live steps" below. Static evidence is complete (PE export table parsed directly; `ctapi.h` + Extensibility help read in full for the connect/tag/Cicode families). No production code was changed; the throwaway harness lives outside the repo and is retained at the path given under "Harness" solely so the blocked live portion can be re-run verbatim, then deleted.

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

## Lane D — Connected read/write/Cicode/enumerate/close: BLOCKED (no Runtime to connect to)

Not attempted live, because no Runtime was running and Lane C shows none can be self-started. Nothing was read, written, or executed against any project; `Bool_ValveOpen` was never written. The harness implements the full sequence (below) ready to run the moment a Runtime exists; its connect lane is already proven to fail cleanly (`gle=2`) when absent, so re-running it against a live Runtime is safe and bounded (150 s worker join, disconnect in `finally`, restore-in-`finally` for the write mode).

## Per-function verdict table

`CTAPICALL` = `__stdcall` throughout (`ctapi.h`); handles are `HANDLE`; all strings ANSI `LPCSTR` unless noted.

| Function | Signature | Verdict | Evidence |
|---|---|---|---|
| `ctOpen` | `HANDLE (LPCSTR,LPCSTR,LPCSTR,DWORD)` | **Disconnected PROVEN; connected BLOCKED** | Resolved + called: NULL/`gle=2`/3.4 s with no Runtime (both apartments). Local form `ctOpen(NULL,NULL,NULL,0)` per help. |
| `ctOpenEx` | `BOOL (LPCSTR,LPCSTR,LPCSTR,DWORD,HANDLE)` | **Disconnected PROVEN; connected BLOCKED** | FALSE/`gle=2`/3.1 s. Preferred lane (cancellable via `ctCancelIO`, help `ctClientCreate`). |
| `ctClientCreate` / `ctClientDestroy` | `HANDLE ()` / `BOOL (HANDLE)` | **PROVEN offline** | Create `gle=0` 3 ms; destroy after failed open `ok=True`. |
| `ctClose` | `BOOL (HANDLE)` | Signature PROVEN; **call BLOCKED** | Never held a handle. Help: cancels pending commands; free sub-handles first. |
| `ctCloseEx` | `BOOL (HANDLE,BOOL)` | Signature PROVEN; **call BLOCKED** | As above; `bDestroy=FALSE` + `ctClientDestroy` is the Ex-lane teardown. |
| `ctTagRead` | `BOOL (HANDLE,LPCSTR,LPSTR,DWORD)` | Signature PROVEN; **live BLOCKED** | Blocking sync string read; buffer-too-small ⇒ failure. Harness `--live-readonly` reads `Bool_ValveOpen`, `Real_TempC`. |
| `ctTagWrite` | `BOOL (HANDLE,LPCSTR,LPCSTR)` | Signature PROVEN; **live BLOCKED, never called** | Blocking sync string write; only R/W-accessible elements. Harness `--live-write` does opposite→restore→read-back, demo projects only. |
| `ctTagReadEx` | `BOOL (HANDLE,LPCSTR,LPSTR,DWORD,CT_TAGVALUE_ITEMS*)` | Resolved; **live BLOCKED** | Quality/timestamp struct; harness did not call (kept to the simplest lane). |
| `ctTagWriteEx` | `BOOL (HANDLE,LPCSTR,LPCSTR,CTOVERLAPPED*)` | Resolved; **live BLOCKED** | NULL overlapped = sync. Not needed for V2 sync design. |
| `ctCicode` | `DWORD (HANDLE,LPCSTR,DWORD,DWORD,LPSTR,DWORD,CTOVERLAPPED*)` | Signature PROVEN; **live BLOCKED, never called** | Function+args single string; `hWin`=logical window (0), `nMode`=0, result NULL⇔length 0. Resume probe: documented harmless `Version(0)`. |
| `ctGetOverlappedResult` | `BOOL (HANDLE,CTOVERLAPPED*,DWORD*,BOOL)` | Resolved; **not called** | Only needed for overlapped calls; V2 design is synchronous (NULL overlapped). |
| `ctCancelIO` | `BOOL (HANDLE,CTOVERLAPPED*)` | Resolved; **not called** | Timeout discipline for the Ex lane on resume (cancel a stuck `ctOpenEx`). |
| `ctFindFirst`/`ctFindNext`/`ctFindClose` | `HANDLE(HANDLE,LPCSTR,LPCSTR,HANDLE*,DWORD)` / `BOOL(HANDLE,HANDLE*)` / `BOOL(HANDLE)` | Signatures PROVEN (help example); **live BLOCKED** | Harness `--live-enumerate`/`--live-readonly` enumerate `Tag` (first 5/20 names, property `Tag` then fallback `Name`, `DBTYPE_STR`). |
| `ctGetProperty` | `BOOL (HANDLE,LPCTSTR,void*,DWORD,DWORD*,DWORD)` | Signature PROVEN; **live BLOCKED** | Search-handle scoped only — **not** a project-name accessor. |
| `ctTagGetProperty` | `BOOL (HANDLE,LPCTSTR,LPCTSTR,void*,DWORD,DWORD)` | Signature PROVEN; **not called** | Tag type/units/scales; out of #29–#31 scope unless resume proves a need. |
| `ctList*` (`New/Add/AddEx/Read/Write/Data/Event/Item/Delete/Free`) | header signatures | **Ruled out for V2** | Polling/performance lane; sync tag functions suffice for explicit-name tools (spec story 22). Revisit only if read latency forces it. |
| `ctPoint*` (`Read/Write/ToStr/StrToPoint/GetProperty/BitShift/DataSize/New/Copy/Close/ToPoint`) | header signatures | **Ruled out** | Shared stub RVAs in this build (see Static findings); undocumented behaviour risk. |
| `ctIsConnected`, `ctGetConnectCount`, `ctSetLastError`, licence/product getters, `ctLocaleInfo`, `ctUtcTime*`, event-log exports | exported, **no header, no help** | **Ruled out — do not call** | Presence-only resolved. Unknown stdcall arity. `runtime_status` must derive connectedness from `ctOpen` outcome + process presence, not `ctIsConnected`. |
| `ctEngToRaw` / `ctRawToEng` | `BOOL (double*,double,CTSCALE*,DWORD)` | **Not needed** | Server speaks engineering strings end-to-end (tag read/write + Cicode result are strings). |

## Recommended seam design for #29–#31

New seam in Server, analogous to `IGraphicsBuilderBridge` (spec line 85: fakeable offline for connect/read/write/call/start-stop outcomes incl. not-running and gate-closed), backed by a production `CtApiRuntimeAdapter`. Core stays ctapi-free.

**Initialisation (once, proven necessary)** — resolve Bin from the existing host-environment seam (registry tier, as `diagnose_environment` does), never hardcode beyond the install layout: `SetDllDirectory(Bin)` → `LoadLibrary(Bin\ctapi.dll)` → `GetProcAddress` for the table above → install `AssemblyResolve` probing Bin (only for `Citect.Platform.*` names; return null otherwise). If the DLL is absent ⇒ `internal_error` naming the expected path. x86 only (ADR 0001); the same preparation is required in the *test* host if a live test ever loads the real DLL.

**Threading discipline** — one dedicated, long-lived **MTA** worker thread per adapter instance; all CtAPI calls for the single connection handle execute sequentially on it. Rationale: disconnect-lane MTA≡STA proven; CtAPI calls block for seconds (help), so they must never run on MCP dispatch threads or the Graphics STA thread (which would stall COM work). Each call runs with a watchdog: connect budget ≥5 s (observed 3.4 s to *fail*; live connect latency unknown — start with 15 s), tag read/write 15 s, Cicode 30 s (a long Cicode may legitimately outrun its result buffer per help). On timeout the thread cannot be aborted safely: mark the connection **suspect**, cancel via `ctCancelIO` (Ex lane), close (`ctCloseEx(..,FALSE)`+`ctClientDestroy`), and rebuild on a fresh worker thread — never reuse a wedged handle. The `ctClientCreate`+`ctOpenEx` lane is preferred over `ctOpen` precisely because the pre-obtained handle makes `ctCancelIO` possible during a stuck open (help `ctClientCreate` rationale; both lanes proven to fail identically offline).

**Tool → CtAPI mapping**

| Tool (spec) | CtAPI sequence | Notes |
|---|---|---|
| `runtime_status` (19) | process presence (`Citect32`/`RuntimeManager`) → if present, `ctOpenEx` probe (no tag traffic) → close | Returns **data, never an error**: `{running, connected, last_error}`. `project_name`: **omit/null until a live accessor is proven** — none documented; do not infer from `LASTDATABASE` (currently `PumpDemoLive`, meaningless for a Studio-selected session). |
| `runtime_read_tags` (22) | connect (cached handle) → per tag: `ctTagRead(h, name, buf, 256)` (grow buffer on failure? help: too-small ⇒ fail — retry once at 1024 before reporting per-tag error) | Per-tag partial results: `{tag, ok, value?, error?, gle?, citect_status?}`; one bad name never fails the call. Optional `ctTagReadEx` quality/timestamp fields only if the resume run proves the struct shape. |
| `runtime_write_tag` (23, gated) | gate check → `ctTagWrite(h, tag, valueString)` → read back `ctTagRead` and return both | Single tag per call (spec). Value forwarded as the caller's string verbatim. |
| `runtime_call_cicode` (23, gated) | gate check → `ctCicode(h, expr, 0, 0, buf, sizeof, NULL)` | Forward verbatim; **function-call-shaped input only in practice** (see flag above) — surface the Citect status for anything else. No overlapped mode in V2. |
| `runtime_start` (20) | read-only ini preflight; **no launch promise** | See below. |
| `runtime_stop` (21) | stop only a PID this server session started (tracked at start) | With start blocked, this is refusal-only in practice: a user/Studio-launched Runtime ⇒ refuse with `validation_failed` + reason. |
| `runtime_capture_screenshot` (24) | PrintWindow on the Runtime PID's main window (Graphics-lane technique, ADR 0015) | No CtAPI involvement; window must exist (RuntimeManager-only state ⇒ `validation_failed`/`runtime_not_running`). |

The **Runtime Write Gate** (`--allow-runtime-writes`, ADR 0012) is checked in the adapter/Core before any `ctTagWrite`/`ctCicode` call — fail closed with frozen `validation_failed` (+ a `reason` detail such as `runtime_writes_disabled`; the reason vocabulary is #30/#31's to freeze). Read-only-default servers should open with `CT_OPEN_READ_ONLY`? — **not recommended as the mechanism**: the gate is ours, a read-only handle would make status/write behaviour diverge by launch flag, and `ctOpen` mode semantics against a live Runtime are unproven. Keep mode 0 and enforce the gate in-process (help: READ_ONLY mode also blocks Cicode entirely, which would corrupt the error shape for gated-off calls).

**Error-code mapping to the frozen vocabulary** (`ToolErrorCode`: `validation_failed`, `not_found`, `internal_error`, `runtime_lockout` is the only additive code — no new code may be invented):

- No Runtime process / `ctOpen`(Ex) NULL with `gle=2` / `gle=233`: `runtime_status` ⇒ `{running:false,…}` data; every other Runtime tool ⇒ `validation_failed` with `reason=runtime_not_running` (spec story 25 — **proven trigger**: `gle=2` is the disconnected signature on this install).
- `ctTagRead`/`ctTagWrite` per-tag failure with a Citect status (`gle > 0x10000000`): keep the connection; per-tag entry carries `validation_failed` + raw `gle`/`citect_status` details, **or** `not_found` when the resume run proves which status means "unknown tag" (candidate mapping to confirm live — do not freeze blind). Whole-call failure never happens for multi-tag reads.
- Win32 transport error mid-session (`gle < 0x10000000`, ≠ pending): connection is dead (help guidance) ⇒ tear down, report that tag `validation_failed`/`reason=runtime_not_running` if reconnect also fails with `gle=2/233`, else `internal_error` with raw codes in details. Always include raw `gle` (and derived `citect_status`) in details — the frozen code alone is not diagnosable.
- Load failure (DLL missing after correct Bin resolution, or AssemblyResolve miss): `internal_error` at first Runtime use, naming the missing file. (The run-1 `FileNotFoundException` must be caught by the adapter and mapped, never propagated as a crash.)
- `runtime_start` when the prerequisite is unmet: `validation_failed` + reason naming the Studio prerequisite (exact string #29's to freeze), after the read-only ini preflight. `runtime_start` must never synthesize `[CtEdit]Run`/Computer Setup sections; the `[CtEdit]Run` mutation on `switch_active_project:true` (spec 20) requires a Snapshot Backup first — and the resume run should verify whether setting `[CtEdit]Run` + launching `Citect32 -i` actually starts anything before #29 promises it. Until then, design `runtime_start` as: preflight → if a Runtime for the named project is already up, report it; else launch `Citect32.exe -i"<ini>"` **only** if preflight shows a complete setup, wait a bounded interval polling for `RuntimeManager`+`Citect32` serving processes, and report the honest outcome (this spike's launch stayed up ≥30 s with no RuntimeManager child — a supervisor must not hang or leak that PID; track and report it).

## Harness (retained spike material)

- Path (outside repo, **delete after the live portion completes**): `C:\Users\DELL\AppData\Local\Temp\opencode\ctspike\harness\` (`CtSpike.csproj`, `Program.cs`; built `bin\x86\Release\net48\CtSpike.exe`). Verbatim run logs: `ctspike\baseline-run1.txt` (load failures), `baseline-run2.txt` (MTA), `baseline-sta.txt` (STA), `launch-confirm1.txt`. PE/help extraction scripts beside them (`pe_exports.py`, `extract_help.py`, `help\`).
- Modes: default = disconnected baseline above; `--live-readonly` = connect → read `Bool_ValveOpen` + `Real_TempC` → `ctCicode("Version(0)")` sync → enumerate first 5 tags → disconnect; `--live-enumerate` = connect → enumerate up to 20 tag names; `--live-write <ValveDemoLive|BoolDemoLive>` = read original `Bool_ValveOpen` → write opposite (`1`↔`0`/`True`) → read back → restore original → read back (restore also in `finally`); add `--sta` to run the worker STA. Every mode: 150 s bounded worker join, `GetLastError` captured immediately after each call, timing per call, disconnect in `finally`, exit code logged.

## Remaining live steps (exact runbook to unblock)

Manual prerequisite (**user, in Citect Studio** — the only documented launch path):

1. Open **Citect Studio**, select **`ValveDemoLive`** (preferred) or **`BoolDemoLive`** as the active project. Ensure it compiles clean — known hazard: `ValveDemoLive` with the `Example` include fails compile with 30 chain diagnostics (`examples/valve-demo/README.md` Task A6); if so, remove `Example` from the include chain (Studio UI or MCP `set_project_includes`) and recompile, or use `BoolDemoLive`. Complete the Setup Wizard if prompted (do not hand-edit ini).
2. Activity Bar → **Run**. Wait until Runtime Manager shows the processes started and the startup page is visible. **Leave the Runtime running.** (Current ini `LASTDATABASE=PumpDemoLive` will be superseded by the Studio selection — that is expected and is Studio's own write.)
3. Tell the orchestrator: *"Runtime up: \<ValveDemoLive|BoolDemoLive\>"*.

Agent resume sequence (each step logged verbatim into this ADR's addendum):

4. Verify process state first (CIM: `Citect32`/`RuntimeManager` PIDs, parents, command lines, window titles). Touch nothing not launched this phase. Positively confirm the serving project from the Studio session the user just launched (window title / Runtime Manager) — **writes are permitted only if it is `ValveDemoLive` or `BoolDemoLive`**; for any other project, reads + enumeration only.
5. `CtSpike.exe --live-readonly` → record: connect lane/handle, `ctTagRead` values for `Bool_ValveOpen`/`Real_TempC` (+ any `gle`), `ctCicode("Version(0)")` return + result string, first-5 enumerated tag names (proves/disproves the `ctFindFirst`+`ctGetProperty("Tag")` shape), disconnect result. If `ctOpen` still returns `gle=2` with a Runtime up, stop and record it as a finding (try `--sta` once; a named-computer form needs user credentials — do not invent them).
6. If step 5 connected and the project is a confirmed demo: `CtSpike.exe --live-write ValveDemoLive` (or `BoolDemoLive`) → record original → opposite write → read-back → restore → read-back, all verbatim; confirm the final value equals the original.
7. Optionally `--live-enumerate` for the unknown-tag → Citect-status mapping (read a deliberately bogus name in a follow-up tweak only if the orchestrator approves the harness edit; record its `gle`/`citect_status` to freeze the `not_found` mapping in the seam notes).
8. Confirm final state: harness exited 0, disconnect `ok=True`, Runtime still running untouched, no extra processes. Amend this ADR: BLOCKED lanes → proven with the verbatim outputs; freeze the `not_found` status mapping and any `runtime_status` project-name accessor if one was found. Then **delete** `C:\Users\DELL\AppData\Local\Temp\opencode\ctspike\`.

## Safety & hygiene disclosures

- Writes performed: **none** (no Runtime existed; `ctTagWrite`/`ctCicode` were never called).
- Project/ini files mutated: **none** (ini read-only; no `.dbf`/`.ci`/graphics touched).
- Processes launched by this spike: harness ×3 (all exited; run 1 exit 5 = the disclosed AssemblyResolve-missing failure, runs 2–3 exit 0) and `Citect32.exe` pid 22420 (Lane C confirmation, closed — own PID only). Foreign processes: none existed at start; none were touched. Final state: **no Citect processes running**.
- `git status` at completion: only this ADR file added. Solution rebuilds clean (`dotnet build CitechMcp.sln -p:Platform=x86`: 0 warnings, 0 errors); offline suite untouched (no repo code changed).
