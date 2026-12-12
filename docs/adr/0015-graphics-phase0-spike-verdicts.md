# Graphics Phase-0 COM Spike Verdicts (Ticket #24)

Phase-0 spike for the V2 Graphics subsystem (ADR 0014): full-resolution capture reliability, page-lifecycle COM members, rich property read-back, and Super Genie placement — proven live on this Citect SCADA 2018 R2 install (`D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2`, `CtDraw32.TLB` TypeLib `{58792D66-0C1E-4E72-9F6F-BEEEC483B9EF}` v6.2) in a disposable Studio-first temp-ini session (G4 fixture: temp user root, production `PROJECT.CIT` stamp, `CitectIDE.exe -i"<temp ini>"` with Win32_Process command-line verification, CtDraw32 child `/I"<temp ini>" /e`, bind-only poll verifying `ProjectSelected == 'LIVE17PROJ'`). Zero foreign `CitectIDE`/`CtDraw32`/`CtCmp32` at start; only ini-verified self-launched PIDs were closed (graceful first); real `MASTER.DBF` SHA-256 identical before/after (`E21D694FDC9AAA6B6799B426B87F97FF31AC245822C8B090D96814BD8B048429`); `HKCU` untouched. Static evidence: TLB member dump (`LoadTypeLibEx`/`ITypeInfo::GetFuncDesc`+`GetNames` on the x64 proxy layout: `cParams`@36, invkind@28, `ELEMDESC` stride 32 with `vt`@+8, `VT_PTR`(26) to nested `TYPEDESC` for by-ref outs) cross-checked against the Extensibility help (`Bin\Help\Citect SCADA\Content`). All harness code was throwaway and is removed (offline suite after removal: 570 passed, 2 LiveCitect skipped — baseline intact).

## Lane A — Full-resolution capture: viable with restore-first + fallback

`PrintWindow` against the Builder main window (`class=ctDraw`, title `Citect Graphics Builder - [Live17Proj - Spike24Main]`, PID-verified) in a live session with `Spike24Main` open:

| State | Client size | `PW_CLIENTONLY`(1) | `PW_RENDERFULLCONTENT`(2) | flags=0 |
|---|---|---|---|---|
| Session start (embedded) | **0×0, iconic=True** (windowRect `-25600,-25600--25441,-25573`) | no bitmap | no bitmap | no bitmap |
| Minimized (`SW_MINIMIZE`) | 0×0, iconic=True | no bitmap (0×0) | no bitmap (0×0) | — |
| Restored (`SW_RESTORE`) | 1137×540, iconic=False | PNG 9845 B, 232 unique colours | PNG 18378 B, 368 unique colours | PNG 16758 B, 617 unique colours |

- **The embedded Builder window starts minimized** (reproduced in two independent sessions): initial `IsIconic=True`, client 0×0. A capture lane that does not restore first captures nothing.
- Restored captures are **pixel-deterministic** (repeat capture 100% identical for both flags). Content is the **whole client area** (Builder chrome at top/left + page canvas centre/bottom, canvas background sampled `(96,149,202)`), **not** a cropped canvas. Thumbnail lane in the same session: `com_thumbnail` 200×110, 88054 B — restored full capture is ~1137×540 (~5.7× wider).
- Flag behaviour: `PW_RENDERFULLCONTENT` renders chrome most faithfully (top strip white/dark toolbar glyphs); `PW_CLIENTONLY` renders the same canvas but the top strip as flat `(237,237,237)` (toolbar glyphs missing); flags=0 partially paints (617 uniques incl. gradient noise) — **do not use flags=0**. Centre/canvas pixels are identical across flags (≈81–92% whole-image identity, differences concentrated in chrome strips).
- Failure modes (all observed): iconic/minimized → client rect collapses to 0×0 (no bitmap, `PrintWindow` never called with a usable DC); headless/no window → no `ctDraw` top-level window for the Builder PID; small/scrolled user window → capture is window-sized, not page-sized (readability bounded by the live window).

**Verdict for #25 (`preview mode:"full"`)**: implement as *restore-first PrintWindow lane*: find the `ctDraw` main window of the bound Builder PID; if iconic, `ShowWindow(SW_RESTORE)` and re-check `!IsIconic` + positive client rect; capture with `PW_RENDERFULLCONTENT` (fallback `PW_CLIENTONLY`); on any failure (iconic persists, 0-size, no window, blank single-colour decode) fall back to the V1 thumbnail lane with `capture_source` naming the lane actually used. No cropped-to-canvas promise (whole-client only, per spec Out of Scope).

