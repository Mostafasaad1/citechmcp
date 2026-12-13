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
