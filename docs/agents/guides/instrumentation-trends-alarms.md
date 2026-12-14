# Instrumentation, Trends & Alarms Guide — Linear Analog Pointers, Live Trends, Sliders, ISA-18.2 Alarms & Data Quality

Served over MCP as `citech://guides/instrumentation-trends-alarms`.
Read after `citech://guides/pid-graphics`. Index:
`citech://guides/hmi-design`. Theme tokens: `citech://guides/theme.json`.
Tag/alarm/trend records: `citech://guides/scada-bootstrap`.

## 1. Live analog pointer: `MovementHorizontal` linear indicator (Probe 4)

**Delete permanent-red gauge bands and delete rotary-needle guidance.**
ADR-0023 Probe 4 proved at live Runtime that `Rotation` on
`PolyLineV2` does **not** move (actions 2 and 7, either range flag:
byte-identical screenshots at PV 20 and PV 80), while a
`MovementHorizontal` marker moves **exactly ±1px**. The locked live
instrument is therefore the **ISA-101 Linear Analog Moving-Pointer
Indicator**:

- **Track:** muted range bar `SquareV3` (`#334155` isa101_dark/vivid,
  `#CBD2D9` isa101_light) spanning the engineering range.
- **SP tick:** static `SquareV3` tick in `#F59E0B` at the setpoint
  fraction (e.g. bar `x=600`, travel 240px, SP 50 on 0..100 → tick
  centre x=720).
- **PV pointer:** a small closed `PolyLineV2` triangle drawn at
  `barMinX` and driven by **`MovementHorizontal`
  (`PropertiesTransformationPut` action 0)**: `PropertiesTransformationPut(0,
  expr, true, rangeMin, rangeMax, 0, travelPx, false, 0, 0)`; rendered
  position = `barMinX + (value − rangeMin)/(rangeMax − rangeMin) ×
  travelPx`, exact to ±1px.
- **Readout (mandatory):** PV, SP, limits (min/max) and **deviation**
  (`PV − SP`, `###.#` format + units) beside the track — the pointer
  alone is not a measurement.
- **Never ship a `Rotation` needle** on `PolyLineV2`: it renders as a
  constant east-pointing wedge that ignores the expression at Runtime.

### Static arc geometry (context only, muted bands only)

`CircleV2` arcs (`ellipse_style: "arc"`) remain valid **static
geometry**: Citect angles run **clockwise from 12 o'clock** (`0°` top,
`90°` right, `180°` bottom, `270°` left), so the top semicircle is
`270°..90°` wrapping through `0°` — never author a top gauge as
`0..180` (that is the *bottom* semicircle). If an arc is used as static
furniture, its bands are **muted only** (`#334155` normal /
`#475569` warn on dark themes, `#CBD2D9` / `#9AA3AB` on light) —
**never a permanent red alarm-zone segment**; colour appears only when
the PV is actually in alarm, via the indicator/alarm binding in §4.

## 2. Complete Trend Design (`place_trend`) — Trend Tag pens only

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

**Auto-fit sizing:**

- `place_trend` **auto-fits the requested box width** (≥ 50% of the
  card width): supply the card `width` and let the bridge choose
  `samples` / `pixels_per_sample` so `samples × pixels_per_sample`
  fills the box cleanly instead of shrinking right-anchored.
  Explicit sizing still works: `samples` **1..32767**,
  `pixels_per_sample` **1..32**, **never 0** (0 collapses every point
  onto one pixel column: another blank chart).
- **Pen colours from `theme.json`:** `pen_1..pen_4` of the active theme
  (isa101_dark `#38BDF8` / `#C084FC` / `#94A3B8` / `#F472B6`;
  vivid_dark `#06B6D4` / `#F59E0B` / `#A78BFA` / `#38BDF8`) — distinct
  from status/alarm colours, so a trace can never be mistaken for an
  alarm.
- **Complete trend furniture (all mandatory):** Y-axis **min/max
  labels**, a **time-span label** (e.g. "last 10 min"), and an
  **adjacent pen legend inside the same card** (colour swatch + Trend
  Tag name per pen, grouped per `pid-graphics` §7).
- Trend curves are right-aligned and legitimately blank at `t = 0`;
  **wait several `SAMPLEPER` intervals** after Runtime startup (with
  good IO quality) before verifying live curves.

## 3. Interactive Setpoint Sliders (`slider`)

Compose a setpoint control from three pieces, front-most in Z-order:

1. **Rail rectangle** — a thin `SquareV3` track in the theme track
   token (`#334155` dark themes / `#CBD2D9` isa101_light) spanning the
   usable travel.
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
gutter discipline from `hmi-layout-theme` §2. Pair every setpoint
slider with the §1 linear analog indicator (SP tick + deviation) so
the operator sees commanded-vs-actual at a glance.

## 4. ISA-18.2 Alarm Presentation & Data Quality

Alarm priority is coded by **colour + distinct shape** (redundant
coding — never colour alone), flash = **unacknowledged**, steady =
**acknowledged**:

