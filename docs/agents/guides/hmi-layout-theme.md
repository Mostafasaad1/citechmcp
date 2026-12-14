# HMI Layout & Theme Guide — True 1920x1080 Canvas, theme.json Palettes, Probe-1 Typography, Flat Buttons & Safe Controls

Served over MCP as `citech://guides/hmi-layout-theme`. Read this before
placing anything on a Graphics Page. Index: `citech://guides/hmi-design`.
Palette source of truth: `citech://guides/theme.json` (every hex below
is copied verbatim from it; never invent a hex). Bootstrap first
(`citech://guides/scada-bootstrap`), pipe/geometry next
(`citech://guides/pid-graphics`), QA last (`citech://guides/visual-qa`).
Exact card rectangles: call the **`layout_grid`** MCP Prompt — never
improvise ragged coordinates.

## 1. True `1920x1080` canvas coordinate space (the 1536x864 myth)

Author Graphics Pages at the page's real **1920x1080** resolution and use
the **whole** canvas. An older version of this guidance capped content
at `1536x864` — that cap is **wrong** and must not be used:

- On a 125% Windows DPI display, Citect Runtime scales a `1920x1080`
  page by **0.8x** into `1536x864` physical pixels, so the page fills
  100% of the screen cleanly at Runtime.
- A page authored only up to `1536x864` therefore leaves a **20% dead
  right/bottom margin** — empty grey canvas where cards should be.
  This is the single most visible defect in generated screens.

**Authoring envelope:** content lives in `x: 24..1896, y: 24..1056` —
strictly multiples of 8px inside the 24px outer margins of §2. Verify
with `inspect_graphics_page` (`page_appearance` width/height +
`layout_diagnostics`, see `visual-qa`): a correct full-screen page
reports high occupancy with zero out-of-bounds objects. Only shrink the
envelope when the page itself is configured smaller — never shrink it
to `1536x864` out of habit.

## 2. Exact 8px / 24px grid envelope, bands & 12-column archetypes

- **Grid:** every edge strictly a multiple of **8px**; major steps of
  16px so edges rhyme. **24px outer margins** on all four sides.
- **72px Header Bar** at `y=24..96` (`x=24, y=24, w=1872, h=72`):
  plant/area title, live clock, active alarm banner, navigation.
  Populate it on every page — an empty header is a defect.
- **56px Footer Bar** at `y=1000..1056` (`x=24, y=1000, w=1872, h=56`):
  navigation/context strip. Content never intrudes into header/footer.
- **Content body** `y=112..984` (872px tall, 16px below the header and
  16px above the footer), **16px gutters** between cards (24px only for
  hero KPI cards). Header/content/footer bands make every screen in a
  Project navigable without re-learning layout.
- **12-column HD1080 archetypes** (exact rectangles from the
  `layout_grid` prompt; `Overview`, `Unit`, `Trend`, `Faceplate`):

| Archetype | Cards inside body `y=112..984` (examples, all multiples of 8px) |
|---|---|
| `Overview` (L1) | KPI strip: 4 cards `w=456, h=160` at `x=24/496/968/1440, y=112`; summary `x=24, y=288, w=1240, h=400` + alarms `x=1280, y=288, w=616, h=400`; bottom pair `w=928, h=280` at `y=704` (`x=24`, `x=968`). |
| `Unit` (L2) | Process card `x=24, y=112, w=1240, h=560`; trend `x=1280, y=112, w=616, h=272`; alarms `x=1280, y=400, w=616, h=272`; bottom strip `x=24, y=688, w=1872, h=296`. |
| `Trend` | Main trend card `x=24, y=112, w=1872, h=520`; stats `x=24, y=648, w=928, h=336`; legend/quality `x=968, y=648, w=928, h=336`. |
| `Faceplate` (L3) | Centered modal `faceplate_card: x=512, y=192, w=896, h=712` with `start_button: x=536, y=680, w=416, h=72` + `stop_button: x=968, y=680, w=416, h=72`; context cards either side. |

- **Zero-overlap rule:** background cards, vessels, symbols, pipes,
  readouts and labels never overlap except by deliberate layering
  (label *on* its card, symbol *on* its background panel, pipe behind
  equipment). Overlapping text is the most common agent-authored defect;
  `layout_diagnostics.text_overlaps` and `object_overlaps` (see
  `visual-qa`) prove it.

