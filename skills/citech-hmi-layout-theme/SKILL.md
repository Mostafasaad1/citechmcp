---
name: citech-hmi-layout-theme
description: Lay out and theme a Citect Graphics Page on the true 1920x1080 canvas: 8px/16px grid math, ISA-101 dark/light tokens, typography and AttributeX centering, and the dark-theme flat-button recipe.
---
# HMI Layout & Theme Guide — True 1920x1080 Canvas, ISA-101 Tokens, Typography & Flat Buttons

Served over MCP as `citech://guides/hmi-layout-theme`. Read this before
placing anything on a Graphics Page. Index: `citech://guides/hmi-design`.
Bootstrap first (`citech://guides/scada-bootstrap`), pipe/geometry next
(`citech://guides/pid-graphics`), QA last (`citech://guides/visual-qa`).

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

**Authoring envelope:** place content across
`x: 24..1896, y: 20..1060` (inside the 24px outer margins of §2). Verify
with `inspect_graphics_page` (`page_appearance` width/height +
`layout_diagnostics.canvas_coverage_pct`, see `visual-qa`): a correct
full-screen page reports high coverage with zero out-of-bounds objects.
Only shrink the envelope when the page itself is configured smaller —
never shrink it to `1536x864` out of habit.

## 2. Grid discipline: 8px/16px grid, margins, gutters, bands

- **8px grid, 16px rhythm:** align every card edge, label, and control
  to a shared 8px grid; step major card positions by 16px so edges
  rhyme. Nothing floats off-grid.
- **24px outer margins:** keep all content inside
  `x: 24..1896, y: 20..1060` on a 1920x1080 page (16px is the absolute
  minimum on smaller pages; 24px preferred).
- **16px gutters** between cards (24px for hero KPI cards). Consistent
  gutters read as one system; ragged gutters read as clutter.
- **Fixed bands:** reserve a fixed **header band** (page title + plant
  area + clock/details), a fixed **footer/navigation band**, and let
  content cards live in the **content band** between them. Content
  never intrudes into header or footer. Header/content/footer bands
  make every screen in a Project navigable without re-learning layout.
- **Zero-overlap rule:** background cards, vessels, symbols, pipes,
  readouts and labels never overlap except by deliberate layering
  (label *on* its card, symbol *on* its background panel, pipe behind
  equipment). Overlapping text is the most common agent-authored defect;
  `layout_diagnostics.text_overlaps` (see `visual-qa`) proves it.

## 3. Colour tokens — pick exactly one theme per page

Colour is state, not decoration: if everything is coloured, nothing is
an alarm. Set the theme once with `set_page_properties`
(`background_color` as a TrueColor canvas) and never mix dark cards on a
light canvas or vice versa.

### Dark-Slate Modern SCADA (default for new pages)

| Role | Token |
|---|---|
| Canvas background | `#0F172A` |
| Card / panel fill | `#1E293B` |
| Border / rail / header band | `#334155` |
| Primary text | `#F8FAFC` |
| Muted text / units / labels | `#94A3B8` |

### ISA-101 Light Situational Awareness (light theme / legacy Templates)

| Role | Token |
|---|---|
| Canvas background | `#D4D8DC` |
| Card / panel fill | `#E5E9EC` |
| Border / rail | `#9AA3AB` (neutral grey, matched to Template) |
| Primary text | `#1E293B` |
| Muted text / units / labels | `#5B6770` |

### Semantic Status tokens (both themes)

| State | Token | Use |
|---|---|---|
| Stopped / standby / still | `#64748B` | Equipment at rest — desaturated grey-blue |
| Running / open / healthy | `#22C55E` | Running equipment, open valve, in-limit value |
| Fill / level / flow | `#06B6D4` | Liquid fill level, active flow path |
| Warning | `#F59E0B` | Pre-alarm, deviation approaching limit |
| Alarm (flashing) | `#EF4444` with `#FACC15` flash | Active alarm only — must flash, must be rare |

Status colour belongs on the *equipment state* (Symbol Set frame, fill,
indicator), not on whole cards. Alarm flashing (`#EF4444`/`#FACC15`) is
the only flashing element allowed anywhere.

## 4. Typography hierarchy and `AttributeX` centering

