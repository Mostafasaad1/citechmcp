# Graphics Animation COM Surface, Symbol Sets, and TrueColor Support

CitechMCP V3.1 extends ADR-0008's atomic `mutate_graphics_page` and `inspect_graphics_page` surface to author and inspect **Symbol Sets**, dynamic **Animations**, interactive **Slider** / multi-action **Touch** controls, and **Access** metadata—without adding new write tools (keeping the total MCP tool count at **55**):

1. **Atomic Batch Extension (`mutate_graphics_page`)**: Add one new operation kind **`place_symbol_set`** (placing a **Symbol Set** at `(x, y)` and binding its mode, expressions, and state **Symbols** in one step) plus structured animation blocks inside `set_properties`: `symbol_set`, `fill_color_animation`, `fill_level`, `display_states`, `movement`, `scaling`, `rotation`, `slider`, `access`, and `touch`. Every batch continues to run under a single `.ctg` **Snapshot Backup** with full atomic rollback on any failure.
2. **TrueColor (`#RRGGBB`) + Native Flashing + Legacy Palette Compatibility**: All new animation colour fields and existing static `fill_color`/`line_color`/`text_color` properties accept `#RRGGBB` TrueColor hex strings (mapped to `IGraphicsBuilder2` `*OnColourEx`/`*OffColourEx` and `Properties*PutEx` members, with optional `flash_color`/`off_color` for native Citect flashing) alongside legacy `0..255` palette integers, preserving 100% V1–V3 backwards compatibility.
3. **Offline Pre-Validation & Fail-Fast Guards**:
   - Every `{library_name, symbol_name}` referenced by `place_symbol_set` or `set_properties.symbol_set` is pre-validated offline against V3's cached `CitectLibraryDirectoryReader` catalog before touching Graphics Builder, failing fast with `validation_failed` and closest suggestions on typos or missing **Includes**.
   - Incompatible object-type / animation combinations (for example, `fill_level` on `Text` or `symbol_set` on `Button`) fail fast with `validation_failed` against a Spike-verified compatibility matrix, triggering full batch rollback.
   - All new animation expression fields pass through ADR-0004's `PlainTokenReference` check, emitting non-blocking `warnings[]` for unresolved **Variable Tag** / **Equipment** tokens without blocking valid Cicode expressions or literals.
   - Passing both legacy `touch_cicode` and structured `touch` in the same `set_properties` operation fails fast with `validation_failed`; legacy `touch_cicode` remains 100% backwards-compatible as shorthand for `touch.down`.
4. **Explicit `null` Clear Semantics**: Inside `set_properties`, omitting an animation key preserves any existing binding on the object, whereas passing explicit `null` clears/disables that animation via the Spike-verified COM clear sequence.
5. **Gated Inspection Round-Trip (`inspect_graphics_page`)**: Extend `inspect_graphics_page` additively to read back active **Symbol Set**, **Animation**, **Access**, and multi-action **Touch** properties via `Properties*Get(Ex)` COM getters, gated so un-animated objects stay compact and V1–V3 callers remain unaffected.

## Static TLB Evidence (`CtDraw32.TLB`, 2026-12-13)

Read statically from `D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CtDraw32.TLB` (`LoadTypeLibEx` / `ITypeInfo::GetFuncDesc`; `inv=1` method, `inv=2` property-get, `inv=4` property-put; `PTR` denotes COM `[out]` reference parameters):

