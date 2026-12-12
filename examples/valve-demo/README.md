# ValveDemoLive — Genie lane + Runtime verification (Workstream 2)

Records the 2026-12-12 live runs of `test_genie_and_runtime.py`:
(A) `inspect_genie` + `place_genie` on the existing **ValveDemoLive** project
via MCP only, and (B) whether **Citect Runtime** polls `plc_simulator.py`.

Baseline: commit `6924fe0` (420 offline tests green). Full result JSON:
`genie-runtime-result.json` (run 3 is the canonical run; runs 1–2 were
harness iterations, disclosed below). Simulator log: `plc-genie-stdout.log`.
**The simulator is left RUNNING** (pid 22804 at report time, port 1503).

## Task A — Genie (all Citect construction via MCP `tools/call`)

### Simulator restart + raw checks (non-MCP harness, step A1)
- PID 876 (old-code simulator from the earlier demo) was **already gone** at
  start: no such process, port 1503 free. Nothing was killed in run 1.
- New simulator started detached (auto mode): run 3 pid **22804**.
- Raw Modbus sampling (8 s): coil@1 (start=1) toggled true→false→true;
  TempC@10 varied (16 distinct floats, 22.11–24.90 °C sine swing);
  FlowRate@12 varied (0.0 while closed, 4.10–5.87 while open).
- FC5 validation (new code): `FC5 addr=5 value=0x1234` →
  `["exception", 5, 3]` (function 0x85, code **0x03**, as specified);
  `0xFF00` → echo OK and coil@5 reads back true; `0x0000` → echo OK,
  coil@5 false. Auto-loop only drives coil 1, so scratch writes stick.

### Include chain (A2)
- `diagnose_environment`: version `8.20.0000`, paths via registry tier,
  `studio_running=false`, `graphics_builder_running=false`,
  `studio_lockout_active=false`.
- `list_graphics_library(ValveDemoLive)` before: kinds
  `{template:1, genie_library:5, super_genie_library:4, symbol:0}`,
  chain `[ValveDemoLive, Tab_Style_Include, Library_Controls]`, no BOILER.
- `inspect_project`: direct includes `["Tab_Style_Include"]`, health `ok`.
- `set_project_includes(["Tab_Style_Include","Example"])` (canonical casing
  from `list_projects`, Example appended last, existing entry preserved):
  ok, `includes=["Tab_Style_Include","Example"]`, chain `ok`, no warnings.
  (Written by MCP into INCLUDE.DBF; on reruns it correctly no-ops.)
- Library after: `{template:4, genie_library:21, super_genie_library:21,
  symbol:0}`, chain adds `Example, SxW_Style_Include, Library_Equipment`;
  BOILER present as `genie_library BOILER.ctl` and
  `super_genie_library BOILER.ctm`, both `source_project=Example`.

### inspect_genie Smoke/BOILER (A3) — first live success in registered context
Attempt 1 (via ValveDemoLive): `ok`, `cached=false`,
`source_project="ValveDemoLive"`, `kind="genie"`, `parameter_count=2`:
`Tag` (`default=""`, **`is_likely_standard=true`**) and `Comment`
(`default=""`, `is_likely_standard=false`);
`substitution_parameters=["Comment"]`.
Attempt 2 (same server process): identical data, **`cached=true`** —
cache proof achieved.
Because `Tag` is a likely-standard field (not a substitution), the placement
used `substitutions={"Comment":"Valve genie live test"}` only, per spec.
Note the four non-blocking wiring warnings on that free-text Comment
(`unresolved_reference` for Valve/genie/live/test) — expected, not errors.

Attempt with `project_name="Example"` (after the latch fix, see below):
`builder_project_mismatch` — verbatim: *"Graphics Builder has Project
'VALVEDEMOLIVE' open, not 'Example'. Attach refused; Builder was left
untouched."* (`expected_project=Example`, `actual_project=VALVEDEMOLIVE`).
That refusal is the correct ADR 0007 behavior; selection was not switched
by any workaround.