## 3. Colour tokens — exactly one `theme.json` theme per page

Colour is state, not decoration: if everything is coloured, nothing is
an alarm. Set the theme once with `set_page_properties`
(`background_color` as a TrueColor canvas) and never mix themes on one
page. Every token below is verbatim from `citech://guides/theme.json`.

### `isa101_dark` — High-Performance ISA-101 Dark (default, quiet)

| Role | Token |
|---|---|
| Canvas (`surfaces.canvas`) | `#0F172A` |
| Card (`surfaces.card`) / elevated | `#1E293B` / `#263348` |
| Border / track / button surface (`surfaces.border`, `track`, `button_surface`) | `#334155` |
| Button border (`surfaces.button_border`), stopped (`equipment_stopped`), gauge warn band | `#475569` |
| Primary text (`text.text_primary`), running indicator (`equipment_running`), gauge pointer | `#F8FAFC` / `#E2E8F0` / `#F8FAFC` |
| Muted text / units (`text.text_muted`), pen_3 | `#94A3B8` |
| Fluid normal (`equipment.fluid_normal`) | `#0E7490` |
| Interactive accent (`equipment.accent_interactive`) | `#2563EB` |
| Alarm High / Medium / Low | `#DC2626` / `#F59E0B` / `#38BDF8` |
| Unacknowledged flash (`alarms.alarm_unack_flash`) | `#FACC15` |
| Data-quality bad (`alarms.quality_bad`), pen_2 | `#C084FC` |
| Pens `pen_1` / `pen_4` | `#38BDF8` / `#F472B6` |

Quiet normal state: muted surfaces, `#E2E8F0` running indication,
`#0E7490` fluid. Saturated colour is reserved for ISA-18.2 alarm
priorities and real state changes — never decoration.

### `isa101_light` — High-Performance ISA-101 Light (native SA templates)

| Role | Token |
|---|---|
| Canvas / card / elevated | `#D4D8DC` / `#E5E9EC` / `#F1F4F6` |
| Border / border_subtle / track / button surface | `#9AA3AB` / `#CBD2D9` / `#CBD2D9` / `#CBD2D9` |
| Button border | `#7B8794` |
| Primary text / muted text | `#1E293B` / `#475569` |
| Stopped / running / fluid | `#64748B` / `#FFFFFF` / `#0E7490` |
| Gauge bands normal / warn, pointer | `#CBD2D9` / `#9AA3AB` / `#1E293B` |
| Interactive accent | `#1D4ED8` |
| Alarm High / Medium / Low | `#DC2626` / `#D97706` / `#0284C7` |
| Unack flash / quality bad | `#FACC15` / `#9333EA` |
| Pens `pen_1..pen_4` | `#0284C7` / `#7C3AED` / `#475569` / `#DB2777` |

Pair with `situational_awareness.blank@-HD1080`; dark themes pair with
`standard.blank` (clean page, zero 150px SA band — see
`scada-bootstrap` §9).

### `vivid_dark` — Modern Vivid Dark SCADA (opt-in)

Same dark surfaces and text as `isa101_dark` (`#0F172A` canvas,
`#1E293B` card, `#334155` border, `#F8FAFC` text, `#94A3B8` muted),
with vivid equipment state: stopped `#64748B`, running `#22C55E`,
fluid `#06B6D4`, accent `#38BDF8`; alarms High `#DC2626`, Medium
`#F59E0B`, Low `#38BDF8`, unack flash `#FACC15`, quality bad `#C084FC`;
pens `pen_1..pen_4` `#06B6D4` / `#F59E0B` / `#A78BFA` / `#38BDF8`.
Still banned: Win32 `effect_3d` bevels, grey Win32 buttons, permanent
red gauge bands, and any WCAG contrast violation.

Status colour belongs on the *equipment state* (Symbol Set frame, fill,
indicator), not on whole cards. **`alarm_high` is `#DC2626`** in all
three themes (WCAG 4.62:1 with `#F8FAFC` text) — the old brighter red
token is off-palette and must not be cited anywhere.

### WCAG Contrast Rules