Citect Graphics Builder text is sized in points; hierarchy does the
navigation work a legend cannot. Face: **`Segoe UI`** for `Text`
objects (OS face names are correct on `Text`; they are wrong on native
`Button`, whose font is a logical `fonts.DBF` name — see §5 and
`scada-bootstrap` §8).

- **Page title:** 20-24pt bold, primary text colour, top-left of header.
- **Section / card headers:** 13-14pt bold, primary text colour, card
  top-left. One header per card, sentence case ("Tank 101 Level").
- **KPI values:** 18-22pt bold, centered in their card, numeric. Always
  set an explicit `display_format` using Citect numeric format syntax
  (`###.#` or `####.##`) via the numeric display binding — that is the
  **`###.#` Citect numeric format**, and it must never be replaced by a
  C printf-style decimal format (percent-sign style): Citect's formatter
  does not speak it, and the readout blanks or jitters at Runtime.
- **Units & labels:** 10-11pt, muted colour (`#94A3B8` dark / `#5B6770`
  light), directly beneath or beside the value ("kPa", "%", "m³/h").
  A value without a unit label is a defect.
- Left-align prose/labels, center-align KPI values and card titles;
  never mix alignments inside one card. Bold is for titles and live
  values only — it is not emphasis punctuation.

### Exact `AttributeX` text-centering math

Citect `text_align: "center"` centers text around the object's
**`AttributeX`**, **not** around `x + width/2`. If you place centered
text at the card's geometric centre computed as `x + width/2`, the
rendered text lands half a text-width off and the card looks broken.

Exact rule: for centered text inside a card, set the text object's `x`
to the card centre, i.e. **`x = card_x + card_width / 2`**, with
`text_align: "center"`. The same applies to flat-button labels (§5):
label `x` = button-card centre. Verify after placement with
`inspect_graphics_page` — the Text object's reported centre must equal
the card centre.

## 5. Dark-Theme Flat-Button Recipe

Native Citect `Button` objects ignore TrueColor face fills at Runtime:
the `PropertiesButtonPutEx` face colour is effectively **write-only**,
so a "dark" native button renders as a glaring light-grey Win32 box on
a `#0F172A` canvas — bright, dated, and impossible to theme. Do not
fight it; compose the button from primitives that *do* render TrueColor:

**Flat-button pattern (dark theme, default):**

1. A rounded rectangle card: `SquareV3` primitive with
   `fill_color: "#334155"`, `line_color: "#475569"`, `corner_radius: 6`
   (radius gives the modern flat-button silhouette).
2. Interactivity on the card itself via touch:
   `touch: { down: { expression: "..." } }` — put the Cicode call or
   expression in `down.expression` (e.g. `Pump01_Start`); add `up` /
   `while_down` only when the action needs them.
3. A centered `Text` label on top: `#F8FAFC`, bold, sized to the card,
   placed with the `AttributeX` rule (§4): label `x` =
   `card_x + card_width / 2`, `text_align: "center"`.

Result: a sleek flat dark button that matches the `#0F172A` / `#1E293B`
theme exactly, with no grey Win32 chrome.

**When native `Button` is appropriate:** on light ISA-101 themes (the
grey Win32 face harmonises with `#E5E9EC` cards), when the Template's
standard button behaviour (focus, keyboard activation) is required, or
when the Project's `fonts.DBF` already defines the logical font. Native
buttons must use a logical font from `fonts.DBF` (`SA_Button`) via
`PGBUTTON.DBF` — never an OS face name — or compilation fails (§4,
`scada-bootstrap` §8). Never use native `Button` for dark-theme hero
controls.

## 6. Page shell checklist

- [ ] `set_page_properties` first: TrueColor canvas (`#0F172A` dark /
      `#D4D8DC` light), title, 1920x1080 dimensions.
- [ ] Header band, content band, footer band fixed; cards inside the
      content band on the 8px/16px grid, 24px margins, 16px gutters.
- [ ] Content spans `x: 24..1896, y: 20..1060` — no 1536x864 dead zone.
- [ ] Every numeric readout: `###.#`-style `display_format` + muted unit.
- [ ] Centered text placed by `AttributeX` math, not `x + width/2`.
- [ ] Dark controls are flat `SquareV3` + `touch` + centered `Text`.
- [ ] Zero-overlap holds; QA pass (`visual-qa`) confirms it.