## Lane B — Page lifecycle: PageDelete ruled out live; copy/overwrite proven COM lanes

TLB + help members (IG1 = `IGraphicsBuilder {A51AE4EE-…}`, IG2 = `IGraphicsBuilder2 {6E6B1CF1-…}`; invkind 1 = method):

| Member | Signature (TLB param names) | Help |
|---|---|---|
| `PageDelete` memid `0x6002000E` (IG1+IG2) | `(bstrProject BSTR, bstrFile BSTR, bDeleteAssociatedRecords BOOL)` | "Deletes the specified page" |
| `PageDeleteEx` memid `0x6002000F` | `(BSTR, BSTR, BSTR, I2 PageType 0/1/2)` | deletes a *library* Symbol/Genie/Super Genie — not a page |
| `PageNew` memid `0x60020002` | `(BSTR, BSTR, BSTR, I2, BOOL, BOOL)` | create page (+ `PageSaveAs` persists) |
| `PageSaveAs` memid `0x6002000B` | `(BSTR project, BSTR page)` | "Saves the page with a new name" |
| `PageSaveAsEx` memid `0x6002000C` | `(BSTR, BSTR library, BSTR element)` | library-element save (not page copy) |

**No copy/clone member exists**: the TLB name segment (888 tokens dumped) contains no `PageCopy`/`PageClone`/`PageDuplicate` member and the help set has none (`ClipboardCopy` copies objects, not pages).

Live results on disposable pages (folder + `PAGES.DBF` + `.ndx` snapshots before/after every op):

- **`PageDelete` always fails**: `0x80020009` (`DISP_E_EXCEPTION`, no EXCEPINFO text, no modal, zero file/row diff) in 7 attempts — flag `true` and `false`, nonexistent page, `.ctg`-suffixed name, upper-case project (`LIVE17PROJ`), non-active page, active page, and after `PageClose`. The member exists but is dead in the embedded Builder.
- **Copy lane proven**: `PageOpen(src)` + `PageSaveAs(project, dst)` succeeds; diff = `ADDED Spike24CopyDst.ctg` (90138 B), `ADDED Spike24CopyDst.ctF` (10262 B), `pages.DBF` +2445 B (exactly one 2445-byte record), `pgdynobj.NDX` changed (+1536 B); destination inspects with the source's objects/ANs preserved (AN4 Text in both). No `.rdb` change.
- **Overwrite lane proven**: `PageNew(template…)` + `PageSaveAs(existing name)` silently replaces (no prompt/modal, no button); `.ctg`/`.ctF` rewritten (90153→89942 / 10272→10101 B), `pages.DBF` size unchanged (47226 B, row rewritten in place, still exactly one live row for the name), original marker object gone (0 objects on the fresh template page).

**Page-owned file set** (observed diffs, correcting the ADR 0014 parenthetical): a page owns **`<page>.ctg` + `<page>.ctF` + its `PAGES.DBF` row** (real projects pair `.ctg`/`.ctF` 1:1 — qq 55/55, Example 71/71). `.ctF` is page-owned, not shared. `*.rdb` (per-table runtime mirrors) and all other `pg*.NDX` were untouched by copy/overwrite; `pgdynobj.NDX` changed on copy (index freshness is a real obligation — see Consequences).

**Verdict for #26**: copy = COM-first `PageOpen`+`PageSaveAs`; overwrite = existing create lane (`PageNew`+`PageSaveAs`) behind the Snapshot Backup guard; **delete = coordinated fallback only** (Snapshot Backup of `.ctg`+`.ctF`+`PAGES.DBF`, remove the pair, logically delete the `PAGES.DBF` row via the Core DBF engine, and rebuild/drop the stale `pgdynobj` index through the pack/ReIndex path) because `PageDelete` is live-dead. Cross-Project copy/rename stays out of V2.

## Lane C — Rich inspection read-back: large surface proven; one member crashes Builder

Placed live (production mutate batch): AN4 `text`→`Text`, AN5 `number_display`→`Text`, AN6 `rectangle`→`SquareV3`, AN7 `ellipse`→`CircleV2`, AN8 `button`→`Button`, AN9 `line_pipe`→`Pipe`, AN10 `Smoke` (Example/BOILER)→`Genie`. Per AN: core read-set → raw sets (Phase-K members) → core re-read; then a separate text-family block. TLB invkinds and live outcomes:

