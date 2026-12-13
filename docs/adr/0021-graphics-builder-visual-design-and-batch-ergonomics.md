# Graphics Builder Visual Design, Batch Ergonomics, and Built-In HMI Design Guide

CitechMCP V3.2 extends ADR-0008 and ADR-0020 so AI agents can author modern, operator-grade industrial SCADA screens in Graphics Builder—keeping the total MCP tool count at **55** (zero new tools) and 100% V1–V3.1 backwards compatibility:

1. **Five Visual Design Pillars inside Atomic `mutate_graphics_page` & `inspect_graphics_page`**:
   - **Typography & Styled Buttons**: `font`, `font_size`, `text_style` (bold/italic/underline), `text_align` (left/center/right), numeric display format string (`PropertiesDisplayValueTextPut(0, format)`), and custom-styled or symbol-icon buttons (`PropertiesButtonPutEx` with TrueColor `fill_color_up`/`fill_color_down`).
   - **Shape Styling, Gradients, Borders, 3D Effects & Full Alarm Indicator**: `corner_radius`, `gradient` (`mode`, `color`, `flash_color`), `line_width`, `line_style` (solid/dashed/dotted/none), `filled` (`AttributeSetFill`), `effect_3d` (`style`, `depth`, shadow/highlight/lowlight TrueColor), and full `alarm_indicator` styling (`frame_color`, `border_width`, `border_padding`, `border_is_inside`, `flag_enabled`, `flag_location`, `equip_hierarchy`, `include`).
   - **Real P&ID Geometry, Live Trend Objects & Image Import**: multi-bend `place_pipe` (`points: [{x, y}, ...]`), `place_polygon` (`points`, `closed`), ellipse arcs/sectors (`start_angle`, `end_angle`, `ellipse_style`), live embedded `place_trend` (`DrawTrend` + `PropertiesTrendPutEx` up to 8 TrueColor pens), and `import_image` (`PageImport` with strict path, Spike-verified extension allow-list, and `<= 16 MB` size cap).
   - **Layout, Z-Order, Orientation, Grouping & Affine Scaling**: `arrange_objects` (`z_order`: `front`|`back`|`forward`|`backward`, `rotate_90`, `mirror_horizontal`, `mirror_vertical`, `lock`/`unlock`), `group_objects` / `ungroup_object`, and Spike-verified high-level `scale_x` / `scale_y` (and `rotate_deg`) anchored at the object's current `(x, y)` via `AttributeTransformationMatrixPut` (rejecting unsupported classes fail-fast with `validation_failed`).
   - **Merge-Safe Page Canvas & Metadata (`set_page_properties`)**: update page background TrueColor/flashing, width/height/resolution/titlebar (`PageAppearanceGetEx` → merge → `PageAppearanceSetEx`), `title`, `description`, `area`, `scan_time`, `log_device`, `previous_page`, `next_page`, `cluster`/`cluster_inherit`, and `page_events` (`PageEventsGetEx` → merge → `PageEventsPutEx`), ensuring changing a canvas background colour never wipes a page's linked **Template**, style, or unrelated events.
2. **Single-Round-Trip Batch Ergonomics**:
   - **Inline `properties` on Placement Ops**: `place_primitive`, `place_pipe`, `place_polygon`, `place_symbol`, `place_symbol_set`, and `place_trend` accept an optional `properties` object reusing the exact `set_properties` allow-list, validation, compatibility matrix, and ADR-0004 `PlainTokenReference` warnings (rejecting duplicate `x`/`y` inside inline `properties`).
   - **Intra-Batch Symbolic `$ref` Handles**: Any placement or `group_objects` op may define a unique `"ref"` (`^[A-Za-z_][A-Za-z0-9_-]{0,63}$`). Later ops in the same batch may pass `"$ref_name"` wherever `an` or `ans[]` is accepted (`set_properties`, `arrange_objects`, `group_objects`, `delete_objects`). Duplicate, forward, self, or unknown `$ref`s fail fast at pre-validation (`validation_failed`, zero Builder calls). Responses return `refs: { "<name>": <an> }` alongside `operations[]`.
3. **Built-In HMI Design Guide (MCP Resource + Agent Skill)**:
   - Expose a read-only MCP Resource (`citech://guides/hmi-design` via standard `resources/list` and `resources/read`, zero extra tools) plus companion repo/agent design guidance encoding ISA-101 / Situational Awareness layout grids, dark-slate vs. light-SA colour tokens, typography hierarchy, P&ID pipe-to-symbol alignment, Z-order layering conventions, and visual QA checks (`preview_graphics_page(mode: "full")`).
