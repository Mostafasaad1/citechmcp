---
name: citech-instrumentation-trends-alarms
description: Add live Citect instrumentation: clockwise-from-12 CircleV2 arc gauges, Trend Object pens bound to TREND.DBF Trend Tags, setpoint sliders, and ISA-101 flashing alarm indicators.
---
# Instrumentation, Trends & Alarms Guide — Arc Gauges, Live Trends, Sliders, ISA-101 Alarm Indicators

Served over MCP as `citech://guides/instrumentation-trends-alarms`.
Read after `citech://guides/pid-graphics`. Index:
`citech://guides/hmi-design`. Theme tokens and the flat-button recipe:
`citech://guides/hmi-layout-theme`. Tag/alarm/trend records:
`citech://guides/scada-bootstrap`.

## 1. Segmented Radial Arc Gauges (`CircleV2`, `ellipse_style: "arc"`)

Radial gauges are `CircleV2` objects with **`ellipse_style: "arc"`**
(a partial ellipse sweep), layered as coloured segments over a neutral
track. The angle convention is the trap — Citect angles run
**clockwise from 12 o'clock**:

| Angle | Points at |
|---|---|
| `0°` | 12 o'clock (top centre) |
| `90°` | 3 o'clock (right) |
| `180°` | 6 o'clock (bottom centre) |
| `270°` | 9 o'clock (left) |

So the **top semicircle is `270°..90°`, wrapping through `0°`** — start
angles sweep clockwise 270° → 360°/0° → 90°. Never author a top gauge
as `0..180` (that is the *bottom* semicircle in this convention).

**Segment recipe (top semicircle, green → amber → red):**

- Green (normal): `270..20` — from 9 o'clock clockwise through top to
  just past 12 o'clock, token `#22C55E`.
- Amber (warning zone): `20..60`, token `#F59E0B`.
- Red (alarm zone): `60..90`, token `#EF4444` — ending exactly at
  3 o'clock.

Layer order: neutral full-semicircle track (`270..90`, `#334155` dark /
`#9AA3AB` light) first, then the coloured segments on top, then the
needle/value text last (Z-order: cards → segments → needle → text).
Bind the needle to `movement` over the measured Variable Tag with the
same clockwise-from-12 convention so the needle's 0% sits at 270° and
100% at 90°.

## 2. Live Trend Objects (`place_trend`) — Trend Tag pens only

A Runtime Trend Object plots **Trend Tag** names from `TREND.DBF` —
never raw Variable Tags:

- **Do:** pen expression `Tr_SteamPressure` (a Trend Tag whose
  `TREND.DBF` record has `EXPR = SB_SteamPressure`).
- **Don't:** pen expression `SB_SteamPressure` (the Variable Tag).
  It compiles, validates, and renders a **blank chart** at Runtime —
  the classic blank-Trend-Object bug. `mutate_graphics_page` warns when
  a pen matches a Variable Tag that has a Trend Tag twin; heed it and
  switch the pen to the Trend Tag name.

**`TREND.DBF` setup** (see `scada-bootstrap` §6): upsert one `TREND.DBF`
record per trended signal — Trend Tag `NAME` (`Tr_<Signal>`), `EXPR` =
Variable Tag, sampling period — then `pack_project` → `compile_project`
so the Trend Server owns the sampling before the page binds pens.

**Trend pen sizing:**

- `samples`: total points buffered, **1..32767** (e.g. 600 samples).
  Below 1 the object is empty; above 32767 it is rejected.
- `pixels_per_sample`: horizontal pixels per sample, **1..32** — and
  **never `0`** (0 collapses every point onto one pixel column: another
  blank chart). Pick `pixels_per_sample` so
  `samples * pixels_per_sample` ≈ chart width in pixels.
- Colour each pen from the semantic tokens in `hmi-layout-theme`
  (`#06B6D4` primary trace, `#22C55E` secondary) — traces are data,
  not decoration.

**Trend sizing & wait (ADR-0022 Probe 3, live-proven):**

- `PropertiesTrendPutEx` resizes the Trend Object width to
  `samples × pixels_per_sample` anchored at the **fixed right edge**
  (`ExtX`), so set `samples × pixels_per_sample` equal to your intended
  card plot width (e.g. `samples: 240, pixels_per_sample: 2` → `480px`).
  Changing samples/pps moves the left edge, never the right.
- Trend curves are right-aligned and legitimately blank at `t = 0`;
  wait several `SAMPLEPER` intervals after Runtime startup (with good
  IO quality) before verifying live curves.

## 3. Interactive Setpoint Sliders (`slider`)

Compose a setpoint control from three pieces, front-most in Z-order:

1. **Rail rectangle** — a thin `SquareV3` track in the border token
   (`#334155` dark / `#9AA3AB` light) spanning the usable travel.
2. **Styled thumb** — a small upright `SquareV3` (border token fill,
   primary-token edge) positioned by the current setpoint fraction.
3. **`slider.horizontal` binding** — the range/offset math lives on the
   binding: `slider.horizontal` with `min`/`max` = engineering range
   and `offset` = rail start x, so fraction
   `(value - min) / (max - min)` maps linearly to
   `offset .. offset + rail_width`. Add a live numeric readout beside
   the rail (`display_value` + `###.#` `display_format` + muted unit)
   driven by the same Variable Tag, so thumb position and digits can
   never disagree. A slider without its numeric readout is a defect.

Step the thumb on the 8px grid; keep the rail inside the card's 16px
gutter discipline from `hmi-layout-theme` §2.

## 4. ISA-101 Alarm & Status Indicators

- **Flashing is alarm-only.** `#EF4444` with `#FACC15` flash is
  reserved **exclusively for active alarms** — never for warnings,
  running state, buttons, or decoration, and never more than a handful
  of flashing elements per screen. If nothing is in alarm, nothing on
  the page flashes.
- Pair text with colour: an alarm indicator is a `display_states`
  binding over the alarm threshold expression (on_off states: normal
  text `#94A3B8`/`#5B6770` vs alarm text/fill), and pair the equipment
  face with a threshold/on-off `fill_color_animation` over the same
  expression (stopped `#64748B` → running `#22C55E` → warning
  `#F59E0B` → alarm `#EF4444`). `display_states` + `fill_color_animation`
  together mean the label and the colour can never disagree.
- Status lamps: stopped `#64748B`, running `#22C55E`, fill/flow
  `#06B6D4`, warning `#F59E0B` — saturated tokens live on the equipment
  state (Symbol Set frame, fill, indicator), never on whole cards
  (see `hmi-layout-theme` §3).

## 5. Instrumentation checklist

- [ ] Arc gauges: `CircleV2` + `ellipse_style: "arc"`, clockwise from
      12 o'clock; top semicircle `270°..90°` (`270..20` green,
      `20..60` amber, `60..90` red).
- [ ] Every `place_trend` pen is a `TREND.DBF` Trend Tag
      (`Tr_SteamPressure`), never a Variable Tag (`SB_SteamPressure`).
- [ ] `samples` within 1..32767; `pixels_per_sample` within 1..32,
      never 0; `TREND.DBF` records packed + compiled.
- [ ] Sliders: rail + thumb + `slider.horizontal` range/offset +
      live numeric readout on the same tag.
- [ ] Flashing `#EF4444`/`#FACC15` only on active alarms; `display_states`
      paired with `fill_color_animation` on shared expressions.