| Capability | Member(s) | Kind | Signature (TLB param VTs in declared order) |
|---|---|---|---|
| Place **Symbol Set** | `DrawSymbolSet` | method (`1`) | `(I2 nXPos, I2 nYPos)` |
| **Symbol Set** mode & expressions | `PropertiesSymbolSetPut` / `Get` | method (`1`) | Put: `(I2 nType, BSTR bstrExpression1..5)`; Get: `(PTR pnType, PTR pbstrExpression1..5)` |
| **Symbol Set** state frames | `PropertiesSymbolSetSymbolPut` / `Get` / `GetEx` | method (`1`) | Put: `(I2 nIndex, BSTR bstrLibrary, BSTR bstrElement)`; GetEx (`IGraphicsBuilder2`): `(I2 nIndex, PTR pbstrProject, PTR pbstrLibrary, PTR pbstrElement)` |
| Dynamic fill colour mode & range | `PropertiesFillColourPut` / `Get` | method (`1`) | Put: `(I2 nType, BSTR bstrExpression1..5, BOOL bRangeOn, R8 dRangeMin, R8 dRangeMax)` |
| Dynamic fill colour states (palette / TrueColor + flash) | `PropertiesFillColourColourPut` / `Get`; `PropertiesFillColourColourPutEx` / `GetEx` (`IGraphicsBuilder2`) | method (`1`) | Put: `(I2 nIndex, I2 nColour, I2 nLimit, I2 nOperator)`; PutEx: `(I2 nIndex, I4 OnColour, I4 OfColour, I2 nLimit, I2 nOperator)` |
| Dynamic fill level / bar graph (palette / TrueColor) | `PropertiesFillLevelPut` / `Get`; `PropertiesFillLevelPutEx` / `GetEx` (`IGraphicsBuilder2`) | method (`1`) | Put: `(BSTR bstrExpression, BOOL bRange, R8 dRangeMin, R8 dRangeMax, I2 nOffsetMin, I2 nOffsetMax, I2 nFillDirection, I2 nBackgroundColour)`; PutEx replaces last param with `(I4 BackOnColour, I4 BackOffColour)` |
| Dynamic display value states | `PropertiesDisplayValuePut` / `Get`; `PropertiesDisplayValueTextPut` / `Get` | method (`1`) | Put: `(I2 nType, BSTR bstrExpression1..5)`; TextPut: `(I2 nIndex, BSTR bstrText)` |
| Movement, scaling, rotation, interactive **Slider** | `PropertiesTransformationPut` / `Get`; `PropertiesTransCentreOffsetExpressPut` / `Get` | method (`1`) | Put: `(I2 nAction, BSTR bstrExpression, BOOL bRangeOrUpdate, R8 dRangeMin, R8 dRangeMax, I2 nOffsetMin, I2 nOffsetMax, BOOL bCustom, I2 nCentreOffsetRight, I2 nCentreOffsetDown)`; CentreOffsetExpressPut: `(I2 movementRotationalExpress, I2 scalingHorizontalExpress, I2 scalingVerticalExpress, I2 sliderRotationalExpress)` |
| Multi-action **Touch** (Down / Up / Repeat) | `PropertiesInputTouchPut` / `Get` | method (`1`) | Put: `(I2 nAction, BSTR bstrExpression, BSTR bstrLogging, I2 nRepeatRate)` |
| Object **Access** (name, tooltip, area, privilege, disable) | `PropertiesAccessGeneralPut` / `Get`; `PropertiesAccessGeneralPutEx` / `GetEx` (`IGraphicsBuilder2`); `PropertiesAccessDisablePut` / `Get` | method (`1`) | GeneralPutEx: `(BSTR bstrName, BSTR bstrDescription, BSTR bstrTooltip, BSTR bstrArea, BSTR bstrPrivilege, BSTR bstrLogDevice)`; DisablePut: `(BSTR bstrExpression, BOOL bInsufficient, I2 nDisableStyle)` |
| Static TrueColor & flashing (`IGraphicsBuilder2`) | `AttributeFillOnColourEx`/`OffColourEx`, `AttributeLineOnColourEx`/`OffColourEx`, `AttributeTextOnColourEx`/`OffColourEx` | property-put (`4`) / property-get (`2`) | Put: `(I4 p0)`; Get: `() -> I4` |

## Considered Options

- **Add dedicated top-level tools per animation type (`add_symbol_set`, `set_fill_level`, `set_fill_color_animation`, `set_slider`, etc.)**: Rejected because it would bloat the MCP tool registry by 8–10 overlapping tools, break single-batch atomicity across placement + animation setup on a **Graphics Page**, and force multiple `.ctg` **Snapshot Backups** and `PageSave` cycles for one logical edit.
- **Keep palette-only `0..255` integer colours**: Rejected because Citect 2018 R2 and Situational Awareness rely on TrueColor `#RRGGBB` and native On/Off flashing (`*Ex` members), and memorizing legacy palette indices is error-prone for agents and engineers.
- **Skip a Phase-0 COM Spike and guess enum codes / byte order from help snippets**: Rejected because `CtDraw32.TLB` exposes raw integer enums (`nType`, `nAction`, `nFillDirection`, `nOperator`, `nDisableStyle`), `I4` colour packing (Windows `COLORREF` BGR vs. RGB), 0- vs. 1-based state indices, and undocumented COM clear semantics; guessing risks silent page corruption or wrong runtime behaviour.