4. **Compact, Additive `inspect_graphics_page` Read-Back**:
   - Add page-level `page_appearance` (and page metadata/events when non-default) plus per-object V3.2 styling, **Trend Object** pens, and geometry read-back, omitting default/zero values (`corner_radius == 0`, `gradient == none`, `effect_3d == none`) so un-styled objects stay compact and V1–V3.1 callers stay 100% backwards-compatible.

## Static TLB Evidence (`CtDraw32.TLB`, `IGraphicsBuilder2`, 2026-12-13)

Read statically from `D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\Bin\CtDraw32.TLB` (`inv=1` method, `inv=2` property-get, `inv=4` property-put; `PTR` denotes COM `[out]` reference parameters):

| Capability | Member(s) | Kind | Signature (TLB param VTs in declared order) |
|---|---|---|---|
| Typography | `AttributeTextFont`, `AttributeTextFontSize`, `AttributeTextStyle`, `AttributeTextJustification` | property-put (`4`) / get (`2`) | `BSTR`, `I2`, `I2`, `I2` |
| Styled buttons | `PropertiesButtonPutEx` / `PropertiesButtonGetEx` | method (`1`) | PutEx: `(I2 nType, BSTR bstrText, BSTR bstrFont, BSTR bstrLibrary, BSTR bstrElement, I4 nFillColorUp, I4 nFillColorDown)` |
| Borders, fill & corners | `AttributeLineWidth`, `AttributeLineStyle`, `AttributeSetFill`, `AttributeCornerRadius` | property-put (`4`) / get (`2`) | `I2` each |
| Gradients | `AttributeGradientMode`, `AttributeGradientOnColour`, `AttributeGradientOffColour` | property-put (`4`) / get (`2`) | `I2`, `I4`, `I4` |
| 3D effects | `Attribute3dEffects`, `Attribute3dEffectDepth`, `AttributeShadowOnColourEx`/`OffColourEx`, `AttributeHiLightOnColourEx`/`OffColourEx`, `AttributeLoLightOnColourEx`/`OffColourEx` | property-put (`4`) / get (`2`) | `I2`, `I2`, `I4`×6 |
| Arcs / ellipse style | `AttributeStartAngle`, `AttributeEndAngle`, `AttributeEllipseStyle` | property-put (`4`) / get (`2`) | `I2` each |
| Multi-segment pipe | `DrawPipeStart`, `DrawPipeSection`, `DrawPipeEnd` | method (`1`) | `(I2 nXPos, I2 nYPos)`, `(I2 nXPos, I2 nYPos)` × N, `()` |
| Polygon / polyline | `DrawPolygonStart`, `DrawPolygonLine`, `DrawPolygonEnd`, `AttributePolygonOpen` | method (`1`) / prop (`4`,`2`) | `(I2, I2)`, `(I2, I2)` × N, `()`, `I2` |
| Live **Trend Object** | `DrawTrend`, `PropertiesTrendPutEx` / `GetEx` | method (`1`) | `DrawTrend(I2,I2,I2,I2)`; `PutEx(I2 nNumberOfSamples, I2 nPixelPerSample, (BSTR expr, I4 on, I4 off) × 8)` |
| Image import | `PageImport` | method (`1`) | `(BSTR bstrFile)` |
| Z-order & orientation | `PositionBringToFront`, `PositionSendToBack`, `PositionBringForwards`, `PositionSendBackwards`, `PositionRotate`, `PositionMirrorHorizontal`, `PositionMirrorVertical` | method (`1`) | `()` on currently selected object |
| Grouping & locking | `PageSelectObjectAdd`, `PageGroupSelectedObjects`, `PageUngroupSelectedObject`, `LockObject`, `UnLockObject` | method (`1`) | `PageSelectObjectAdd(I2 nAN)`, others `()` |
| 2D affine scaling | `AttributeTransformationMatrixPut` / `Get` | method (`1`) | `(R8 dA, R8 dB, R8 dC, R8 dD, R8 dH, R8 dK)` / `PTR`×6 |
| Page appearance & metadata | `PageAppearanceGetEx` / `SetEx`, `PageTitle`, `PageDescription`, `PageArea`, `PageScanTime`, `PageLogDevice`, `PagePrevious`, `PageNext`, `PageClusterName`, `PageClusterInherit` | method (`1`) / prop (`4`,`2`) | `SetEx(BSTR style, BSTR template, I2 res, BOOL titlebar, I2 w, I2 h, I4 backOn, I4 backOff)`; strings & `BOOL` |
| Page events | `PageEventsGetEx` / `PutEx` | method (`1`) | `(BSTR onEntry, BSTR onExit, BSTR whileShown, BSTR onShown, BSTR onActivate, BSTR onDeactivate)` |
| Alarm indicator styling | `AlarmIndicatorSetFrameColor`, `BorderWidth`, `BorderPadding`, `BorderIsInside`, `FlagEnabled`, `FlagLocation`, `EquipHierarchy`, `Include` | property-put (`4`) / get (`2`) | `I4`, `I2`, `I2`, `BOOL`, `BOOL`, `I2`, `I2`, `BOOL` |