- **Geometry/identity (method getters, invkind 1)**: `AttributeAN`, `AttributeClass`, `AttributeX`, `AttributeY`, `AttributeXEx`, `AttributeYEx`, `AttributeExtentX`, `AttributeExtentY` read correctly on **all** classes and track `PositionAt` moves (e.g. AN6 420,120/extent 581,201 → 321,234/482,315; size preserved). `AttributeXEx`/`YEx` return the same values as `X`/`Y` in these sessions. No resize setter exists (ADR 0008 stands).
- **Property-gets (invkind 2, paired with invkind-4 puts)**: `AttributeFillColour`, `AttributeLineColour`, `AttributeLineWidth`, `AttributeLineStyle`, `AttributeFillOnColourEx`, `AttributeFillOffColourEx`, `AttributeLineOnColourEx`, `AttributeLineOffColourEx`, `AttributeHiLightColour`, `AttributeShadowColour`, `PropertyVisibility`, `AlarmIndicatorGet{Enabled,Expr,FrameColor,BorderWidth,BorderPadding,BorderIsInside,FlagEnabled,FlagLocation,EquipHierarchy,Include}` — readable on all primitives; round-trip proven for fill (0→77), line (0→88), visibility (`''`→`Spike24VisExpr`), alarm (`False/''`→`True/Spike24AlarmExpr`). **GradientOn/OffColour readable only on SquareV3/CircleV2** (`ret=0`); Text/Button/Pipe/Genie fail `0x80020009`.
- **Text family (invkind 2/4)**: `AttributeText`, `AttributeTextColour`, `AttributeTextFont`, `AttributeTextFontSize`, `AttributeTextOn/OffColourEx` — correct round-trip **only on Text-class objects** (AN4 `Hello`→`Spike24Txt`, font `Arial`/11; AN5 `####.#`→`Spike24Txt`). **CRASH HAZARD: `AttributeText` property-get on SquareV3, CircleV2 and Button kills `CtDraw32.exe`** (first call `0x800706BE`, then `0x800706BA` RPC-unavailable; reproduced 1× in run 1 and 3× in run 2 with ini-verified restart recovery). On Pipe it returns uninitialized garbage (e.g. FontSize `17882`, non-ANSI font bytes) without crashing; on Genie `AttributeText`/`AttributeTextFont` fail `0x80010105` (server fault, process survives) while the colour/size members return values. **Hard rule for #27: text-family reads only when `AttributeClass == "Text"`; never opportunistically probe them on other classes.**
- **Colour coupling (new)**: on Text objects `AttributeFillColour` and `AttributeTextColour` share one palette slot (put Fill=77 → TextColour reads 77; put TextColour=99 → **both read 15**, clobbering the fill; put Fill=78 afterwards → 78). LineColour is independent (88 round-trips). Production `set_properties` applies `text_color` last (ADR 0008 order), so a combined fill+text set on a Text object loses the fill — #27/production must probe palette ranges and ordering, not assume independence.
- **Out-param methods (invkind 1, `ComOut` markers)**: `PropertiesDisplayValueGet(I2 out, BSTR×5 out)` works on Text only (type 3 + `Spike24DispExpr` round-trip; I32 out fails `0x80020005` proving I2); non-Text fails `0x80020009` (matches Phase P put mapping). `PropertiesButtonGet(I2,BSTR,BSTR,BSTR,BSTR outs)` works on Button only (`[0,"Start","","",""]`). **`PropertiesButtonGetEx` resolves by name to the IG2 6-param shape** (`memid 0x60030051`: 5 outs + `bCustomFillColour` **Bool** out — proven `[0,"Start","","","",False]`); the IG1 7-param shape (`memid 0x600200E9`, fill-colour I4 outs) fails `0x8002000E` and the Bool-as-I2 shape fails `0x80020005` — IG1 ButtonGetEx is unreachable through name-based `IDispatch`. `PropertiesInputTouchGet(I2 in action, BSTR out, BSTR out, I2 out)` works on primitives (expr round-trips; repeat-rate reads `0` after put of 1000 for Down) but **fails on Genie** even though `PropertiesInputTouchPut` succeeds there (asymmetric). `PropertiesAccessGeneralGet(BSTR,BSTR,BSTR,I2,I2,BSTR outs)` works on primitives, fails on Genie. `LibraryObjectName(BSTR in, BSTR out, BSTR out, I2 out)` works **only on Genie** (`[BOILER, Smoke, 1]`) — placed-genie identity read-back proven. `PropertiesSymbolSetGet`, `PropertiesInputKeyboardGet(idx0)`, `PropertiesCicodeObjectGet` failed `0x80020009` on every placed class (no such configuration placed; not proven readable). `PropertiesFillColourGet`/`PropertiesFillLevelGet` need **double outs** (`pdRangeMin/Max`) the production invoker cannot marshal — deferred pending an invoker extension.
- **Genie quirks**: `PropertyVisibility` propget fails `0x80020009` on Genie (primitives OK); `PositionAt(321,234)` on Smoke landed at (193,165) — hotspot-relative, not absolute as on primitives (Pipe landed 317,230, off by −4).

