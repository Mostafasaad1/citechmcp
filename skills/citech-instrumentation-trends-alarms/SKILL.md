---
name: citech-instrumentation-trends-alarms
description: Use when adding live Citect instruments (analog PV/SP pointers, Trend Objects with Trend Tags, setpoint sliders, ISA-18.2 alarm indicators, data-quality cues) and you need pointer/trend recipes that actually move and plot at Runtime.
---

# Playbook: Live Instruments, Trends & Alarms That Move at Runtime

Canonical reference: `citech://guides/instrumentation-trends-alarms` ·
Palette/pens: `citech://guides/theme.json` · P&ID geometry:
`citech://guides/pid-graphics` · Golden showcase: `examples/operator-hmi-v34/`

## Workflow (step-by-step)

1. **Analog pointer (locked recipe, Probe 4):** muted track bar
   (`SquareV3` `#334155`) + SP tick (`SquareV3` `#F59E0B`) + PV pointer
   triangle driven by **`MovementHorizontal`
   (`PropertiesTransformationPut` action 0)** over travelPx, moving
   ±1px at Runtime + PV/SP/limits/deviation readout (`###.#` + units).
   **Never a `Rotation` needle** on `PolyLineV2` — it does not move.
   Static `CircleV2` arcs (clockwise from 12 o'clock, `270°..90°`) are
   furniture only, muted bands (`#334155`/`#475569`), **never
   permanent red**.
2. **Trend:** `place_trend` auto-fits the requested width (≥50% of
   card width). Pens bind **`TREND.DBF` Trend Tags** (`Tr_*`, e.g.
   `Tr_SteamPressure` → `EXPR` `SB_SteamPressure`), never raw Variable
   Tags. `samples` 1..32767, `pixels_per_sample` 1..32 (never 0).
   Pen colours `pen_1..pen_4` from `theme.json`. Mandatory furniture:
   Y-axis min/max labels, time-span label, adjacent pen legend **in
   the same card**. Wait several `SAMPLEPER` intervals at Runtime.
3. **Setpoint slider:** rail + thumb + `slider.horizontal`
   range/offset + live numeric readout on the same tag; pair with the
   step-1 indicator so SP tick + deviation are visible.
4. **Alarms (ISA-18.2):** priority colour + **distinct shape** —
   High `#DC2626` diamond/square + `#F8FAFC` text, Medium `#F59E0B`
   triangle + `#0F172A` text, Low `#38BDF8` circle + `#0F172A` text.
   **Flash = unacknowledged, steady = acknowledged**; wire the
   acknowledge action; pair `display_states` with
   `fill_color_animation` on the same expression.
5. **Data Quality:** bad/stale comms show `#C084FC` outline + `"?"` /
   `"BAD"` cue — never a plausible frozen value.
6. One `mutate_graphics_page` batch (Z-order), then verify live at
   Runtime (pointer moves, curves plot after `SAMPLEPER` wait, alarms
   flash only when unacknowledged) via `citech-visual-qa`.
7. **V4.0 Runtime Commissioning:** prove live state with the Runtime
   tools instead of screenshots — `runtime_list_alarms` (read-only),
   `runtime_query_trends` (read-only, spike-locked 8-arg `TRNQUERY`,
   ascending sort + valid-sample statistics), gated
   `runtime_alarm_action` (`--allow-runtime-writes` required; Tag-form
   `AlarmAckTag`/`AlarmDisableTag`/`AlarmEnableTag` only — AN/list
   forms return `274` and are never sent; ack state lives in
   `STATENUMERIC`, the `STATE` text does not change on ack), and
   `runtime_run_fat` for one declarative commissioning suite
   (`write_tag` → poll `assert_tags`/`assert_alarms`/`assert_trends` →
   `alarm_action` / `call_cicode`) with finally auto-restore of every
   modified tag and optional JSON/Markdown reports saved **outside**
   the Project directory. Pure read-only FAT suites run without the
   write gate; any mutating step refuses the whole suite before step 0.

### Copy-paste recipe — MovementHorizontal pointer + SP tick + trend card

```json
{
  "tool": "mutate_graphics_page",
  "arguments": {
    "project_name": "<Project>",
    "page_name": "Unit1",
    "operations": [
      { "op": "place_primitive", "ref": "pv_track", "primitive_type": "rectangle", "x": 600, "y": 300, "width": 301, "height": 17, "properties": { "fill_color": "#334155", "line_color": "#334155" } },
      { "op": "place_primitive", "ref": "sp_tick", "primitive_type": "rectangle", "x": 715, "y": 290, "width": 11, "height": 37, "properties": { "fill_color": "#F59E0B", "line_color": "#F59E0B" } },
      { "op": "place_polygon", "ref": "pv_pointer", "closed": true, "points": [ { "x": 600, "y": 342 }, { "x": 624, "y": 342 }, { "x": 612, "y": 320 } ], "properties": { "fill_color": "#F8FAFC", "line_color": "#F8FAFC", "transformation": { "action": 0, "horizontal": { "expression": "SB_SteamPressure", "range_min": 0, "range_max": 100, "offset_min": 0, "offset_max": 240 } } } },
      { "op": "place_trend", "ref": "trend_main", "x": 48, "y": 140, "width": 1200, "height": 420, "pens": [ { "expression": "Tr_SteamPressure", "color": "#38BDF8" } ], "properties": { "fit_width": true } }
    ]
  }
}
```

The transformation block above is the `MovementHorizontal`
(`PropertiesTransformationPut` action 0) contract: marker drawn at
`barMinX`, rendered at `barMinX + (PV−min)/(max−min) × travelPx`.
Add Y-axis min/max + time-span `Text` labels and a grouped pen legend
inside the same trend card (guide §2).

## Decision Tree — If you see X, do Y

- **If you see** a gauge needle frozen at Runtime → **do** replace the
  `Rotation` needle with a `MovementHorizontal` (action 0) marker +
  SP tick + PV/SP/deviation readout; re-verify live (±1px travel).
- **If you see** a permanent red arc segment with PV normal → **do**
  mute the bands (`#334155`/`#475569`); red appears only via the
  alarm binding when actually in alarm.
- **If you see** a blank trend box → **do** check pens name Trend Tags
  (`Tr_*`), `pixels_per_sample` ≥ 1, and wait several `SAMPLEPER`
  intervals before judging.
- **If you see** white text on a yellow alarm → **do** switch to
  `#0F172A` text on `#F59E0B` (Medium) — white-on-yellow fails WCAG.
- **If you see** a frozen plausible value on comms loss → **do** show
  Data Quality `#C084FC` outline + `?`/`BAD` until quality recovers.
- **If you see** `runtime_writes_disabled` from `runtime_run_fat` /
  `runtime_alarm_action` → **do** either restart the server with
  `--allow-runtime-writes` for a mutating suite, or drop the mutating
  steps — pure read-only suites (`assert_*`/`wait`) never need the flag.
- **If you see** alarm `STATE` text unchanged after an ack → **do**
  read `STATENUMERIC` / `acknowledged` from `runtime_list_alarms`
  readback; severity words (`ON`, `HIGH`) are not ack state.
- **If you see** a FAT suite return `passed: false` → **do** read the
  returned step table (and saved report) — assertion failure is data
  with the full report attached, not a tool error; fix the failing
  step and rerun (tags were auto-restored in `finally`).

## Anti-Pattern Table (Bad vs Good)

| BAD — anti-pattern | Why it fails | GOOD — do this instead |
|---|---|---|
| BAD: permanent red gauge arc / alarm-zone band | Operator alarm fatigue; red means nothing | Muted bands only; `#DC2626` only while actually in High alarm |
| BAD: rotary needle bound for live PV | `Rotation` on `PolyLineV2` never moves at Runtime (Probe 4) | `MovementHorizontal` action-0 marker, ±1px, + SP tick + deviation |
| BAD: trend pen bound to a raw Variable Tag | Compiles, renders blank at Runtime | Pen = `TREND.DBF` Trend Tag (`Tr_SteamPressure`), `pen_1..pen_4` colours |
| BAD: postage-stamp trend, no axes/legend | Illegible; values without scale/time are decoration | Auto-fit ≥50% card width + Y min/max + time-span + in-card legend |
| BAD: white-on-yellow `1.46:1` alarm (contrast example) | WCAG text failure | `#0F172A` on `#F59E0B`/`#FACC15`; `#F8FAFC` on `#DC2626` |
| BAD: flashing when acknowledged (or steady when unacknowledged) | Operator cannot tell ack state | Flash = unacknowledged, steady = acknowledged, + acknowledge action |
| BAD: alarm ack via AN/list Cicode forms | `AlarmAck(1, ...)` returns `274` standalone; nothing acks | `runtime_alarm_action` Tag forms (`AlarmAckTag(tag, cluster)`), result string `"0"`, `STATENUMERIC` readback |
| BAD: FAT reports saved inside the Project folder | Pollutes the running Project; fights Runtime Lockout | `runtime_run_fat` `save_report` outside the Project (`fat-reports` under the backup root or an explicit external `output_dir`) |

Steal the live pointer + full-width trend layout from
`examples/operator-hmi-v34/` before improvising instrumentation.
