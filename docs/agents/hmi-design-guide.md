# CitechMCP HMI Design Guide — Pointer (moved to the modular Guide Library)

This file used to hold the whole design guide. It is now a **clean
pointer**: the single source of truth moved to
[`docs/agents/guides/index.md`](guides/index.md), served over MCP as
`citech://guides/hmi-design` ("CitechMCP HMI Design Guide",
`text/markdown`). Do not add prose here — edit the guide under
`docs/agents/guides/` instead, so MCP resources and the repo Skill Packs
(`skills/citech-*/SKILL.md`) can never drift apart.

The modular library (all served as Guide Resources):

- `citech://guides/hmi-design` — thin router/index + quick rules
  (`docs/agents/guides/index.md`, this pointer's target).
- `citech://guides/scada-bootstrap` — Projects, Topology, MODNET30/CDAB,
  tags, alarms, Trend Tags, Cicode, logical fonts, pack/compile.
- `citech://guides/hmi-layout-theme` — true `1920x1080` canvas, ISA-101
  tokens, typography/`AttributeX`, dark flat buttons.
- `citech://guides/pid-graphics` — Symbols, ports/pipes, polygons,
  Symbol Sets, `fill_level`, Z-order, `$ref` batches.
- `citech://guides/instrumentation-trends-alarms` — arc gauges, live
  Trend Objects, sliders, flashing alarm indicators.
- `citech://guides/visual-qa` — `layout_diagnostics`, full preview,
  Builder vs Runtime, the 2-state verification loop.

Per-Project `hmi-guidelines.md` files (resource
`citech://projects/{project_name}/hmi-guidelines`) still override these
built-in guides per Project — see the index for precedence rules.