- **Text `>= 4.5:1`**, **graphics `>= 3:1`** (WCAG 2.1, `theme.json`
  `wcag` minimums: `min_text_contrast: 4.5`, `min_graphics_contrast: 3.0`).
- On amber/yellow alarm fills use **dark text**: `#0F172A` on `#FACC15`
  or on `#F59E0B` (e.g. Medium alarm `#F59E0B` + `#0F172A` text). NEVER
  white on yellow — white on `#FACC15`-class yellow fails at ~1.46:1.
- High alarm: `#DC2626` fill with `#F8FAFC` text (4.62:1 — passes).
  Low alarm: `#38BDF8` with `#0F172A` text.
- `layout_diagnostics.contrast_issues` flags every failing pair; fix
  the token, never argue with the ratio.

## 4. Typography & text centering (ADR-0023 Probe 1 — locked truth)

Citect Graphics Builder text is sized in points; hierarchy does the
navigation work a legend cannot. Face: **`Segoe UI`** for `Text`
objects (OS face names are correct on `Text`; they are wrong on native
`Button`, whose font is a logical `fonts.DBF` name — see §5 and
`scada-bootstrap` §8).

- **Page title:** 20-24pt bold, primary text colour, top-left of header.
- **Section / card headers:** 13-14pt bold, primary text colour, card
  top-left. One header per card, sentence case ("Tank 101 Level").
- **KPI values:** 18-22pt bold, numeric. Always set an explicit
  `display_format` using Citect numeric format syntax (`###.#` or
  `####.##`) via the numeric display binding — that is the **`###.#`
  Citect numeric format**, and it must never be replaced by a C
  printf-style decimal format (percent-sign style): Citect's formatter
  does not speak it, and the readout blanks or jitters at Runtime.
- **Units & labels:** 10-11pt, muted colour, tight **4–8px
  label→value proximity** with inline units ("kPa", "%", "m³/h")
  directly beside/below the value. A value without a unit label is a
  defect; a value 40px from its label is also a defect.
- **Alignment inside a card:** keep alignment consistent — shared left
  edges for KPI tile labels/values in a row; centered values only where
  the whole card's reading is centered. Bold is for titles and live
  values only.

### Probe-1 centering contract (no folklore)

Citect single-line `DrawText` is **left-anchored at `AttributeX`** in
every put order (`AttributeTextJustification` 0/1/2 is stored but has
no effect on single-line rendered position). Therefore
`mutate_graphics_page` centers / right-aligns by bridge arithmetic:

1. Place the text with an explicit box **`width`** and
   `text_align: "center"` (or `text_align: "right"`).
2. After typography puts (font/size/style/color), read back
   `ExtentX-X` and finish with **`PositionAt`** —
   center: `PositionAt(bx + (bw - (ExtentX-X))/2, y)`;
   right: `PositionAt(bx + bw - (ExtentX-X), y)` for box `[bx, bx+bw]`.
   Residual error is ≤2px; never rely on justification-order tricks.
3. Multiline text justifies per-line within the widest line only
   (justification 1 right-flushes shorter lines, 2 centers them on the
   widest line) — single-line center/right still needs step 2.
4. Always finish typography with `PositionAt(targetX, targetY)` after
   the font puts (a font-size put after `DrawText` shifts Y by −8px at
   14pt). `ExtentX-X` overstates glyph-core width by only ~4px, so
   extent-based centering is accurate to ≤0.5px at the centre.

Authoring rule: give centered/right text a real `width` box and let
`text_align: "center"` / `text_align: "right"` do the centering.
Verify after placement with `inspect_graphics_page` — the rendered
glyph box, not the stored justification, is the truth.

## 5. Dark-theme flat cards & buttons (ADR-0023 Probe 2 — no bevels)

**Ban `effect_3d` Win32 bevels on dark themes.** Probe 2 proved
`effect_3d: raised` adds a 2px pure-white highlight (top/left) and 2px
grey shadow (bottom/right) *outside* the drawn rectangle — bright
classic Win32 chrome on a dark canvas. Dark cards are **flat**:
`SquareV3` fill `#1E293B` + 1px `#334155` border, no `effect_3d`, exact
hairline on the drawn edge.