| Priority | Fill | Text | Shape |
|---|---|---|---|
| High | `#DC2626` | `#F8FAFC` | diamond/square |
| Medium | `#F59E0B` | `#0F172A` | triangle |
| Low | `#38BDF8` | `#0F172A` | circle |

- **Flash = unacknowledged / steady = acknowledged.** Flashing is
  alarm-only and unacknowledged-only: never warnings, running state,
  buttons, or decoration, and never more than a handful of flashing
  elements per screen. If nothing is unacknowledged, nothing flashes.
- Every alarm indicator carries an **acknowledge action** (touch →
  acknowledge Cicode/tag) paired with a `display_states` binding over
  the alarm expression and a threshold `fill_color_animation` over the
  same expression, so label, colour, shape, and flash state can never
  disagree.
- **Data Quality:** bad/stale comms are never shown as a plausible
  frozen value — show the **`#C084FC` outline + `"?"` / `"BAD"` cue**
  (isa101_light: `#9333EA`) on the value/indicator while quality is
  bad, and restore the normal presentation when quality recovers.
- Status indication follows the active theme only (isa101_dark:
  stopped `#475569`, running `#E2E8F0`, fluid `#0E7490`; vivid_dark:
  stopped `#64748B`, running `#22C55E`, fluid `#06B6D4`; isa101_light:
  stopped `#64748B`, running `#FFFFFF`, fluid `#0E7490`) — saturated
  tokens live on equipment state, never on whole cards
  (see `hmi-layout-theme` §3).

## 5. Instrumentation checklist

- [ ] Live pointer is a `MovementHorizontal` (`PropertiesTransformationPut`
      action 0) marker on a muted bar + `#F59E0B` SP tick + PV/SP/
      limits/deviation readout; **no `Rotation` needle**, no permanent
      red band (static arcs muted only, clockwise from 12 o'clock,
      top semicircle `270°..90°`).
- [ ] Every `place_trend` pen is a `TREND.DBF` Trend Tag
      (`Tr_SteamPressure`), never a Variable Tag (`SB_SteamPressure`);
      `samples` 1..32767, `pixels_per_sample` 1..32, never 0; pens use
      `pen_1..pen_4`; Y-axis min/max + time-span + adjacent legend in
      the same card; several `SAMPLEPER` intervals waited at Runtime.
- [ ] Sliders: rail + thumb + `slider.horizontal` range/offset +
      live numeric readout on the same tag.
- [ ] ISA-18.2: priority colour + shape, flash = unacknowledged /
      steady = acknowledged, acknowledge action; Data Quality
      `#C084FC` + `"?"`/`"BAD"` on bad/stale comms.

## 6. V4.0 Runtime Commissioning — live alarms, trends, FAT suites

Commission against the running Runtime over CtAPI (no screenshots
required to prove alarm/trend state):

- **`runtime_list_alarms` (read-only, no startup flag):** list live
  Alarms with `cluster` / `category` / `state` / `tag` / `name_pattern`
  / `limit` filters plus `total` / `active` / `unacknowledged` /
  `disabled` counts. Ack state never lives in the `STATE` text
  (`ON`/`OFF`/`HIGH` severity words do not change on ack): decode
  `STATENUMERIC` instead — disabled is the `0x200` bit, and the raw
  `state_numeric` is always exposed alongside the derived flags.
- **`runtime_alarm_action` (gated by `--allow-runtime-writes`):**
  `ack` / `disable` / `enable` run the spike-locked Tag-form Cicode
  only (`AlarmAckTag(tag, cluster)`, `AlarmDisableTag(...)`,
  `AlarmEnableTag(...)`); the AN/list forms return `274` standalone
  and are never sent. With the gate closed the call fails
  `validation_failed` with `reason: "runtime_writes_disabled"` before
  any Runtime contact. `ack_category` / `ack_all` enumerate and ack
  per-tag. Success requires the Cicode result string `"0"`; readback
  compares `STATENUMERIC` before/after.
- **`runtime_query_trends` (read-only):** read archived Trend Tag
  samples via the spike-locked **8-arg `TRNQUERY`** command (the
  documented 10-arg form fails `274` on this build), sorted ascending
  client-side, with `count` / `valid_count` / `min` / `max` / `avg` /
  `changed` statistics over valid samples — prove historian logging
  mathematically instead of eyeballing curves.
- **`runtime_run_fat` (declarative FAT Suite):** one stateless call
  runs ordered steps (`write_tag`, `wait`, `assert_tags`,
  `assert_alarms`, `alarm_action`, `assert_trends`, `call_cicode`)
  with bounded polling. A pre-flight Write Gate check refuses any
  suite containing mutating steps before step 0 when
  `--allow-runtime-writes` is off; pure read-only suites run freely.
  With `auto_restore` (default) every modified tag is snapshotted
  before its first write and restored in reverse order in `finally`,
  even on assertion failure. Optional `save_report` writes JSON and/or
  Markdown reports under the backup root `fat-reports` folder (or an
  explicit `output_dir`) — never inside a registered Project directory,
  so reporting works while Runtime Lockout is active. An assertion
  failure still returns the full report payload with `passed: false`.