#### ⚠ Production bug found and fixed (latch hole) — flagging prominently
Run 1 (pre-fix) behaved differently: the Example-project probe **succeeded**
(`cached=false`) because the bridge's one allowed launch-time
`ProjectSelect` latch was still unconsumed — the first attach
(ValveDemoLive) had matched the Builder's `LASTDATABASE` cold-open without
needing a select, so the latch survived and the Example probe consumed it,
**switching Builder selection to Example**. Every later ValveDemoLive call
then refused `builder_project_mismatch` ("Builder has Project 'Example'
open, not 'ValveDemoLive'"), and the companion Studio persisted
`LASTDATABASE=Example`, which also poisoned the first Runtime attempt.
Root cause: `EnsureAttachedOnSta` only set `_launchSelectDone` on the
select path, not on the already-matching path. Minimal fix (this
workstream, with regression test
`AttachConsumesLaunchSelectWhenColdLaunchAlreadyMatches`):
when `_launchedByUs` and the selected project already matches, consume the
launch select. Full offline suite after fix: **421 passed, 2 skipped**
(420 + 1 new). Run 2/3 above are post-fix and show the expected refusal.
Files: `src/CitechMcp.Server/GraphicsBuilder/GraphicsBuilderBridge.cs`,
`tests/CitechMcp.Tests/GraphicsBuilderBridgeTests.cs`. **No commit made**
(orchestrator lands).

### Page create / place / properties / inspect / preview (A4–A5)
- `create_graphics_page(ValveDemoLive, "ValveGenieTest",
  template_name="tab_style_1")`: **succeeded on attempt 1** (style-only
  form, new `.ctt` fallback) in run 2. (Run 3 rerun correctly refused
  `validation_failed/page_exists` and the script proceeded on the existing
  page — see rerun note.)
- `mutate_graphics_page` placements: `place_genie {library_project_name:
  "Example", library_name:"BOILER", genie_name:"Smoke", x:100, y:100,
  substitutions:{Comment:"Valve genie live test"}}` → **AN 4** (run 2) /
  AN 8 (run 3 rerun), `object_type="Genie"`, saved=true; plus rectangle
  (AN 6/10, `SquareV3`) and number_display (AN 7/11, `Text`).
- `set_properties`: rectangle `fill_color=5`, number_display
  `display_value="Real_TempC"` — both applied, saved=true, no warnings.
- `inspect_graphics_page`: AN 4 `Genie` present (asserted by AN+class;
  inspect objects expose `an/object_type/class` only, no genie name field).
- `preview_graphics_page`: STANDARD base64 decode, no repair hacks →
  `examples/valve-demo/preview_genie.bmp` (88054 bytes, magic `424d0e00`),
  lane=`com_thumbnail`, mime=`image/bmp`, dims **200×110**. (Lane-1
  thumbnail only, as in prior demos.)

### Compile (A6) — FAILS with Example in chain (no F4019)
`compile_project(pack_first=false)`: envelope ok, **`success=false`,
`diagnostic_count=30`** (identical in runs 2 and 3). No `F4019` anywhere, so
the prescribed F4019 pack/relaunch remedy did not apply (and INCLUDE.NDX
survived the MCP include write — compile read the chain fine).
Codes: `{E2090:12, E2078:4, E2021:3, E2123:3, W1007:2, W1037:1, E2133:1,
E2106:1, E2093:1, E2100:1, W1030:1}`. First rows verbatim:
`E2021 Record already defined {localhost}` (NETADDR), `E2021 {Cluster1}`
(CLUSTER), `E2078 Cluster not found` ×4 (Example ALMSRV/REPSRV/TRNSRV/
SCANNER with blank CLUSTER), `W1037 IO server "IOServer" is not defined`,
`E2133 … Plant … already present` (EQUIP). These are the known
post-Example chain artifacts (duplicate `localhost`/`Cluster1` from
Example+ValveDemoLive, Example `*SRV` blank-cluster rows — same class as
ADR 0009 Phase O's 82-diagnostic temp baseline). **Zero-diagnostics compile
is unattainable while Example is included and both projects define
Cluster1/localhost**; no non-MCP fix was attempted. Full list in
`genie-runtime-result.json → task_a.compile_attempts[0].diagnostics`.

Rerun note: `ValveGenieTest` now contains two placement sets (runs 2+3:
Genie ANs 4 and 8, rectangles 6/10, displays 7/11). Delete/rebuild the page
in Studio if a pristine single-genie page is wanted.

## Task B — Citect Runtime polling: BLOCKED at project selection (no polls)

Launch forms tried (install evidence: help documents **only** the
`-i"<ini>"` form for `Citect32.exe`/`CitectIDE.exe`; there is **no
project-name switch**. The real `citect.ini` `LASTDATABASE=ValveDemoLive`
was verified at launch):
1. Plain `Citect32.exe` (run 3, pid 5616): exits 0 in seconds, **zero
   windows, zero simulator connections**. It delegates to RuntimeManager.
2. Documented raw form `Citect32.exe -i"<real citect.ini>"` (experiment):
   same delegation; RuntimeManager spawned as child with `-i"<ini>"`,
   then the same refusal. List-argv quoting variants only produced the
   modal *"The Citect.INI was not found. … you must use the -I command
   line argument"* (pid 3196/14520 experiments, closed afterwards).

Exact blocker text (Citect logs,
`ProgramData\AVEVA\Citect SCADA 2018 R2\Logs\tracelog.RuntimeManager.*.dat`):
- `Failed to load the configuration due to error=Failed_NoProjectSelected`
- `No Project is currently selected. To select a project, run it from Citect Studio.`

Help prerequisite ("Run a Project"): *"After you have compiled a project
and run the Setup Wizard, you will be ready to launch runtime… select
Run on the Activity Bar"* (i.e. Studio → Run). Per task scope, Studio GUI
Computer Setup Wizard / Run automation is out of scope and no setup was
invented by hand-editing ini/project tables. (Independently, the current
compile fails with the 30 diagnostics above, which would also gate a
Studio Run.) **No runtime screenshots were taken** (no runtime window ever
existed in these launches); simulator runtime-phase counts are therefore
FC1=0, FC3-start10=0, FC3-start12=0, exceptions=0 (vacuous — nothing
connected).

Corroborating prior evidence that the project *can* run when launched from
Studio: the install syslog shows a successful run earlier today
(10:16:48 `Citect (32 bit) (PID 8860) Startup 8.20`, demo licence 600 min;
10:16:50 *"Showing startup page 'ValveDemo'"*; IOServer log: `Channel
ValvePort is Online`, `Unit '1' Port ValvePort is Online` — against the
pre-Example compiled database). That session was not launched by this
script.

## Every non-MCP action (disclosed)
- Debug x86 rebuild of the server exe (setup only), plus rebuild after the
  latch fix; offline test runs.
- Simulator process management + raw Modbus FC1/FC3/FC5 probes (harness).
- Read-only inspection: real `citect.ini` LASTDATABASE lines, Citect
  syslog/tracelog tails, process listings.
- Closing **this script's own** Studio/Builder lanes: run 2/3 end-of-Task-A
  close — `CloseMainWindow` first; CtDraw32 needed `Stop-Process -Force`
  on our own PID after graceful close failed (page was already saved;
  compile had finished). Run-1 orphan lane (from the crashed run) closed
  gracefully by hand. RuntimeManager processes spawned by our launches
  closed/terminated (own PIDs only; no main window exists to close).
- Runtime launch experiments (plain / `-i` forms) and window enumeration +
  log reads. Temporary experiment scripts lived outside the repo
  (`%LOCALAPPDATA%\Temp\opencode\rt_experiment*.py`, `enumwin.py`).
- **Foreign processes were never touched**: during the experiments a
  Studio (`CitectIDE.exe` pid 21688) + embedded Builder (`CtDraw32.exe
  /I"<ini>" /e` pid 13244) appeared that this script did not launch;
  they were left exactly as found.
- No direct `.dbf` edits, no COM scripting, no production changes other
  than the flagged latch fix + its regression test. No git commit/push.

## Rerun / stop everything
```powershell
# rerun (simulator is restarted by the script; Example include already set,
# ValveGenieTest page exists -> placements are added again, see rerun note)
python examples\valve-demo\test_genie_and_runtime.py
# stop the simulator left running (verify cmdline first!)
Get-CimInstance Win32_Process -Filter "ProcessId=22804" | Select-Object CommandLine
Stop-Process -Id 22804
```
To watch the valve live in Runtime, use Studio → Run for ValveDemoLive
after resolving the 30 compile diagnostics (or temporarily remove Example
from the include chain via `set_project_includes` and recompile — the
pre-Example compile was clean). RuntimeManager's own error says the same:
*"run it from Citect Studio"*.

## Final process state (at report time)
- Simulator: **python pid 22804 RUNNING** (`plc_simulator.py`, :1503).
- Runtime: **not running** (blocked above; nothing to leave up).
- Foreign Studio/Builder (21688/13244): running, untouched, not ours.
