# CitechMCP V3.1 Specification — Graphics Animation & Interactive Controls

**Status**: `ready-for-agent`

## Problem Statement

With V1–V3 complete (55 tools), **CitechMCP** can bootstrap a **Starter Style**, discover real industrial **Symbols**, **Genies**, and **Templates**, place them on a **Graphics Page**, wire **Project Parameters** and **Computer Setup**, and compile cleanly to **Runtime**. However, pages built today are still mostly static:

1. **No Symbol Sets**: Placed **Symbols** are fixed single images; agents cannot create **Symbol Sets** that swap between stopped/running/fault **Symbols** or animated rotation frames at **Runtime**.
2. **No dynamic Fill Colour, Flashing, or Fill Level**: Tank level bars, temperature indicators, and status shapes cannot change colour by boolean/multistate/threshold/gradient expressions, flash natively, or fill proportionally to an analog **Variable Tag**.
3. **No dynamic Display Value state text**: Text/Number objects can bind a single numeric or string `display_value`, but cannot bind `on_off` or `multistate` text tables (such as `"STOPPED"` / `"RUNNING"` / `"FAULT"`).
4. **No Transformations or Interactive Sliders**: Objects cannot bind live horizontal/vertical movement, scaling, rotation, or interactive operator **Slider** controls to **Variable Tags**.
5. **No TrueColor (`#RRGGBB`), multi-action Touch, or Access metadata**: Colours are limited to legacy `0..255` palette indices; touch bindings only support `Down` (no `Up` or `Repeat`); and object tooltips, descriptions, areas, privileges, and disable expressions cannot be configured or inspected.
6. **No Animation round-trip inspection**: `inspect_graphics_page` reports geometry, static text, and simple properties, so agents cannot verify or incrementally edit existing **Animations** on a **Graphics Page**.

## Solution

**CitechMCP V3.1** adds full **Symbol Set**, **Animation**, **Interactive Control**, and **TrueColor** authoring and inspection on top of the existing 32-bit (`x86`) `.NET Framework 4.8` dual-engine server with **zero new top-level tools** (staying at **55 tools**) and 100% V1–V3 backwards compatibility (ADR-0020):

1. **Symbol Sets (`place_symbol_set` + `set_properties.symbol_set`)**:
   - Extend `mutate_graphics_page` with atomic `place_symbol_set` (`x`, `y`, `mode`, `expressions`, `symbols: [{state_index, library_name, symbol_name}]`) and `set_properties.symbol_set` for post-placement edits.
   - Pre-validate every `{library_name, symbol_name}` offline against V3's cached library catalog before touching Graphics Builder, failing fast with `validation_failed` and closest suggestions on typos or missing **Includes**.
2. **Dynamic Fill Colour, Flashing, Fill Level & TrueColor (`#RRGGBB`)**:
   - Accept `#RRGGBB` TrueColor hex strings (with optional `flash_color` / `off_color`) alongside legacy `0..255` palette integers across both new animation fields and existing static `fill_color`, `line_color`, and `text_color`.
   - Support `fill_color_animation` (`on_off`, `multistate`, `threshold`, `array`, `gradient`) and `fill_level` (proportional bar/tank fill with expression, range, offsets, direction, and background colour) inside `set_properties`.
3. **Dynamic Display Value States, Transformations, Sliders, Touch & Access**:
   - Support `display_states` (`on_off` / `multistate` state text tables), `movement`, `scaling`, `rotation`, `slider` (horizontal/vertical/rotational operator drag controls), multi-action `touch` (`down`, `up`, `repeat` with logging and repeat rate; mutually exclusive with legacy `touch_cicode`), and `access` (object name, description, tooltip, area, privilege, log device, and disable expression/style).
4. **Safety, Clear Semantics & Inspection Round-Trip**:
   - Enforce Spike-verified object-type compatibility fail-fast (`validation_failed` + atomic `.ctg` rollback), explicit `null` clearing per animation block in `set_properties`, and non-blocking ADR-0004 `PlainTokenReference` warnings for unresolved **Variable Tag** / **Equipment** references.
   - Extend `inspect_graphics_page` additively (gated so un-animated objects stay compact) to read back all configured **Symbol Set**, **Animation**, **Touch**, and **Access** bindings.

## User Stories

### Symbol Sets

1. As an AI agent, I want to place an animated **Symbol Set** in one atomic `mutate_graphics_page` operation (`place_symbol_set` with `x`, `y`, `mode`, `expressions`, and `symbols`) so a pump, valve, or fan switches between real library **Symbols** (or animates through frames) at **Runtime**.
2. As an AI agent, I want `place_symbol_set` and `set_properties.symbol_set` to pre-validate every `{library_name, symbol_name}` offline against the **Project**'s cached **Include** chain before contacting Graphics Builder, returning `validation_failed` with closest suggestions if a **Symbol** does not exist.

