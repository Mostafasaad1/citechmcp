# Runtime Commissioning, Static Cross-Reference Audit, PLC I/O Import & Project Portability (V4.0)

CitechMCP V4.0 expands beyond project authoring and HMI graphics into full SCADA commissioning, static engineering verification, bulk PLC I/O ingestion, and portable project archiving—adding **9 new MCP tools** (55 → 64) across two complementary pillars while preserving all existing safety invariants (**System Project** protection, **Studio Lockout**, **Runtime Lockout**, per-**Project** write locks, **Snapshot Backups**, **Runtime Write Gate**, and the frozen `ToolErrorCode` vocabulary).

## Decisions

### 1. Live Runtime Alarms, Historical Trends & Declarative FAT (4 tools)

- **Mandatory Phase-0 CtAPI Alarms & Trends Spike first:** Before implementing production CtAPI bindings for live alarms and historical trends, a read-only/single-action Phase-0 spike against a live compiled **Project** on Citect SCADA 2018 R2 MUST lock verbatim:
  - `ctFindFirst` / `ctFindNext` / `ctGetProperty` / `ctFindClose` table names, filter grammar, and property names for live **Alarms** (`"Alarm"`) and historical **Trend Tags** (`"TrnQuery"` or vendor-documented equivalent),
  - Exact `ctCicode` signatures, privilege/session requirements, and return codes for alarm actions (`AlarmAck`, `AlarmDisable`, `AlarmEnable`),
  - End-of-table / empty-result / invalid-filter Citect status codes (building on ADR-0016's `347` / `424` mappings).
  - Spike verdicts will be appended to this ADR before any Runtime production code is written.
- **Strict ADR-0012 Runtime Write Gate alignment:**
  - `runtime_list_alarms` and `runtime_query_trends` are strictly read-only and work without `--allow-runtime-writes`.
  - `runtime_alarm_action` and any `runtime_run_fat` suite containing mutating steps (`write_tag`, `alarm_action`, `call_cicode`) MUST fail closed **before step 0 executes** with `validation_failed` (`reason: "runtime_writes_disabled"`) unless `--allow-runtime-writes` is enabled.
  - Pure read-only **FAT Suites** (only `assert_tags`, `assert_alarms`, `assert_trends`, `wait`) run cleanly even without `--allow-runtime-writes`.
- **Stateless declarative `runtime_run_fat` with automatic tag restoration:**
  - Single-call stateless execution over ordered steps (`write_tag`, `wait`, `assert_tags`, `assert_alarms`, `alarm_action`, `assert_trends`, `call_cicode`), reusing the existing `INativeCtApi` / `MtaWorkerQueue` per-call seam (ADR-0016/0017).
  - `auto_restore: true` by default: before the first write to each distinct **Variable Tag**, read and snapshot its original value; in a `finally` block (even on assertion failure or step error), attempt best-effort restoration in reverse order and emit a structured `restored_tags[]` audit table.
- **Out-of-Project FAT report persistence:**
  - Optional `save_report` (`json`, `markdown`, or `both`) writes under CitechMCP's backup/reports root (`<BackupRoot>/fat-reports/<project>/<timestamp>_<suite>.{json,md}`) or a caller-provided `output_dir`, explicitly refusing any target inside a registered `<UserRoot>\<Project>` directory so reports write cleanly while **Runtime** is running without touching the **Project** directory or weakening **Runtime Lockout**.

### 2. Static Cross-Reference Audit, Canonical PLC I/O Import & `.ctz` Portability (5 tools)

- **Offline-first Cross-Reference & Static Project Audit (`find_tag_references`, `audit_project`):**
  - Default mode inspects DBF tables (`VARIABLE`, `DIGALM`, `ANAALM`, `ADVALM`, `TREND`, `ALMCAT`, `EQUIP`, `UNITS`, `CLUSTER`, `PARAM`, `PAGES`, `INCLUDE`, `MASTER`) and all `.ci` **Cicode Files** via a token-aware Cicode scanner (ignoring `//`, `/* */`, and `!` comments plus string literals) with zero COM calls—working safely even while Studio or **Runtime** is open.
  - Optional `include_graphics_pages: true` adds read-only **Graphics Page** expression/animation/Genie-substitution scanning via the existing `IGraphicsBuilderBridge` seam (gated by Studio availability/bridge rules).
  - `audit_project` checks duplicate `(Cluster, IO Device, Address)` assignments, dangling tag references in Alarms/Trends/Cicode/Pages, orphan/unused **Variable Tags**, broken Cluster/IO Device/Alarm Category/Equipment links, missing `[Page]Startup` pages, and broken/circular **Include** chains.
- **Strict all-or-nothing Canonical I/O Map ingestion (`import_io_list`):**
  - Accepts inline JSON rows, inline CSV text, or a CSV/JSON file path describing **Variable Tags** plus optional declarative **Alarm** and **Trend Tag** generation.
  - Pre-validates 100% of rows (IO Device/Cluster/Category existence, Citect data type, address presence, intra-batch duplicate tag names or `(unit, addr)` collisions) before writing a single byte (ADR-0004).
  - Supports `dry_run: true` (read-only preview working even while Studio/Runtime is open) and `conflict_policy: "upsert" | "skip" | "fail"` (default `"upsert"`).
  - Live writes honor **System Project** block, **Studio Lockout**, **Runtime Lockout**, per-**Project** write lock, a single multi-table **Snapshot Backup**, atomic staged swaps, and `.NDX` index invalidation (ADR-0003).
- **Portable `.ctz` Archive Export & Brand-New-Only Import (`export_project_archive`, `import_project_archive`):**
  - `export_project_archive` packages a registered **Project** into a `.ctz` ZIP archive via temp-file + atomic move, excluding compiled/transient artifacts (`.RDB`, `.NDX`, `.bak`, `.tmp`, `errlog.dbf`) by default (`include_compiled: true` opt-in), refusing to overwrite an existing `.ctz` unless `overwrite: true`.
  - `import_project_archive` ALWAYS imports into a **brand-new Project name only** (refuses any existing registered **Project**, existing destination directory, or **System Project** name—never overwrites existing projects), enforces strict zip-slip / path-traversal / size limits, cleans up temp staging on any failure, invalidates stale `.NDX` files, registers in `MASTER.DBF` with a **Snapshot Backup**, and emits **non-blocking warnings** for any **Includes** in `INCLUDE.DBF` that are not registered locally.

## Considered Options

- **Stateful multi-call FAT session (`start_fat` / `step_fat` / `end_fat`):** Rejected because orphaned sessions could leave modified plant/simulator tags unrestored if an agent disconnects mid-test.
- **Saving FAT reports inside `<Project>\reports\`:** Rejected because it would require punching a hole in **Runtime Lockout** while **Runtime** is active and would pollute the Citect **Project** directory.
- **Allowing `import_project_archive(overwrite: true)` over existing Projects:** Rejected to eliminate accidental destructive overwrites of active engineering projects; engineers can import under a new name or restore from **Snapshot Backups**.
- **Best-effort partial writes in `import_io_list`:** Rejected because partial tag/alarm/trend imports violate ADR-0004 strict DBF validation and leave half-provisioned projects on typoed CSV sheets.

## Consequences

- CitechMCP grows from 55 to **64** tools while keeping `ToolErrorCode` frozen and all existing 55 tools 100% backward-compatible.
- All Runtime commissioning features stay strictly behind the Phase-0 CtAPI Spike and ADR-0012's **Runtime Write Gate**.
- Static auditing and `import_io_list(dry_run: true)` give agents fast, zero-COM engineering feedback even while Studio or **Runtime** is running.
- Agents and engineers gain portable `.ctz` round-trips and end-to-end automated commissioning proofs (live alarms + archived trend readback + auto-restored FAT suites).

## Phase-0 Spike Addendum (2026-12-14)

Executed live on this Citect SCADA 2018 R2 install (`D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2`) under GitHub Issue #69. **Zero production/test code was modified**; the only committed repo edit is this addendum. All probes ran against a disposable clone in `%TEMP%\v40-ctapi-spike\` (deleted after capture) with a throwaway x86 net48 probe harness using the ADR-0016 Lane-A load sequence (`SetDllDirectory(Bin)` + Bin-probing `AssemblyResolve` + `LoadLibrary(Bin\ctapi.dll)` + `GetProcAddress` for `ctOpen`/`ctClose`/`ctTagRead`/`ctCicode`/`ctFindFirst`/`ctFindNext`/`ctFindClose`/`ctGetProperty`/`ctFindNumRecords`).

### Method, isolation, and hygiene (verbatim evidence)

- Clone source: existing compiled project `MixerTankLive` (Digital alarm `Alm_AgitatorOff` on coil `00001`, Analog alarm `Alm_BatchTempHigh` HIGH=80/HIGHHIGH=90 on `Real_BatchTempC`, periodic trends `Tr_BatchTempC`/`Tr_TorqueNm` at `00:00:02`, Cluster `Cluster1`, equipment `BatchPlant.Mixer1`), copied in full to `%TEMP%\v40-ctapi-spike\work\Data\User\MixerTankLive` plus `Tab_Style_Include`/`Library_Controls`/`System` full and `Include`/`SxW_Style_Include`/`Library_Equipment`/`CSV_Include` tables-only; verbatim `MASTER.DBF` copy + placeholder folders for every registered project + single-row raw `PATH` remap for `MixerTankLive`. Temp ini is a full copy of the real `Config\citect.ini` seeded into temp `Data\Config\` (all real Config files copied, attributes cleared) with `[CTEDIT]` `USER=`/`DATA=`/`RUN=`/`Config=`/`LASTDATABASE=MixerTankLive`/`LASTDATABASEPATH=`/`LASTSETUPPATH=`/`Logs=` redirected to temp. The production server ran isolated as `--user-root <temp>\Data\User` (also `CITECHMCP_USER_ROOT`).
- Simulator: in-process Python Modbus TCP server (FC1/2/3/4/5/6/15/16), coils wire0=`Bool_AgitatorRun`, wire1=`Bool_HeaterOn`; holding float pairs at wire offsets 10/12/14 = `Real_BatchTempC`/`Real_ViscosityCp`/`Real_TorqueNm`. **Float word order is per-project**: this project's REALs are **CDAB** (its `VARIABLE.DBF` comments say so; empirically locked — see deviations). Fixed mode `BatchTemp=95` for alarm/action probes; sine mode `88+10·sin(2πt/12s)` for the trend probe.
- **Compile deviation (disclosed):** a foreign Citect Studio+Builder session on the *real* ini (`OperatorHmiV34`, PIDs 26308/208, started 09:02 during the spike window, never touched by this spike) held the single-instance Builder COM lane: `compile_project` failed `0x80010111`/`0x80080005` (`CoCreateInstance(GraphicsBuilder.Application)`) and `pack_project` failed `studio_lockout`. Direct `CtCmp32.exe /I"<temp ini>" MixerTankLive` (cwd=project dir) was proven once in isolation (forced-full-compile via its *Nothing to compile → Yes* modal regenerated temp `_PORTS.RDB` containing the new ephemeral port; real project `_PORTS.RDB` hash unchanged) but then hung >600 s with the foreign Builder present. The successful probe runs therefore used the clone's **precompiled RDBs as-is** with the simulator bound to the project's own compiled endpoint `127.0.0.1:1506` (verified free; the protected pump simulator port 1504 was never used or touched). No recompile was needed for the CtAPI contracts.
- Runtime launch: production `runtime_start` (`Citect32.exe -i"<temp ini>"`) — its internal 15 s `ctOpen` probe timed out behind the keyless licence modal (`Error` / `No protection key found / Press OK to run in Demo Mode?`), which was dismissed **only on spike-owned PIDs** (snapshot-diff + temp-ini cmdline verified); servers then came up and tags served. `runtime_stop` returned `ok=True` on both successful runs.
- Real-file SHA-256 **before**: `User\MASTER.DBF` `3C8074F872456FA1B8833DF04339D2A2C51B55A964234F82E179300633F90860` (14,601 B); `Config\citect.ini` `7DD7FCE10E596FE78AC7F475FE58C579177A2AB5435151416DD498E30F724E2D` (5,007 B). **After**: `MASTER.DBF` byte-identical (same hash). The real `citect.ini` hash changed **once, at 09:04, to `00C0143B…` (5,175 B, `LASTDATABASE=OperatorHmiV34`)** — attributable to the foreign OperatorHmiV34 Studio session above (opened 09:02 on the real ini), not to this spike: every spike process carried the temp ini (verified by cmdline), the ini hash was unchanged across both successful probe runs, and no spike process was ever launched against the real ini. The pump simulator `python` PID 9904 on `127.0.0.1:1504` (since 2026-12-12 11:29:39) was never signalled and was still listening at close-out.
- **Final process check: zero spike-owned Citect processes** (`CitectIDE`/`CtDraw32`/`CtCmp32`/`Citect32`/`RuntimeManager`/`SE.Scada.RuntimeManager.BackEndHost` with temp-ini cmdlines all gone; the only remaining Citect processes are the foreign pair 26308+208). Throwaway harness, driver, sim, and the whole `%TEMP%\v40-ctapi-spike\` tree were deleted after capture.
- Disclosed probe anomalies: (1) run 2 of the action/trend probes reused the run-1 word order **ABCD** and read all REALs as `0` (Bool coils correct) — superseded by the CDAB-locked run above; its `STATENUMERIC` transitions for the *digital* alarm (STATE=ON throughout) remain valid, its analog-Alarm values do not. (2) The first trend-probe process exceeded the driver's 420 s wrapper after completing (log complete through `PROBE-END`).

### Static findings (vendor header + installed help, read-only)

- `Bin\ctapi.h` (273 lines, all `CTAPICALL __stdcall`): `ctFindFirst(HANDLE,LPCTSTR,LPCTSTR,HANDLE*,DWORD)`, `ctFindNext(HANDLE,HANDLE*)`, `ctFindClose(HANDLE)`, `ctFindNumRecords(HANDLE)`, `ctGetProperty(HANDLE,LPCTSTR,void*,DWORD,DWORD*,DWORD)`, `DBTYPE_I4=3`, `DBTYPE_R8=5`, `DBTYPE_UI4=19`, `DBTYPE_UI8=21`, `DBTYPE_STR=129`.
- Help `ctFindFirst`: tables `Trend`, `DigAlm`, `AnaAlm`, `AdvAlm`, `HResAlm`, `ArgDigAlm`, `TsDigAlm`, `TsAnaAlm`, `Alarm`, `AlarmSummary`, `Accum`, `Equip`, `Tag`, `LocalTag`, `Cluster`; filter grammar `"PropertyName1=FilterCriteria1;PropertyName2=FilterCriteria2"`, `*` wildcard, empty/`"*"`/`NULL` = all rows, `dwFlags` must be 0. Alarm data search is **not** table `"Alarm"` + query string (that is the configured-alarm table); historical alarm archive is `ALMQUERY,…` in `szTableName`.
- Help `ctGetProperty`: meta-properties `object.fields.count`, `object.fields(n).name`, `.type`, `.actualsize` enumerate a row's fields — **proven live below; #73 should use discovery, not a guessed field list.**
- Help `TrnQuery`/`Display_Mode`/`Returned_Data`: trend archive search puts the command in `szTableName` (filter `NULL`); returned properties are `DateTime` (seconds since 1970 UTC), `MSeconds` (0–999), `Value` (double), `Quality` (bitfield: bits 0–3 value type, 4–7 value quality, 8–11 last-value quality, bit 12 partial). The documented syntax line lists 10 arguments ending `InstantTrend,SamplePeriod` — **live evidence below shows the 10-argument form fails (status 274) and the 8-argument form (through `DataMode`) works; #73 must use the 8-argument form.**
- Help `ctCiCode` example: `AlarmAck(0,)`; array/pointer Cicode functions are unsupported ("`TrnGetTable()` … call a Cicode wrapper instead") — confirmed live (status 256 below).
- Installed SA/Tab `.ci` call sites (read-only): `AlarmAckTag(tag, cluster)`, `AlarmDisableTag(tag, cluster[, endTime, comment])`, `AlarmEnableTag(tag, cluster)`, `AlarmClearTag(tag, cluster)` (`TabAlmTable.ci`); `AlarmAck(0, AN)` single-row and `AlarmAck(1, listAN[, cluster])` list forms, `AlarmDisable(0, AN, "", endTime, comment)` (`TabAlarm.ci`); `AlarmAckRec(nRecord, sCluster)` (SA summary records); shelving endtime is GMT epoch seconds, `0` = indefinite (`ShelveForm.ci`); disable bit `c_STATENUMERIC_DISABLE_MASK = 0x200` (`TabAlarm_Utility.ci:113`).

### Probe 1 — Live alarm query (`ctFindFirst`/`ctFindNext`/`ctGetProperty`/`ctFindClose`): LOCKED

Connect: `ctOpen handle=0x5E927C8 gle=0 elapsedMs=128`. Simulator state: `Bool_AgitatorRun=1`, `Real_BatchTempC=95` (verbatim `TAGREAD` lines all `ok=True gle=0`).

`ctFindFirst(h,"Alarm",NULL,…)` → search handle, `gle=0`, `ctFindNumRecords=3`; end-of-table `ctFindNext` → `ok=False gle=268435803 (0x1000015B, CitectStatus=347)`; `ctFindClose ok=True`. Rows (all *configured* alarms, active and off alike):

```
ALARMROW idx=0 TAG=Alm_AgitatorOff NAME=Agitator Off STATE=ON CATEGORY=60 CLUSTER=Cluster1 ALARMTYPE=Digital PRIORITY=0
ALARMROW idx=1 TAG=Alm_BatchTempHigh NAME=Batch Temp High STATE=HIGH HIGH CATEGORY=60 CLUSTER=Cluster1 ALARMTYPE=Analog PRIORITY=0
ALARMROW idx=2 TAG=Alm_TorqueHigh NAME=Torque High STATE=OFF CATEGORY=60 CLUSTER=Cluster1 ALARMTYPE=Advanced PRIORITY=0
```

`object.fields.count` on an `Alarm` row → **40 fields**, all `type=129` (STR): `CLUSTER, TAG, NAME, DESC, HELP, CATEGORY, STATE, TIME, DATE, AREA, ALMCOMMENT, VALUE, HIGH, LOW, HIGHHIGH, LOWLOW, DEADBAND, RATE, DEVIATION, PRIORITY, STATE_DESC, OLD_DESC, ALARMTYPE, EQUIPMENT, ACQERROR, HISTORIAN, ITEM, CUSTOM1..CUSTOM8, RECNO, TYPENUM, FORMAT, STATENUMERIC, ERROR`. Verbatim samples: `STATE=ON`, `TIME=09:28:16 AM`, `DATE=12/14/2026`, `CATEGORY=60` (STR even though numeric), analog row `VALUE= 95.00`, `HIGH=80`, `HIGHHIGH=90`, digital row `VALUE=` (empty), `STATENUMERIC=161` (digital ON unack), `430` (analog HIGH HIGH unack), `RECNO=22/23`, `TYPENUM=0` digital / `1` analog, `ALARMTYPE=Digital|Analog|Advanced`. `DigAlm` → 26 fields (Alarm minus `VALUE/HIGH/…/PRIORITY/STATE_DESC/OLD_DESC/ALARMTYPE/FORMAT/STATENUMERIC`); `AnaAlm` → 36 fields (Alarm minus `PRIORITY/STATE_DESC/OLD_DESC/ALARMTYPE`, plus `FORMAT=2097670` non-empty); `AlarmSummary` → 59 fields (adds `ONDATE/ONDATEEXT/ONTIME/ONMILLI/OFFDATE/OFFDATEEXT/OFFTIME/OFFMILLI/DELTATIME/ACKDATE/ACKDATEEXT/ACKTIME/USERNAME/FULLNAME/USERDESC/SUMSTATE/SUMDESC/NATIVE_SUMDESC/COMMENT/NATIVE_COMMENT/INVARIANTRECORDID`).

Candidate-property verdicts via `ctGetProperty(...,DBTYPE_STR=129)` on an `Alarm` row (verbatim pattern `PROP Alarm.X ok=True … gle=87` — **gle=87 on success is a stale thread error; #73 must ignore gle when the call returns TRUE**): succeed — `NAME,TAG,DESC,STATE,CATEGORY,PRIORITY,CLUSTER,AREA,EQUIPMENT,HELP,ALMCOMMENT,VALUE,HIGH,LOW,HIGHHIGH,LOWLOW,DEADBAND,RATE,DEVIATION,STATE_DESC,OLD_DESC,ALARMTYPE,TIME,DATE,CUSTOM1,Name(case-insensitive hit)`. Fail with `gle=268435804 (CitectStatus=348)` — `ONTIME,OFFTIME,ACKTIME,DISABLED,TYPE,FullName,SUMSTATE` (summary-only or nonexistent on the `Alarm` table; use `AlarmSummary` for on/off/ack times).

Filters on `"Alarm"` (verbatim `FILTERRESULT` lines; empty result = `ctFindFirst` returns NULL with status **347**, identical to end-of-table):

| filter | result |
|---|---|
| `NULL`, `""`, `"*"` | all 3 rows |
| `TAG=Alm_AgitatorOff`, `TAG=Alm_*`, `STATE=*`, `STATE=ON`, `STATE=OFF`, `CATEGORY=60`, `CLUSTER=Cluster1`, `NAME=*Off*`, `NAME=*High*`, `STATE=ON;CLUSTER=Cluster1` | works (exact `STATE` strings are `ON`,`OFF`,`HIGH`,`HIGH HIGH`,… — see below) |
| `TAG=NoSuchAlarm*`, `CLUSTER=NoSuchCluster`, `STATE=UNACK`, `STATE=ACK` | NULL + status **347** (empty; `UNACK`/`ACK` are **not** STATE values) |
| `CATEGORY=*`, `BOGUSFIELD=x` | NULL + status **413** (`0x1000019D`) — invalid filter |
| bogus table `"NoSuchTableXYZ"` | NULL + status **347** |

`STATE` vocabulary observed: `ON`, `OFF`, `HIGH`, `HIGH HIGH` (analog severity words, **not** ack state). Ack/disabled state lives in `STATENUMERIC` (see Probe 2). `AlarmSummary` (archive) rows carry `SUMSTATE` with the same words plus `ONTIME/OFFTIME/ACKTIME/ACKDATE/USERNAME=System` (verbatim `SUMROW … SUMSTATE=ON ONTIME=09:28:16 AM ACKTIME=09:28:16 AM`).

### Probe 2 — Alarm actions via `ctCicode`: LOCKED (Tag forms work; AN/list forms do not)

All calls synchronous (`window=0, mode=0, NULL` overlapped, 4096-char result). Verbatim `CTCICODE` lines (trimmed to expr/ret/result/gle):

| expression | ret | result | gle | elapsed |
|---|---|---|---|---|
| `Version(0)` | 1 | `8` | 0 | 0 ms |
| `AlarmAckTag("Alm_AgitatorOff", "Cluster1")` | 1 | `0` | 0 | 41 ms |
| `AlarmAckTag("Alm_BatchTempHigh", "Cluster1")` | 1 | `0` | 0 | 1-4 ms |
| `AlarmAckTag("Alm_AgitatorOff", "")` | 1 | `0` | 0 | 1 ms |
| `AlarmAckTag("NoSuchAlarmXYZ", "Cluster1")` | 1 | `0` | 0 | 2 ms (**unknown tag silently succeeds**) |
| `AlarmAckTag("Alm_AgitatorOff", "NoSuchCluster")` | 1 | `403` | 0 | 0 ms (error number **in result**) |
| `AlarmDisableTag("Alm_AgitatorOff", "Cluster1")` | 1 | `0` | 0 | 2000 ms first call, 4 ms later |
| `AlarmDisableTag("Alm_BatchTempHigh", "Cluster1", 0, "v40-spike2")` | 1 | `0` | 0 | 0-1 ms |
| `AlarmEnableTag(<either>, "Cluster1")` | 1 | `0` | 0 | 1-13 ms |
| `AlarmAck(0,)`, `AlarmAck(0,0)`, `AlarmAck(0,1)`, `AlarmAck(1,0,"Cluster1")`, `AlarmDisable(0,0,"",0,"v40-spike")`, `AlarmEnable(0,0)` | 1 | `274` | 0 | 0 ms (**AN/list forms unusable in standalone Runtime**) |

No login/privilege was needed (no user session; summary `USERNAME=System`). Success = `ret=1` **and** result string `"0"`; function errors ride in the result string (`274` invalid AN/list, `403` unknown cluster) with `gle=0`. #73 must parse the result string, not just `ret`.

**State transitions (immediate re-query proof):** `STATE` text does **not** change on ack/disable/enable (`ON`→`ON`, `HIGH HIGH`→`HIGH HIGH` in every re-query). Transitions are visible in `STATENUMERIC` and `AlarmSummary`:

- Digital ack: `Alarm.STATENUMERIC` `161` (ON, unack, run 1) → `209` (ON, acked) — delta `+48 (0x30)`, persisted across the run-2 restart.
- Digital disable/enable (run 2, `STATE=ON` throughout): `Alarm.STATENUMERIC` `209` →(disable, Alarm row unchanged; newest `AlarmSummary` record `209`→`737`)→(enable) `737` with `TIME` advancing to the enable instant →(final ack) `209`. `737-512=225`; with the documented disable mask `0x200` (512), disabled records carry the `0x200` bit. #73 should decode disabled as `(STATENUMERIC & 0x200) != 0` and treat the remaining low bits as opaque state (do not hard-decode ack bits beyond the observed `161↔209` pair).
- Analog ack proof via summary: after run-1 `AlarmAckTag("Alm_BatchTempHigh",…)`, the summary record shows `ACKTIME=09:36:05 AM` (= ack instant), `ON=09:28:52`, `USERNAME=System`, even though `SUMSTATE` stays `HIGH HIGH`. Run-2 oscillation later appended `OFFTIME=09:43:06`/`09:43:11` records as the sine crossed HIGH=80 — summary is append-per-transition, newest last in enumeration as probed.
- Analog `STATENUMERIC` moved `416→176` on the run-2 disable (run-2 analog was OFF/`VALUE=0.00` due to the disclosed ABCD anomaly; treat the delta as corroborating bit movement only, not a clean ack pair).

**Locked #73 mapping:** `ack → AlarmAckTag("<TAG>", "<CLUSTER>")`; `disable → AlarmDisableTag("<TAG>", "<CLUSTER>")` (4-arg `,0,"<comment>"` indefinite-shelve form also proven); `enable → AlarmEnableTag("<TAG>", "<CLUSTER>")`. Readback = re-run `Alarm` filtered by `TAG=` and compare `STATENUMERIC` (via `object.fields` discovery, STR) ± `AlarmSummary` `ACKTIME`. Category/all ack has **no** proven Tag-form equivalent (AN/list forms return 274 standalone) — #73 `ack_category`/`ack_all` must enumerate via `runtime_list_alarms` and ack per-tag, or fail closed; do not promise `AlarmAck(1,…)` semantics.

### Probe 3 — Historical trend query: LOCKED (8-arg `TRNQUERY` + legacy `CTAPITrend`)

Forms tried verbatim (`endUnix=1797234199`, `endMs=782` at probe time; filter always `NULL` except the plain-table control):

| `szTableName` form | `ctFindFirst` verdict |
|---|---|
| `"TrnQuery"` + filter `TAG=Tr_BatchTempC` | NULL, status **274** (`0x10000112`) |
| `TRNQUERY,<end>,<ms>,2,10,Tr_BatchTempC,0,1,0,0` (documented 10-arg) | NULL, status **274** (also with quoted tagname, trailing `'`, DisplayMode 1, Period 1) |
| `"TRNQUERY,…10-arg…"` (whole string quoted) | NULL, status **347** |
| **`TRNQUERY,<end>,<ms>,2,10,Tr_BatchTempC,0,1`** (8-arg, through DataMode=1) | **works**: 11 rows for NumSamples=10, `gle=0` |
| `CTAPITrend("07:43:19", "12/14/2026", 2, 10, 0, "Tr_BatchTempC")` (legacy, explicit start) | **works**: 10 rows |
| `CTAPITrend("","",2,10,1,"Tr_BatchTempC")` (legacy, empty start = latest) | **works**: 10 rows |

8-arg `TRNQUERY` fields (discovery + typed reads, verbatim): 4 fields — `DATETIME` (STR `1797235584`; typed I4/UI4/R8 all read `1797235584`, UI8 fails status **8195**), `MSECONDS` (STR, I4/UI4/R8 `35`), `VALUE` (STR forms `6.406445605e-014`/`0.` on bad samples; R8 typed `6.406445605E-14`, I4 reads `0`), `QUALITY` (STR/I4/UI4/R8 `4369`/`513`/`274`…). `ctFindNumRecords` on a trend search returns `-1` with gle status **256** (do not use for trends). Ordering observed **newest→oldest** (`DATETIME 1797235584, …82, …80, …78` step −2 s) even though DisplayMode 0 help says oldest→newest — #73 must sort by `DATETIME` explicitly, never trust enumeration order. Row count 11 for NumSamples=10 (help's "+2 bracketing samples" holds approximately; do not assert exact count). Quality decode check (run-2 bad samples): `513 = 0x201` → ValueType=1 (Interpolated), ValueQuality=0 (Bad), LastValueQuality=2 (NotAvailable) — matches `Returned_Data` bit definitions.

Legacy `CTAPITrend` fields: 3 — `DATE` (`12/14/2026  `), `TIME` (`09:43:03 AM     `), and the **trend tag name itself** (`Tr_BatchTempC` → `  95.00000       ` STR; R8 read returns the numeric value, STR is the padded formatted value). `DATE`/`TIME`/`VALUE`/`QUALITY`/`DATETIME` names do **not** exist on the legacy form (status **348**). Legacy start time/date are **local wall-clock** strings: passing UTC `07:43:19` returned pre-start zero rows (`0.00000` at `07:43:01…`), passing empty start returned the latest local samples. Legacy unknown tag → NULL status **347**; legacy pre-archive date (`1/1/2000`) → 5 zero-valued rows (no error).

Sample-to-simulator proof (run 1, sine `88+10·sin(2πt/12)`, SAMPLEPER 2 s, legacy empty-start form):

```
TRNROW idx=3 TIME=09:43:09 AM TAGVAL=  89.79082
TRNROW idx=4 TIME=09:43:11 AM TAGVAL=  96.22163
TRNROW idx=5 TIME=09:43:13 AM TAGVAL=  95.62486
TRNROW idx=6 TIME=09:43:15 AM TAGVAL=  78.58546
TRNROW idx=7 TIME=09:43:17 AM TAGVAL=  78.96075
TRNROW idx=8 TIME=09:43:19 AM TAGVAL=  89.78954
TRNROW idx=9 TIME=09:43:21 AM TAGVAL=  96.22366
```

`ctCicode("TrnGetTable(0)")` → `ret=0`, `gle=268435712 (CitectStatus=256)` — array Cicode is not a fallback, as help states.

**Locked #73 mapping:** primary = `TRNQUERY,<endUnixUTC>,<endMs>,<periodSec>,<numSamples>,<TrendTag>,<DisplayMode=0>,<DataMode=1>` (8 args, no quotes, filter `NULL`), reading `DATETIME`/`MSECONDS`/`VALUE` (prefer STR for `VALUE`, or R8 typed)/`QUALITY` (STR→uint) via field discovery; compute the window client-side (`numSamples = ceil(duration/period)+2`, then clip `[start,end]` after sorting ascending). Fallback = legacy `CTAPITrend("<local HH:mm:ss>", "<local M/d/yyyy>", <period>, <len>, 1, "<TrendTag>")` reading `DATE`/`TIME`/`<TrendTag>`. Skip/filter `QUALITY` ValueType=0 (`None`) rows; surface ValueQuality. Unknown trend via TRNQUERY-8arg was not separately re-probed after the form lock (10-arg unknown-tag gave 274 parse failure; legacy unknown gives 347) — #73 should map both 274/347-from-trend-search to its frozen not-found/validation shapes with raw codes in details (ADR-0016 mapping style).

### Locked contracts for Ticket #73 (summary)

- **`runtime_list_alarms`**: `ctFindFirst(h,"Alarm",filter)` + `ctFindNext`/`ctGetProperty(DBTYPE_STR)`; fields via `object.fields.*` discovery (40-field Alarm row listed above). Counts derived client-side: `active` = STATE not in {`OFF`}; `unacknowledged`/`disabled` from `STATENUMERIC` (baselines: digital ON unack `161`, acked `209`; disable mask `0x200`) — never from `STATE` text (`UNACK`/`ACK` filters match nothing). Filters: server-side `TAG=`/`NAME=`/`CLUSTER=`/`CATEGORY=<n>`/`STATE=<exact word>` grammar above; invalid filter → status **413**, empty → **347**. `ctFindNumRecords` works on table searches (`3` above) but not trend searches.
- **`runtime_alarm_action`**: `ctCicode` Tag forms only (table in Probe 2); parse result string (`"0"` success, `274`/`403` vendor errors, unknown tag silently `"0"` — document); readback via `TAG=` re-query comparing `STATENUMERIC` (+ `AlarmSummary.ACKTIME` for ack proof). No login needed; summary records `USERNAME=System`. `ack_category`/`ack_all`: enumerate-then-per-tag-AckTag (AN/list forms return 274 standalone).
- **`runtime_query_trends`**: 8-arg `TRNQUERY` primary / legacy `CTAPITrend` fallback (table in Probe 3); timestamps UTC epoch+ms (TRNQUERY) vs local `DATE`/`TIME` strings (legacy); sort ascending client-side; statistics over good-quality samples only.
- Error vocabulary stays ADR-0016's: Citect statuses `347` (empty/end), `348` (no such property), `274` (invalid search — wrong TRNQUERY arity), `413` (invalid filter), `256` (unsupported/trend numRecords), `8195` (wrong DBTYPE width) ride in details; success-path `gle` (e.g. stale `87`/`256`) must be ignored when the vendor call returns TRUE/0-result.

### Remaining unknowns (non-blocking for #73)

- Exact `STATENUMERIC` bit decomposition beyond the `0x200` disable mask and the observed `161↔209` ack pair; category-ack via a single Cicode call; `ALMQUERY` archive syntax (help-only, unprobed — not needed by #73's live-alarm scope); TRNQUERY `DisplayMode` condense/stretch variants and `InstantTrend` (the 10-arg tail appears rejected on this build — retest if the vendor patches it).

