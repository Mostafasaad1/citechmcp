# Builder Project Resolution Is Name-Based: No Open-by-Path Lane

Ticket #17 (live hardening) researched whether Graphics Builder can open a disposable **Project** by path from a temp user root, so the `LiveCitect` suite could drive Builder lanes (`inspect_genie`, page create/mutate/preview, **Pack**, **Compile**) against an isolated temp copy. Verdict: **no such lane exists**; Builder resolves **Projects** by NAME against its own Builder-visible registry, and the bridge accepts that constraint instead of working around it.

## Evidence (static, 2026-12-11; no COM activation against the running user Builder)

- The `CtDraw32.TLB` name segment contains exactly these `Project*` members: `ProjectChange` (an event), `ProjectFirst`, `ProjectFirstInclude`, `ProjectNext`, `ProjectNextInclude`, `ProjectPackDatabase`, `ProjectPackLibraries`, `ProjectSelected`, `ProjectSelect`, `ProjectUpgrade`, `ProjectUpgradeAll`. There is no `ProjectOpen`, `ProjectOpenByPath`, or other path-based open member (the only `*Open*` members in the type library are `PageOpen`/`PageOpenEx`/`PageOpenTemplate`/`AttributePolygonOpen`).
- The Extensibility help (`Bin\Help\Citect SCADA\Content`) documents `ProjectSelect(Project)` as "Selects the passed project as the current project" with `Project: The name of the project`, `ProjectSelected` returning a project name, and `PageOpen(Project, Page)` taking both as names. No `ProjectOpen` help page exists.
- The production bridge launches Builder with a plain `CoCreateInstance(GraphicsBuilder.Application)` (`RawComDispatchInvoker.LaunchApplication`) — no command-line arguments, environment, or `citect.ini` redirection — and `EnsureAttachedOnSta` only ever calls `ProjectSelect(projectName)` on an instance the bridge itself launched (ADR 0007). Builder therefore enumerates **Projects** from its own configuration (`citect.ini` `[CTEDIT] USER=…`, i.e. the real install's `MASTER.DBF` registry on this machine: `D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User`).
- `CITECHMCP_USER_ROOT` (and `--user-root`) redirects only CitechMCP's own resolver; it has no effect on a Builder process Builder launched itself. A **Project** registered only in a temp `MASTER.DBF` copy is invisible to `ProjectSelect`/`PageOpen`/`LibraryObjectPlaceEx` (all name-based), so every Builder-attached lane fails `builder_project_mismatch` against temp isolation.

## Decision

Accept name-based, attach-only Builder resolution as a fixed vendor constraint. The `LiveCitect` suite runs its DBF-side sequence against a temp user root (copied registry + copied real starter, read-only sources), and converts a `builder_project_mismatch` on a Builder step into an explicit skip carrying this blocker instead of failing ambiguously or falling back to registering/creating anything in the real User root. No bridge member is invented, and attach semantics are unchanged (ADR 0007's launched-instance-only `ProjectSelect` rule stands).

## Considered Options

- **Register the temp Project in the real `MASTER.DBF`/User root for the live run**: Rejected — violates the ticket safety boundary (real install read-only; never write the real User root) and risks colliding with the user's live **Project** of the same name.
- **Launch `CtDraw32.exe` with an alternate `citect.ini` or USER root**: No evidenced mechanism — COM activation passes no arguments, and no documented environment/CLI override for Builder's project registry was found in the TLB name segment or Extensibility help. Inventing one would be guessing against a single-instance server holding (potentially) a user's session.
- **Pass a full directory path to `ProjectSelect`**: Rejected as unevidenced — the help contract is a project name resolved through Builder's registry; path acceptance is neither documented nor proven, and silently depending on it would change attach semantics without proof.

## Consequences

- Live proof splits in two: DBF-side steps (create, **Topology**, tags, **Equipment**, delete, library listing) are fully isolatable in a temp root; Builder-attached steps (probe, page authoring, preview, **Pack**, **Compile**) require a Builder-visible disposable **Project**, which today means registering one in the real registry by hand (outside the server's safety envelope) or a future vendor/bridge lane that does not exist in V1.
- Operational requirement for any live run: close Citect Studio (`CitectIDE.exe`) and Graphics Builder (`CtDraw32.exe`) first — COM activation is single-instance (ADR 0007), a running Builder binds to the user's open **Project**, and a running Studio triggers **Studio Lockout**. The `LiveCitect` suite self-skips while either process runs and never terminates a user session.
- If AVEVA ever exposes a path-based open (or a documented Builder user-root override), this ADR should be revisited: the `LiveCitect` Builder test is written to exercise the full sequence unchanged once `ProjectSelect` can resolve the temp project.