### Fill Colour, Flashing, Fill Level & TrueColor

3. As an automation engineer, I want to specify colours as `#RRGGBB` TrueColor hex strings (with optional flashing `off_color`/`flash_color`) or legacy `0..255` palette integers across both static colours and dynamic **Animations** without breaking any V1–V3 callers.
4. As an AI agent, I want to configure dynamic fill colour and flashing (`fill_color_animation`: `on_off`, `multistate`, `threshold`, `array`, `gradient`) on shapes so status indicators and equipment highlight alarm or operating states clearly at **Runtime**.
5. As an AI agent, I want to configure proportional fill level (`fill_level`) on shapes so tank levels, bar graphs, and meters rise and fall smoothly with analog **Variable Tags**.

### Display States, Transformations, Sliders, Touch & Access

6. As an AI agent, I want to configure `on_off` and `multistate` display text tables (`display_states`) on text/number objects so operator screens show clear state labels like `"STOPPED"`, `"RUNNING"`, and `"FAULT"`.
7. As an AI agent, I want to bind live `movement`, `scaling`, `rotation`, and interactive operator `slider` controls to **Variable Tags** so HMIs support moving gauges, rotating impellers, and draggable setpoint sliders.
8. As an AI agent, I want to configure multi-action `touch` (`down`, `up`, `repeat`) and `access` metadata (object name, tooltip, description, area, privilege, log device, and disable expression/style) while preserving 100% backwards compatibility for legacy `touch_cicode`.

### Safety, Editing & Round-Trip Inspection

9. As an AI agent, I want incompatible object/animation combinations to fail fast with `validation_failed` (and full atomic rollback), unresolved tag tokens in animation expressions to surface as non-blocking `warnings[]`, and explicit `null` on an animation property in `set_properties` to cleanly clear that animation while omitting it preserves existing bindings.
10. As an AI agent, I want `inspect_graphics_page` to read back configured **Symbol Set**, **Animation**, **Touch**, and **Access** bindings (while keeping un-animated objects compact) so I can verify what was written and perform safe incremental updates.

## Implementation Decisions

### Architecture & Module Boundaries

- **Zero New Top-Level Tools (55 Tools Preserved)**: All V3.1 authoring flows through existing `mutate_graphics_page` (`place_symbol_set` + structured `set_properties` blocks) and all read-back flows through existing `inspect_graphics_page`. Every V1–V3 schema field and response field remains 100% backwards-compatible.
- **Colour Model & TrueColor Codec**:
  - Introduce a shared colour value abstraction supporting `#RRGGBB` hex strings (with optional `flash_color`/`off_color` pair) and legacy `0..255` palette integers.
  - Convert `#RRGGBB` to the Spike-verified `I4` COM integer packing and route static TrueColor writes through `IGraphicsBuilder2` `Attribute*OnColourEx`/`OffColourEx`, keeping legacy palette `I2` calls intact when callers pass integers.
- **Core Pre-Validation & Policy**:
  - Offline **Symbol** pre-validation reuses V3's cached directory catalog across the active **Include** chain before invoking Graphics Builder, failing fast with `validation_failed` and ranked suggestions when a library or **Symbol** is missing.
  - Expression validation runs every animation expression field through ADR-0004's `PlainTokenReference` checker and attaches non-blocking `warnings[]` for unresolved **Variable Tag** / **Equipment** references.
  - Mutual-exclusion validation rejects passing both `touch_cicode` and `touch` in the same `set_properties` operation (`validation_failed`).
  - Object-type compatibility validation enforces the Spike-verified compatibility matrix against each target object's class (`AttributeClass`), failing fast with `validation_failed` and rolling back the `.ctg` **Snapshot Backup** atomically.
- **Graphics Builder COM Bridge (ADR-0020)**:
  - Extends the manual-`IDispatch` STA queue layer to support COM `[out]` reference parameters (`VARIANT` `BYREF`) required by `Properties*Get(Ex)` getters alongside `Properties*Put(Ex)` setters and `IGraphicsBuilder2` `OnColourEx`/`OffColourEx` properties.
  - Implements explicit `null` clear semantics per animation category using the Spike-verified COM reset calls.
  - Gates animation getter calls in `inspect_graphics_page` (for example, via an opt-in flag or object-class-aware probing that omits empty/default animation blocks) so un-animated pages remain fast and compact.

### Implementation Sequencing (Phase-0 Spike Gate First)