Native Citect `Button` objects ignore TrueColor face fills at Runtime:
the `PropertiesButtonPutEx` face colour is effectively **write-only**,
so a "dark" native button renders as a glaring light-grey Win32 box on
a `#0F172A` canvas. Compose dark buttons from primitives that *do*
render TrueColor:

**Dark-theme flat button recipe:**

1. Rounded rectangle: `SquareV3` with `fill_color: "#334155"`,
   `line_color: "#475569"`, `corner_radius: 6` (no `effect_3d`).
2. Interactivity on the card itself via touch:
   `touch: { down: { expression: "..." } }` — put the Cicode call or
   expression in `down.expression` (e.g. `Pump01_Start`); add `up` /
   `while_down` only when the action needs them.
3. A centered `Text` label on top: `#F8FAFC`, bold, with
   `text_align: "center"` + explicit box `width` (§4 Probe-1 contract).

Result: a sleek flat dark button matching `#0F172A` / `#1E293B`
exactly, with no grey Win32 chrome.

**When native `Button` is appropriate:** on `isa101_light` (the grey
Win32 face harmonises with `#E5E9EC` cards), when the Template's
standard button behaviour (focus, keyboard activation) is required, or
when the Project's `fonts.DBF` already defines the logical font. Native
buttons must use a logical font from `fonts.DBF` (`SA_Button`) via
`PGBUTTON.DBF` — never an OS face name — or compilation fails (§4,
`scada-bootstrap` §8). Never use native `Button` for dark-theme hero
controls.

## 6. ISA-101 L1–L3 Display Hierarchy & Safe Operator Controls

- **L1 Overview** (plant/area at a glance, `layout_grid` archetype
  `overview`): KPIs, alarm banner, area status. Read-only at a glance —
  navigation drills to L2; no direct equipment commands.
- **L2 Unit** (one unit/area, archetype `unit`): process detail,
  trends, alarms, mode/status. Commands only for routine, reversible,
  single-equipment actions with feedback.
- **L3 Control Faceplate** (archetype `faceplate`): one equipment item,
  full control detail — PV, SP, limits, mode, interlocks, and the
  command buttons.
- **Never single-click `"TOGGLE BURNER"` on an overview** (or anywhere):
  a toggle hides commanded-vs-actual state and makes "turn it off"
  indistinguishable from "turn it on". Critical equipment always uses
  separate **START** and **STOP** commands (two distinct flat buttons,
  never one toggle), a **confirmation dialog/step** before the command
  executes, **Citect privilege level via `access`** (the button is
  disabled below the required privilege), an **interlock/permissive
  indicator** (why START is currently blocked), and
  **commanded-vs-actual feedback** (commanded state text + actual
  running state from the tag, side by side, until they agree).
- A control without feedback is a defect: every START/STOP pair shows
  commanded state, actual state, and the interlock/permissive that
  gates it.

## 7. Page shell checklist

- [ ] `set_page_properties` first: one `theme.json` theme canvas
      (`#0F172A` dark / `#D4D8DC` light), title, 1920x1080 dimensions.
- [ ] 72px Header Bar (`y=24..96`), 56px Footer Bar (`y=1000..1056`),
      body `y=112..984`; cards inside the body from `layout_grid`, on
      the exact 8px grid, 24px margins, 16px gutters.
- [ ] Content spans `x: 24..1896, y: 24..1056` — no 1536x864 dead zone.
- [ ] Every numeric readout: `###.#`-style `display_format` + muted
      unit at 4–8px label→value proximity.
- [ ] Centered/right text: `text_align: "center"` / `"right"` + box
      `width` (bridge `ExtentX-X` + `PositionAt`), never folklore.
- [ ] Dark cards/buttons flat `SquareV3`, **no `effect_3d`** bevels;
      dark controls are flat `SquareV3` + `touch` + centered `Text`.
- [ ] L1–L3 hierarchy respected; critical commands are separate
      START/STOP with confirmation, privilege (`access`), interlock
      indicator, commanded-vs-actual feedback — never a single-click
      TOGGLE.
- [ ] WCAG `>= 4.5:1` text / `>= 3:1` graphics; dark text on
      `#FACC15`/`#F59E0B`, never white on yellow.
- [ ] Zero-overlap holds; QA pass (`visual-qa`) confirms it.