**Verdict for #27 (scope the rich-inspection cell to)**: geometry (`AN/Class/X/Y/ExtentX/Y/XEx/YEx`), palette + `*On/OffColourEx` fills/lines, `PropertyVisibility` + all `AlarmIndicatorGet*` (non-Genie for visibility), text family **Text-class gated**, `DisplayValue` **Text-gated**, `ButtonGet` + `ButtonGetEx`(IG2) **Button-gated**, `Touch` on primitives, `AccessGeneral` on primitives, `LibraryObjectName` for Genie identity. Explicitly out until separately proven: SymbolSet/Keyboard/CicodeObject reads, FillColour/FillLevel (double-out invoker work), gradient colours except Square/Circle, any text-family probe on non-Text classes.

## Lane D — Super Genie placement: ruled out for V2

Documented surface (TLB + help: `Super_Genies.html` — SG library objects are non-instantiated pages "only instantiated when attached to a Genie placed on a page"):

| Member | Shape | Live result |
|---|---|---|
| `LibraryFirstObject` Type=2 | `(BSTR,BSTR,I2,Str out)` + `LibraryNextObject` | Include/FACEPLAT type-2 enumerates `!sg1_itune, !sg1_iface, !sg2_iface, !sg2_itune, !sg1_xpitune`; Example/faceplate + Example/BOILER type-2 empty |
| `PageOpenEx` Type=2 | `(BSTR,BSTR,BSTR,I2)` | **Opens** `FACEPLAT.!sg1_xpitune@SUPER` (16 objects: Bitmap/Text/AnPoint/AdvancedAnimation/SquareV3/Number/Button); `PageSelectFirstAssociation` fails `0x80020009` (no associations on the template — the help's documented empty signal) |
| `LibraryObjectPlaceEx` SG name | codes 0=auto/1=Genie/2=Symbol are the only documented codes | **All fail** `0x80020009` for `!sg1_xpitune` at codes 0, 1, 2 |
| `PageNew(Include,FACEPLAT,!sg1_xpitune,…)` | documented `PageNew` shape | **Fails** `0x80020009` |
| `PageNewEx` | TLB is **1 param** `(nPageType I2)` (help example showing 4 args is stale/wrong) | `PageNewEx(2)` succeeds (`supergenie.Untitled8`); `PageSaveAsEx(project,lib,elem)` then authors a new SG template into a disposable `.ctm` — authoring/editing lane only |
| FACEPLAT Genie `PlaceEx` (code 1) | documented genie lane | `Face1`/`SG1_iFace_Abs_Btn`/`xpface1` place as Genie objects, but saved `.ctg` references them as plain `FACEPLAT.<name>.<ctm#…>` genies — **no `@SUPER` instantiation**, no page associations |

No documented lane places Super Genie content onto a Graphics Page through COM: direct SG placement fails at every documented code, SG-as-template `PageNew` fails, and placing the host Genies does not instantiate the SG (`.ctg` carries no `@SUPER` reference). Association members exist (`PageAddAssociation`/`PageSelectFirstAssociation`/`PageSelectNextAssociation`/`PageSelectAssociationByName`/`PageDeleteAssociation` + `PageAssociation{Name,Default,ValueOnError,Description}` IG2 properties, memids `0x6003002D–0x60030037`) but are unreachable for placement because no SG-based page can be produced to bind them; their put/get round-trip remains unproven.

**Verdict**: Super Genie placement is **ruled out for V2** (spec story 18 condition not met — no speculative ticket is unblocked). `PageOpenEx` (template viewing) and `PageNewEx`+`PageSaveAsEx` (template authoring into `.ctm`) are proven lanes recorded here for a possible V3, but neither is page placement.

## Lane E (bonus) — `.ci` Errlog shape: E_TABLE confirmed, E_REC line assumption disproven

`write_cicode_file` under the resident Studio correctly refused with `studio_lockout`; the bad `.ci` was then written directly into the disposable project and `compile_project` ran in-session (no pack split needed — 7 fresh rows among 48 Errlog records). Verbatim rows for `spike24bad.ci` (syntax errors on lines 4, 5, 10, 11):

```
E_TYPE='ERROR' E_REC='0' E_PAGE='spike24bad' E_FIELD='' E_TABLE='<proj>\spike24bad.ci' E_ERROR='Operand expected (E2041)' E_CONTEXT='Line[4]: x = ((1 + {;} RETURN' E_TAG='Live17Proj'
E_TYPE='ERROR' E_REC='0' E_PAGE='spike24bad' E_FIELD='' E_TABLE='<proj>\spike24bad.ci' E_ERROR='Close bracket expected (E2011)' E_CONTEXT='Line[5]: = ((1 + ; {RETURN} x; END' E_TAG='Live17Proj'
E_TYPE='ERROR' E_REC='0' E_PAGE='spike24bad' E_FIELD='' E_TABLE='<proj>\spike24bad.ci' E_ERROR='Close bracket expected (E2011)' E_CONTEXT='Line[5]: RETURN {x}; END INT' E_TAG='Live17Proj'
E_TYPE='ERROR' E_REC='0' E_PAGE='spike24bad' E_FIELD='' E_TABLE='<proj>\spike24bad.ci' E_ERROR='Operand expected (E2041)' E_CONTEXT='Line[10]: Spike24MissingFn( {END}' E_TAG='Live17Proj'
E_TYPE='ERROR' E_REC='0' E_PAGE='spike24bad' E_FIELD='' E_TABLE='<proj>\spike24bad.ci' E_ERROR='Close bracket expected (E2011)' E_CONTEXT='Line[11]: Spike24MissingFn( END {}' E_TAG='Live17Proj'
E_TYPE='ERROR' E_REC='0' E_PAGE='spike24bad' E_FIELD='' E_TABLE='<proj>\spike24bad.ci' E_ERROR='END expected (E2034)' E_CONTEXT='Line[11]: Spike24MissingFn( END {}' E_TAG='Live17Proj'
E_TYPE='FATAL' E_REC='0' E_PAGE='spike24bad' E_FIELD='' E_TABLE='' E_ERROR='Cannot compile all functions (F4028)' E_CONTEXT='' E_TAG='Live17Proj'
```

Actual shape is the #23 shape-(a) variant with corrections: **`E_TABLE` = full `.ci` path** (production preference for a `.ci` in `E_TABLE` is correct), **`E_PAGE` = file stem without extension** (`spike24bad`, so `EndsWithCi(E_PAGE)` is false and context handling is unaffected), **`E_REC` = `'0'` always — the line number is NOT in `E_REC`**, it is inside **`E_CONTEXT` as `Line[<n>]: …`**. The production `ErrlogDbfReader` (#23) therefore surfaces `record='0'` for `.ci` diagnostics today. Required fix (separate hardening change, not shipped by this spike): when a `.ci` file is evidenced, parse `Line[(\d+)]` from `E_CONTEXT` as the record/line and ignore `E_REC='0'`; keep the `E_TABLE` preference and the stem fallback for the FATAL row whose `E_TABLE` is empty.

## Consequences

- **#25 (full-res preview)**: restore-first `PW_RENDERFULLCONTENT` lane with iconic/0-size/blank fallback to the thumbnail lane and `capture_source` honesty (ADR 0014 amended by Lane A evidence: whole-client capture, embedded window starts minimized).
- **#26 (page lifecycle)**: copy via `PageOpen`+`PageSaveAs`, overwrite via `PageNew`+`PageSaveAs` under backup guard, delete via coordinated `.ctg`+`.ctF`+`PAGES.DBF` fallback (PageDelete is live-dead) with `pgdynobj.NDX` freshness handled through the pack/ReIndex path; `.rdb` never touched; `.ctF` is page-owned (spec/ADR 0014 wording corrected here).
- **#27 (rich inspection)**: scope to the Lane C proven matrix with class gating; the text-family Builder-crash hazard and the Fill/Text colour coupling must be encoded as gates/tests, and the production `set_properties` ordering (text_color last) re-examined against the coupling evidence.
- **Super Genie placement**: documented out for V2 with evidence above; no placement ticket is unblocked. Template open/author lanes (`PageOpenEx`/`PageNewEx`/`PageSaveAsEx`) are recorded as V3 candidates only.
- **Errlog `.ci` mapping**: #23's filename preference is confirmed; its line mapping (`E_REC`) is disproven — follow-up fix parses `Line[N]` from `E_CONTEXT` (Lane E verbatim rows are the fixture).
- Builder-crash hazard (Lane C) also implies rich inspection must treat `0x800706BE`/`0x800706BA` mid-enumeration as a session-loss event (epoch invalidation + re-verify), never as an empty result.
