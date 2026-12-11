# Graphics Mutation COM Surface: Evidenced Placement, Drawing, Selection, and Property-Put Members

Ticket #15 (`mutate_graphics_page`) replaces the bridge's `NotSupportedException` mutation lane. All members below were established **statically** on 2026-12-11 — no COM activation against the running user Builder session (Project `qq`) was performed: member names, invoke kinds, and parameter `VARTYPE`s were read from `CtDraw32.TLB` (`D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin`, TypeLib `{58792D66-0C1E-4E72-9F6F-BEEEC483B9EF}` v6.2) via `LoadTypeLibEx`/`ITypeInfo::GetFuncDesc` (FUNCDESC `invkind`/`cParams`/param `ELEMDESC` + return `VARTYPE`), cross-checked against the Extensibility help under `Bin\Help\Citect SCADA\Content`. Live placement proof is deferred to the #17 hardening ticket (single-instance Builder holding a user Project — see ADR 0007).

## Member evidence (per operation)

Invoke kinds: `1` = DISPATCH_METHOD, `2` = DISPATCH_PROPERTYGET, `4` = DISPATCH_PROPERTYPUT. Return `0x18` = HRESULT-style void (success is the `Invoke` HRESULT, ADR 0007).

| Operation | Member(s) | Kind | Signature (TLB param VTs in declared order) |
|---|---|---|---|
| Place Genie at X/Y | `LibraryObjectPlaceEx` | method | `(BSTR Project, BSTR Library, BSTR Object, I2 GenieOrSymbol, BOOL Linked, I2 X, I2 Y)`; GenieOrSymbol `1`=Genie, `2`=Symbol (Place help; distinct from the enumeration Type codes of ADR 0007) |
| Place Symbol at X/Y | `LibraryObjectPlaceEx` | method | same, GenieOrSymbol `2` |
| Place Genie/Symbol defaults | `LibraryObjectPlace` | method | `(BSTR, BSTR, BSTR, I2, BOOL)` — default top-left; not used (Ex covers X/Y) |
| Bind Genie substitutions | `LibraryObjectPutProperty` | method | `(BSTR PropertyName, BSTR PropertyValue)`; acts on the active (just-placed) Genie; field name case-sensitive per help |
| Primitive Line/Pipe | `DrawPipeStart` + `DrawPipeSection` + `DrawPipeEnd` | methods | `(I2,I2)`, `(I2,I2)`, `()` — Start/Section/End sequence per help example |
| Primitive Rectangle | `DrawRectangle` | method | `(I2 FromX, I2 FromY, I2 ToX, I2 ToY)` |
| Primitive Ellipse | `DrawEllipse` | method | `(I2, I2, I2, I2)` enclosing-rectangle corners |
| Primitive Text | `DrawText` | method | `(BSTR Text, I2 X, I2 Y)` |
| Primitive Button | `DrawButton` | method | `(I2, I2, I2, I2)` corners |
| Button label | `PropertiesButtonPut` | method | `(I2 Type=0 Text, BSTR Text, BSTR TextFont, BSTR Library, BSTR SymbolName)` |
| Primitive Number/Display | `DrawNumber` | method | `(I2 X, I2 Y)` (no text parameter) |
| Number display expression | `PropertiesDisplayValuePut` | method | `(I2 SymbolSetType, BSTR ExprA..E)`; type `0`=On/Off `1`=Multi-state `2`=Array `3`=Numeric `4`=String (help) |
| Select object by AN | `PageSelectObject` | method | `(I2 AN)`; afterwards `Attribute*`/property members act on the selection; last-placed object is typically selected (help) |
| Delete selected object | `PageDeleteObject` | method | `()` — deletes the currently selected object |
| Read AN after placement | `AttributeAN` | method-style getter (invkind 1, ret I2) | `()` — captures the placed object's AN |
| Read class | `AttributeClass` | method-style getter (invkind 1, ret BSTR) | `()`; classes include "Line","Square","Circle","Pipe","Text","Button","Symbol","Genie",... |
| Move object (geometry X/Y) | `PositionAt` | method | `(I2 X, I2 Y)`; `AttributeX`/`AttributeY` are read-only getters (invkind 1, ret I2, **no put entry**) — single-axis moves read the other coordinate first |
| Fill color | `AttributeFillColour` | **property-put** (invkind 4) | `(I2 0..255 palette index)`; `AttributeFillOnColourEx`/`OffColourEx` (invkind 4, I4 RGB) are the TrueColor successors — palette form chosen for the closed allow-list |
| Line color | `AttributeLineColour` | property-put | `(I2 0..255)` |
| Text color | `AttributeTextColour` | property-put | `(I2 0..255)` |
| Object text | `AttributeText` | property-put | `(BSTR)` |
| Visibility ("Hidden when" expr) | `PropertyVisibility` | property-put | `(BSTR expression)`; get ret BSTR |
| Display value | `PropertiesDisplayValuePut` | method | `(I2 type, BSTR exprA, BSTR exprB..E="")` — see set_properties `display_value` mapping in the ticket notes |
| Touch Cicode | `PropertiesInputTouchPut` | method | `(I2 Action, BSTR Expression, BSTR LogMessage, I2 RepeatRate)`; Action `1`=Down used; RepeatRate help range 1..32000, `1000` passed for Down |
| Alarm indicator expression | `AlarmIndicatorSetExpr` | property-put (IGraphicsBuilder2) | `(BSTR)` |
| Alarm indicator enable | `AlarmIndicatorSetEnabled` | property-put | `(BOOL)`; setting `alarm_indicator` sets Expr then Enabled=true |
| Save page | `PageSave` | method | `()` — "Saves the page using its current name" (help) |
| Close page | `PageClose` | method | `()` — "will also close an unsaved page" (help); **not used** by the mutation lane (rollback reloads via proven `PageOpen`, ADR 0007/#13) |

## Decisions and gaps (no member invented)

- **Property-put support**: `Attribute*`/`PropertyVisibility`/`AlarmIndicatorSet*` writes are true COM properties (TLB invkind 4 with a paired invkind-2 getter sharing the memid). The manual-IDispatch invoker gained `InvokePropertyPut` (`DISPATCH_PROPERTYPUT` + named arg `DISPID_PROPERTYPUT (-3)`); method-style members keep the existing `DISPATCH_METHOD` path. Attribute getters used for reads (`AttributeAN`, `AttributeClass`, `AttributeX/Y`) are invkind-1 in the TLB and keep the existing method invoke — consistent with the live-proven enumeration lane.
- **No resize member**: the TLB contains no Resize/Scale/Size setter for placed objects (`AttributeExtentX/Y` are read-only). `width`/`height` are therefore constructor corners for `Draw*` primitives only; supplying them on `place_genie`/`place_symbol`/`set_properties` is rejected at pre-validation with a named issue (zero Builder calls) rather than silently ignored. Live resize remains a hardening/V2 question.
- **Display-value type**: `display_value` sets `ExprA` only. Type defaults to Numeric (3), or String (4) when the selected object's `AttributeClass` is `Text`; callers may pin it with the validated `display_value_type` property (`on_off|multistate|array|numeric|string` → codes 0..4 per help).
- **Super Genies**: still out of V1 (ADR 0007 verdict) — `place_super_genie`/`super_genie` kinds are rejected at validation.
- **Batch atomicity**: the bridge executes ops sequentially on the STA queue (one STA item per op, #4 timeouts), then a single `PageSave`, then verifies by re-enumeration (placed/set ANs present, deleted ANs absent). Any failure raises a batch failure carrying applied indexes; the Core service restores the pre-batch `.ctg` Snapshot Backup bytes and calls `ReloadGraphicsPage`.