## Consequences

- Agents can build genuinely live, operator-grade animated HMI screens—switching real industrial **Symbols** in **Symbol Sets**, filling tank bars proportionally, changing/flashing colours on thresholds, updating multi-state status labels, moving/rotating/scaling elements, and binding interactive **Sliders**, multi-action **Touch**, and **Access** rules—while keeping the tool count at **55**.
- `inspect_graphics_page` becomes a true round-trip truth source for animated objects as well as static geometry and text.
- **Mandatory Phase-0 Animation COM Spike**: Before writing production bridge code, a live Phase-0 spike on Citect SCADA 2018 R2 must verify and lock in an addendum to this ADR:
  1. Exact integer enum tables for `PropertiesSymbolSetPut.nType`, `PropertiesFillColourPut.nType`, `PropertiesFillColourColourPutEx.nOperator`, `PropertiesFillLevelPutEx.nFillDirection`, `PropertiesTransformationPut.nAction`, `PropertiesInputTouchPut.nAction`, and `PropertiesAccessDisablePut.nDisableStyle`.
  2. Exact `I4` TrueColor byte order (RGB vs. Win32 `COLORREF` BGR) and non-flashing vs. flashing `OnColour`/`OffColour` conventions for `Attribute*OnColourEx`/`OffColourEx`, `PropertiesFillColourColourPutEx`, and `PropertiesFillLevelPutEx`.
  3. 0-based vs. 1-based `nIndex` conventions for `PropertiesSymbolSetSymbolPut`/`GetEx`, `PropertiesFillColourColourPutEx`/`GetEx`, and `PropertiesDisplayValueTextPut`/`Get`, plus maximum supported frame/state counts.
  4. `DrawSymbolSet` selection / `AttributeAN` / `AttributeClass` / `PageSelectObject` behaviour and the exact object-type compatibility matrix across `SymbolSet`, `Symbol`, `Genie`, `Square`, `Circle`, `Line`, `Pipe`, `Text`, `Number`, and `Button`.
  5. Exact COM clear semantics (clearing each animation without corrupting unrelated properties) and `Put` → `PageSave` → `PageOpen` → `Get` round-trip fidelity (including `[out]` `VARIANT` marshalling via manual `IDispatch`).

## Phase-0 Spike Addendum (2026-12-13)