1. **Phase-0 Animation COM Spike**: Run targeted live x86 COM probes against Citect SCADA 2018 R2 `GraphicsBuilder.Application` (strictly in temp isolated workspaces) to lock all enum tables (`nType`, `nAction`, `nFillDirection`, `nOperator`, `nDisableStyle`), `I4` colour byte order (RGB vs. BGR) and flashing semantics, 0- vs. 1-based state indices, `DrawSymbolSet` selection/AN/class behaviour, object-type compatibility matrix, COM clear semantics, and `Put` → `PageSave` → `PageOpen` → `Get` round-trips. Record all verified facts in an ADR-0020 addendum before writing production bridge code.
2. **Core Models, TrueColor Codec & Validation**: Implement the colour abstraction, `place_symbol_set` + `set_properties` animation schemas, offline **Symbol** pre-validation, `touch_cicode` vs. `touch` mutual exclusion, compatibility checks, explicit `null` clear representation, and non-blocking `PlainTokenReference` warnings.
3. **Bridge Write & Read-Back (`Put`/`Get` + `inspect_graphics_page`)**: Implement `DrawSymbolSet`, `PropertiesSymbolSet*`, `PropertiesFillColour*`, `PropertiesFillLevel*`, `PropertiesDisplayValueText*`, `PropertiesTransformation*`, `PropertiesTransCentreOffsetExpress*`, `PropertiesInputTouch*`, `PropertiesAccess*`, and static `Attribute*OnColourEx`/`OffColourEx` writes and gated `inspect_graphics_page` read-backs.
4. **V3.1 Live Hardening & Done Gate**: Prove the full end-to-end animated SCADA loop live against Citect SCADA 2018 R2 and a real Modbus TCP PLC simulator.

## Testing Decisions

- **Offline Unit & Dispatch Tests**:
  - Colour parsing and round-trip tests (`#RRGGBB`, `#rrggbb`, invalid hex rejection, flashing `off_color`, legacy `0..255` pass-through, Spike-locked `I4` byte-order encoding/decoding).
  - `mutate_graphics_page` schema & validation tests: `place_symbol_set` offline **Symbol** existence check + suggestions on typo, object-type compatibility rejection + atomic rollback, `touch_cicode` + `touch` mutual-exclusion rejection, explicit `null` clear vs. omitted preserve semantics, and non-blocking `PlainTokenReference` warnings on animation expressions.
  - Bridge fake-COM tests covering every `Properties*Put(Ex)` / `Properties*Get(Ex)` parameter mapping, `[out]` `BYREF` marshalling, static TrueColor `OnColourEx`/`OffColourEx`, and compact vs. populated `inspect_graphics_page` responses.
- **V3.1 Done Gate — Live Animated SCADA Verification**:
  - Against Citect SCADA 2018 R2 and a live Modbus TCP PLC simulator, author an animated **Graphics Page** via **CitechMCP** combining:
    1. A **Symbol Set** (e.g., pump/valve switching between stopped and running library **Symbols**),
    2. A dynamic **Fill Level** bar (proportional tank level),
    3. A **Threshold Fill Colour** (with TrueColor `#RRGGBB` / flashing state),
    4. Multi-state **Display Value** text (`"STOPPED"` / `"RUNNING"` / `"FAULT"`), and
    5. A live **Transformation** or interactive **Slider** plus **Access** tooltip and multi-action **Touch**.
  - Verify `inspect_graphics_page` round-trips every animation cleanly, `compile_project` passes with **0 errors**, and capture **two live Runtime screenshots** as the Modbus PLC tags change state—visually proving that the **Symbol Set**, **Fill Level**, **Fill Colour**, state text, and **Transformation** update live in **Runtime**.

## Out of Scope (Deferred)

- ActiveX, Process Analyst, `DrawTrend`, and `DrawCicodeObject` placements.
- Keyboard input bindings (`PropertiesInputKeyboard*`) and multi-key hotkey maps.
- Authoring new custom **Symbols**, **Genies**, **Super Genies**, or **Templates** inside Graphics Builder.
- **V4 Roadmap**: **Equipment Types** & Equipment Update engine, operational/security tables (**Devices**, **Events**, **Labels**, **Users/Roles**), live CtAPI active alarm & historical trend queries, `.ctz` archive backup/restore packaging, and cross-reference project auditing (`audit_project`).

## Further Notes

- Companion domain documentation lives in `GLOSSARY.md` (**Symbol Set**, **Animation**) and `docs/adr/0020-graphics-animation-com-surface-and-truecolor.md` (extending ADR-0008 and ADR-0004).
- All existing safety invariants—**System Project** write block, **Studio Lockout**, **Runtime Lockout**, **Runtime Write Gate**, per-**Project** locks, `.ctg` **Snapshot Backups**, and atomic rollback—apply unchanged.