## Considered Options

- **Add a separate `configure_graphics_page` tool (55 → 56 tools)**: Rejected because folding page appearance/metadata/events into `set_page_properties` inside `mutate_graphics_page` keeps dark-canvas setup + full screen authoring inside one single atomic batch, one `.ctg` **Snapshot Backup**, and one `PageSave`, while keeping the tool count at **55**.
- **Require callers to chain multiple `mutate_graphics_page` + `inspect_graphics_page` round-trips to style newly placed objects**: Rejected because inline `properties` on placements and intra-batch `$ref` handles cut multi-turn layout friction by 3–5× without weakening atomic rollback.
- **Skip a Phase-0 Design COM Spike and assume enum values / `AttributeTransformationMatrixPut` scaling behavior**: Rejected because V3.1's Phase-0 Spike proved how often Citect COM enums, coordinate anchors, and class restrictions diverge from documentation; locking every member empirically first prevents silent page corruption.

## Consequences

- Agents can author visually modern, dark-theme or ISA-101 Situational Awareness HMIs in a single atomic batch with crisp typography, rounded gradient cards, multi-bend process pipes, properly scaled industrial **Symbol Sets**, styled buttons, live multi-pen **Trend Objects**, and clean Z-order layering—guided by the built-in `citech://guides/hmi-design` MCP Resource.
- **Mandatory Phase-0 Graphics Design COM Spike**: Before writing production code, execute a live x86 COM spike against Citect SCADA 2018 R2 (isolated temp workspace, zero production code changes) and record verdicts verbatim as an addendum to this ADR:
  1. Exact integer enum tables & bitmasks for `AttributeTextStyle`, `AttributeTextJustification`, `AttributeLineStyle`, `AttributeGradientMode`, `Attribute3dEffects`, `AttributeEllipseStyle`, `AttributePolygonOpen`, `AlarmIndicatorSetFlagLocation`, and `AlarmIndicatorSetEquipHierarchy`.
  2. `PropertiesButtonPutEx` exact behavior (`nType` text vs. symbol vs. XP/custom, `nFillColorUp`/`nFillColorDown` direct RGB vs. palette, and interaction with `PropertiesButtonGetEx`).
  3. `DrawPipeStart`/`Section`/`End` (3+ vertices, line width, fill/3D pipe styling), `DrawPolygonStart`/`Line`/`End` (open vs. closed), `DrawTrend` + `PropertiesTrendPutEx`/`GetEx` (26-arg `IDispatch` invoke, TrueColor pen packing, sample/pixel bounds), and `PageImport` (supported formats, selection/`AttributeAN`/`AttributeClass` after import).
  4. `PositionBringToFront`/`SendToBack`/`BringForwards`/`SendBackwards`, `PositionRotate`, `PositionMirrorHorizontal`/`Vertical`, `PageSelectObjectAdd` + `PageGroupSelectedObjects` / `PageUngroupSelectedObject` (resulting **AN** and `AttributeClass`), and `LockObject`/`UnLockObject`.
  5. `AttributeTransformationMatrixPut` / `Get`: exact coordinate-system math (`dA..dK`), anchor-preserving translation when scaling `(scale_x, scale_y)` around `(x, y)`, and exact class compatibility across `SquareV3`, `CircleV2`, `Line`, `Pipe`, `Polygon`, `Text`, `Button`, `Symbol`, `Set`, and `Group` (including save→reopen persistence!).
  6. `PageAppearanceGetEx` / `PageAppearanceSetEx` (dark TrueColor background `#0F172A` persistence across save→reopen AND whether linked **Template** stays intact!), `PageTitle`/`PageDescription`/`PageArea`/`PageScanTime`/`PagePrevious`/`PageNext`/`PageCluster*`, and `PageEventsPutEx`/`GetEx`.