Live-verified on this Citect SCADA 2018 R2 install by three throwaway x86 (`net48`, manual-`IDispatch`) probes against `GraphicsBuilder.Application` in an isolated temp workspace (`%TEMP%\v31-spike\`: temp `citect.ini` + pruned temp registry + cloned project, launched as raw `CtDraw32.exe /I"<temp ini>" /e`, `OptionDisplayPropertiesOnNew=false` set immediately after bind, `Quit()` clean). Real `MASTER.DBF`/`citect.ini` SHA-256 and the unrelated `127.0.0.1:1504` simulator process were verified byte-identical/untouched; zero `CtDraw32`/`CitectIDE`/`Citect32` processes remained. Help (`Bin\Help\Citect SCADA\Content`) was cross-checked for every member above; where help and live behaviour differ, **live wins** and the difference is flagged. Unless noted, server rejections surface as `DISP_E_EXCEPTION 0x80020009` (`argErr=0`, empty `EXCEPINFO` description) and successful method `Invoke`s return `VT_EMPTY` (help "0 if successful" is VBA-level only).

### 1. Locked enum tables (help + live `Put`→`Get` round-trip)

| Member parameter | Locked codes | Live invalid behaviour |
|---|---|---|
| `PropertiesSymbolSetPut.nType` | `0`=on_off (A=ON-when), `1`=multistate (A..E = Conditions A..E), `2`=array (A=array expr), `3`=animated (A=animate-when) | `4` → FAIL `0x80020009`, prior state unchanged. Get-retention quirk: types 0,1,3 retain B..E verbatim; type 2 retains only A (B..E read back `""`). |
| `PropertiesFillColourPut.nType` | `0`=on_off, `1`=multistate, `2`=array, `3`=threshold, `4`=gradient | `5` → FAIL, unchanged. Retention quirk: B..E retained **only** for multistate (1); types 0,2,3,4 read back B..E=`""`. Range flag: types 0–2 always read back `true` with min/max `0` (a `false` Put is ignored); types 3/4 honour the flag — `false` discards supplied min/max (read `0`), `true` stores the `R8` pair verbatim. |
| `PropertiesFillColourColourPutEx.nOperator` | `0`=`<`, `1`=`>`, `2`=`<=`, `3`=`>=` (threshold sweep at limit 42 stored/returned each verbatim) | `≥4`: Put returns OK but GetEx operator reads back `0` (clamped). Limit/operator are stored **only in threshold mode**; in on_off/multistate modes GetEx reads limit `0`, operator `0` regardless of Put values. |
| `PropertiesFillLevelPutEx.nFillDirection` | `0`=up, `1`=down, `2`=left, `3`=right | **Not validated by COM**: `-1`, `4`, `99` are stored and read back verbatim. Production must validate `0..3` offline. |
| `PropertiesTransformationPut.nAction` | `0`=MovementHorizontal, `1`=MovementVertical, `2`=MovementRotational, `3`=ScalingHorizontal, `4`=ScalingVertical, `5`=SliderHorizontal, `6`=SliderVertical, `7`=SliderRotational | `8` → FAIL on both Put and Get. Per-action storage quirks (all live): a0/a1 centre offsets forced `0,0`; a2 both centres stored; a3 centreRight stored, centreDown forced `0`; a4 centreRight `0`, centreDown stored; a5/a6 rangeMin/Max forced `0,0` (rangeFlag still reads `true`) with offsets stored; a7 rangeMin/Max forced `0,0`, centres stored. `bCustom=false` still stores centre values (reads back non-zero) — flag gates runtime use, not storage. Fresh defaults: expr `""`, offsets `0`; rangeFlag `false` except a7 `true`; custom `true` for a0,a1,a5,a6, `false` for a2,a3,a4,a7. |
| `PropertiesInputTouchPut.nAction` | `0`=Up, `1`=Down, `2`=Repeat (help; consistent with ADR-0008's Down=`1`) | `3` → FAIL Put+Get. **`nRepeatRate` does not round-trip**: any `I2` Put is accepted (`-5`,`0`,250,32000,32001) but Get always returns `0` for every action. Production keeps passing help-range rates (ADR-0008: 1000 for Down) and must never expect read-back. |
| `PropertiesAccessDisablePut.nDisableStyle` | `0`=Embossed, `1`=Grayed, `2`=Hidden | `3` → FAIL, prior style retained. |
| `PropertiesDisplayValuePut.nType` | `0`=on_off, `1`=multistate, `2`=array, `3`=numeric, `4`=string | `5` → FAIL, unchanged. All types retain ExprA..E in Get (even numeric/string). Fresh defaults: `DrawNumber` objects type `3`; `DrawText` objects type `0` (and their `TextGet(0)` returns the object text). |
| `PropertiesAccessGeneral*` shapes | Non-Ex (help shape): `(BSTR name, BSTR description, BSTR tooltip, I2 area, I2 privilege, BSTR logDevice)`; Ex (ADR-0020 TLB shape): same but area/privilege are `BSTR`. Both share storage and cross-convert (`"6"`↔`6`). | Use the TLB shapes exactly per variant; do not unify argument types. `PropertiesAccessGeneralPutEx`/`GetEx` have **no help pages** — TLB shape above is the live-proven one. |

### 2. TrueColor `I4` byte order, flashing, legacy palette

- **Packing is direct RGB: `I4 = 0x00RRGGBB`** (the `#RRGGBB` integer verbatim; **not** Win32 `COLORREF`). Decisive thumbnail proof (filled square, 551 px each): raw `0x0000FF` rendered `RGB(0,0,255)`; raw `0x00123456` rendered `RGB(0x12,0x34,0x56)`; byte-swapped counts were `0`.
- Fresh-object static defaults are all `0`: `AttributeFill/Line/TextOnColourEx` and `OffColourEx` read `0`, legacy `AttributeFillColour` reads `0`. Fresh shapes are also **unfilled** (`AttributeSetFill` reads `0`) — `*OnColourEx` puts do not render until the object is filled.
- Flashing representation: **`OffColour == OnColour` means non-flashing** (proven defaults and after flash-clear, including after save→reopen round-trip); `Off != On` is native flashing and round-trips verbatim on all six `Attribute*Ex` properties and on `PropertiesFillColourColourPutEx`/`PropertiesFillLevelPutEx` colour pairs. There is no `-1` flash sentinel.
- Legacy palette ↔ Ex conversion is Citect-internal and stored in one place: legacy Put of palette `200` → `On=Off=0xFF8000` (renders `RGB(255,128,0)`); Ex Put → legacy Get returns the exact palette index when the colour matches one (raw `0x0000FF` → palette `9`), otherwise **`-1`**. The same `-1` convention applies to `PropertiesFillColourColourGet` after Ex puts and to legacy `PropertiesFillLevelGet` background after `PutEx`. `inspect_graphics_page` must surface legacy `-1` as "TrueColor, no palette equivalent", never as a colour.
- Unassigned animation colour slots read `0xFF000000` (`-16777216`) — e.g. fresh `PropertiesFillLevelGetEx` background `On=Off=-16777216` with legacy background `-1`. That is the empty-slot default, not a colour.

### 3. Indexing (0-based throughout) and limits

| Surface | Index base & live-proven limits |
|---|---|
| `PropertiesSymbolSetSymbolPut/Get/GetEx` | 0-based. on_off `0..1`, multistate `0..31`, array `0..255`, animated `0..255`. **Out-of-range index or non-existent `{library, element}` Put returns OK but leaves the slot unassigned** (Get → FAIL), and an invalid-element Put **clears a previously valid slot**. Production must pre-validate offline and verify with Get after Put; Put success is not proof. `GetEx` shape proven: `(I2 index in, BSTR project out, BSTR library out, BSTR element out)`; returned project is the library-owning project (e.g. `tab_base` → `Tab_Style_Include`). Real elements proven in `tab_base` this spike: `page_footer`, `page_header`, `alarm_banner`, `cicode_large`, `quick_launch_pad`. Fresh (or cleared) frames: Get FAILS — treat as "no frame", not an error. |
| `PropertiesFillColourColourPutEx/GetEx` (+ legacy) | 0-based. on_off: `0`=OFF, `1`=ON only (`2` Put FAILS — stricter than SymbolSet); multistate `0..31` (`32` FAILS); array `0..255` (`256` FAILS); gradient `0..1` (`2` FAILS); threshold `0..64` proven OK, `≥100` FAILS (help's `0..255` is **wrong** live; `65..99` unprobed). Negative index FAILS. |
| `PropertiesDisplayValueTextPut/Get` | 0-based. multistate `0..31` (`32` FAILS); on_off indices `0`,`1` work; numeric index `0` holds the format string (e.g. `####.#`), indices `≥1` FAIL under numeric. Text slots are **reset when the display type is switched** via `PropertiesDisplayValuePut` (multistate STOP/RUN slots read `""` after a numeric round-trip), except slot 0 which is shared (a numeric format put there reads back under on_off). `TextPut(idx,"")` clears that slot (Get returns `""`). |

### 4. `DrawSymbolSet`, exact classes, compatibility matrix

- `DrawSymbolSet(x, y)` places and immediately selects the object: `AttributeAN()` returns its AN and `AttributeClass()` returns **`"Set"`** (not `"SymbolSet"`). `PageSelectObject(an)` works before and after reopen; ANs are stable across save→close→open; `PageSelectFirstObject`/`PageSelectNextObject` enumerate in AN order and Next past the end FAILS `0x80020009`. ANs are not guaranteed dense (a failed placement consumed ANs).
- Exact `AttributeClass()` strings observed: `DrawRectangle`→`"SquareV3"`, `DrawEllipse`→`"CircleV2"`, `DrawLine`→`"Line"`, `DrawPipe*`→`"Pipe"`, `DrawText`→`"Text"`, `DrawNumber`→`"Text"` (identical string — Number vs Text must be distinguished by inspect's own subtype logic, not `AttributeClass`), `DrawButton`→`"Button"`, `LibraryObjectPlaceEx` symbol→`"Symbol"`, `DrawSymbolSet`→`"Set"`.
- **Compatibility matrix (COM Put acceptance; `OK` = Invoke succeeded):**

  | Class (exact string) | symbol_set | fill_color_animation | fill_level | display_states | movement | scaling | rotation | slider | touch | access |
  |---|---|---|---|---|---|---|---|---|---|---|
  | `Set` | OK | OK | OK | FAIL | OK | OK | OK | OK | OK | OK |
  | `Symbol` | FAIL | OK | OK | FAIL | OK | OK | OK | OK | OK | OK |
  | `SquareV3` | FAIL | OK | OK | FAIL | OK | OK | OK | OK | OK | OK |
  | `CircleV2` | FAIL | OK | OK | FAIL | OK | OK | OK | OK | OK | OK |
  | `Line` | FAIL | OK | OK | FAIL | OK | OK | OK | OK | OK | OK |
  | `Pipe` | FAIL | OK | OK | FAIL | OK | OK | OK | OK | OK | OK |
  | `Text` (DrawText) | FAIL | OK | OK | OK | OK | OK | OK | OK | OK | OK |
  | `Text` (DrawNumber) | FAIL | OK | OK | OK | OK | OK | OK | OK | OK | OK |
  | `Button` | FAIL | OK | OK | FAIL | OK | OK | OK | OK | OK | OK |
  | `Genie` | UNVERIFIED | UNVERIFIED | UNVERIFIED | UNVERIFIED | UNVERIFIED | UNVERIFIED | UNVERIFIED | UNVERIFIED | UNVERIFIED | UNVERIFIED |

  Only **two** categories are class-restricted at COM level: `symbol_set` (Set only) and `display_states` (Text-class only, which covers both DrawText and DrawNumber objects). COM accepts fill_level/transforms/touch/access/fill-colour on every probed class including `Line`/`Pipe`/`Button`/`Symbol` — production offline rejection beyond the two COM-verified restrictions is a product-semantics choice, not a COM necessity (Put-success also does not prove a sensible runtime effect on every class).
- **Genie row unverified (surprise):** no Genie instance could be placed in this spike — `LibraryObjectPlaceEx` type `1` FAILed `0x80020009` for all nine `tab_base` candidates (they are Symbols: `quick_launch_pad` placed as type `2` yields class `"Symbol"`) and for `Example`/`BOILER`/`Smoke` under both project parameters in the temp library-level+tables context, although V1–V3 live proof (ADR-0009) places Smoke in the fully-registered real Example context. Tickets must not assert Genie-specific COM rejections from this spike.

### 5. Clear semantics (verified immediate **and** after `PageSave`→`PageClose`→`PageOpen`→`Get`; unrelated properties unaffected)

There is no "none" enum for the typed animations — clearing is a Put with empty expression(s) (+ zeroed flags), and the empty-expression Get is the cleared state inspect should recognise:

| Category | Locked clear sequence | Read-back after clear (+reopen) |
|---|---|---|
| `symbol_set` | `PropertiesSymbolSetPut(0,"","","","","")` and `PropertiesSymbolSetSymbolPut(idx,"","")` per used frame | Type `0`, all exprs `""`; `SymbolGet(idx)` FAILS (unassigned) |
| `fill_color_animation` | `PropertiesFillColourPut(0,"","","","","",false,0,0)` | Type `0`, exprs `""`, rangeFlag reads `true` (quirk), min/max `0`. Colour states still readable immediately (stale) but FAIL after reopen — see §6 |
| `fill_level` | `PropertiesFillLevelPutEx("",false,0,0,0,0,0,0,0)` | Identical to fresh default: expr `""`, flag `false`, direction `0`, `On=Off=-16777216`, legacy bg `-1` |
| `display_states` | `PropertiesDisplayValueTextPut(idx,"")` per used slot, then `PropertiesDisplayValuePut(3or4,"","","","","")` | All-empty Put resets type to `0` **regardless of the requested type** (numeric-`3` and string-`4` both read back type `0`, exprs `""`). Slot 0 can retain a stale format string unless explicitly emptied — production clear must empty every used slot first |
| `movement`/`scaling`/`rotation`/`slider` (per action `0..7`) | `PropertiesTransformationPut(a,"",false,0,0,0,0,false,0,0)` | Expr `""`, offsets `0,0`, centres `0,0`. Flag read-back quirks persist (a7 rangeFlag `true`; custom `true` for a0,a1,a5,a6) — the empty expression is the disable signal |
| `touch` (per action) | `PropertiesInputTouchPut(a,"","",1000)` (rate `0` also accepted) | Expr `""`, log `""`, rate `0` for every action |
| `access` | `PropertiesAccessGeneralPut("","","",0,0,"")`; `PropertiesAccessDisablePut("",false,0)` | General all `""`/`0`; Disable expr `""`, insufficient `false`, style reads `0` (Embossed) — empty expr = disabled |
| Static flash | `Attribute*OffColourEx := Attribute*OnColourEx` | `Off == On` persists across reopen (non-flashing) |
| Centre offsets | `PropertiesTransCentreOffsetExpressPut(0,0,0,0)` | Zeroes centre offsets for actions 2,3,4,7 (expressions/custom flags retained) |

`PropertiesTransCentreOffsetExpressPut/Get` semantics are **not** a round-tripping authoring surface (surprise): Get never returns Put values. Defaults read `(4,1,1,4)`; a TransformationPut with custom centres on a2/a7 flips the rotational fields to `-1`; a3/a4 puts surface as `centreRight+1`/`centreDown+1` in fields 2/3. Accepted Put ranges observed: field 1 accepts `0,1,2,3,4,9`; fields 2–3 accept `0,1,2` only (`≥3` FAILS — hence help-example-style `(1,2,3,4)` FAILS); field 4 accepts `0..4` (`9` FAILS). Any successful CentreExpressPut also resets centres (above). **Production guidance: author centres only via `PropertiesTransformationPut` centre parameters; use CentreExpressPut `(0,0,0,0)` solely as the centre-reset; do not gate inspect on CentreOffsetExpressGet.**

### 6. Persistence surprise: fill-colour index 0 does not survive save→reopen

`PropertiesFillColourColourPutEx`/`PropertiesFillColourColourPut` **index 0** state is lost across `PageSave`→`PageClose`→`PageOpen`: post-reopen `GetEx(0)` and legacy `Get(0)` FAIL `0x80020009` (immediate pre-save Gets succeed), proven for on_off and threshold, Ex and legacy, across three cycles. Index `1` persists (on_off `200`→`0xFF8000` after reopen). Index `≥1` persistence for multistate/array/gradient/threshold was not separately reopen-tested. Tickets #45/#46 must treat a post-reopen `GetEx(0)` failure as "unassigned" in inspect, and must not promise OFF-colour (index-0) round-trip fidelity until runtime rendering of a reopened page is separately verified — the page file may hold the state even though GetEx cannot read it back.

### 7. `R8` marshalling via manual `IDispatch` (for tickets #44–#47)

- **Proven clean**: `VT_R8` in-params (`PropertiesFillColourPut`, `PropertiesFillLevelPutEx`, `PropertiesTransformationPut` — `1.5`/`9.5`/`2.5`/`8.5` round-tripped exactly) and `VT_R8|VT_BYREF` out-params (`PropertiesFillColourGet`, `PropertiesFillLevelGetEx`/`Get`, `PropertiesTransformationGet`) using an 8-byte slot + `BitConverter`. No server `VARIANT` quirk beyond: method Puts return `VT_EMPTY`, and boolean outs are 2-byte `VT_BOOL` slots.
- Production `RawComDispatchInvoker` currently lacks `double` in/out support; tickets must add `VT_R8` (5) argument writing, a `ComOut.Double` marker (8-byte slot, `VT_R8|VT_BYREF`), the matching out-read, and `VT_R8` return handling.
- All animation server rejections arrive as `0x80020009` with no description — map to validation failure + rollback, except the SymbolPut silent-success cases in §3, which require a Get-verify after Put.
