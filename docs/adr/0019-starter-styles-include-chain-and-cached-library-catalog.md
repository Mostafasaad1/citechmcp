# Starter Styles, Include-Chain Management, and Cached Library Search

CitechMCP V3 keeps all V1/V2 tools 100% backwards-compatible and avoids duplicating existing V1 surfaces (`inspect_project`, `set_project_includes`, `list_graphics_library`, `inspect_genie`, `create_graphics_page` template validation) while closing the guided authoring and industrial-graphic discovery gaps with a lean **6-tool V3 surface**:

1. **Dynamic Starter Style discovery (`list_starter_styles`)**: Dynamically scans installed `.ctz` starter archives (peeking at `INCLUDE.DBF` in memory via `ZipArchive` without temp extraction) and registered starter folders through `ICitectHostEnvironment`, grouping them into canonical **Starter Styles** (`situational_awareness`, `tab_style`, `classic`, `other`) with `{style, default_starter, starters[], default_includes[], sample_templates[]}` and gracefully omitting any style not installed.
2. **Additive `create_project` & `set_project_includes` upgrades**: `create_project` adds optional `starter_style` (mutually exclusive with existing `starter_name` — passing both fails `validation_failed`) and additive `includes` (appended after the starter's built-in **Includes**, deduplicated and order-preserved via the validated `INCLUDE.DBF` pipeline). Existing `set_project_includes` gains optional `mode: "replace" | "add" | "remove"` (default `"replace"`) instead of adding three separate `list_includes`/`add_include`/`remove_include` tools.
3. **Cached keyword graphics search (`search_graphics_library`)**: Searches **Symbols**, **Genies**, **Super Genies**, and **Templates** (`kind: "template"` eliminates a separate `list_templates` tool) across the full recursive **Include** chain, backed by an in-memory catalog cached per `(project_name, include_chain_fingerprint)`. Returns metadata-only by default (sub-second, zero eager COM probing of hundreds of Genies; `include_preview` opt-in and capped at small limits such as `<= 5`; Genie substitution parameters fetched via `inspect_genie` or only for returned matches).

## Considered Options

- **Add 10 new V3 tools (`list_includes`, `add_include`, `remove_include`, `list_templates`, etc.)**: Rejected because `inspect_project` and `set_project_includes` already provide recursive Include inspection and guarded atomic `INCLUDE.DBF` editing (with registry checks, duplicate/self-include/cycle rejection, **Studio Lockout**, **Runtime Lockout**, **Snapshot Backup**, and `VendorReIndexRunner`), and `search_graphics_library(kind: "template")` covers template search without splitting discovery across overlapping tools.
- **Hardcode machine-specific starter names or break `create_project` defaults**: Rejected because V1/V2 callers depend on `create_project`'s existing default (`Tab_Style_1_HD1080_titlebar`), and installed starter archives vary by workstation/license.
- **Live-scan Graphics Builder COM or eagerly render previews on every search query**: Rejected because enumerating and rendering hundreds of **Symbols**, **Genies**, and **Templates** across `SA_Include` / `Tab_Style_Include` / `Include` via COM is too slow for interactive agent loops.

## Consequences

- Agents can ask the user which **Starter Style** and **Template** to use up front, wire additional **Includes** incrementally without losing starter defaults, and search for real industrial **Symbols** and **Genies** instead of drawing raw **Primitives**.
- Total MCP tool count stays lean (**49 → 55 tools**) with zero redundant tool families.
- A Phase-0 Starter Style & Library Catalog spike (Spike B) on Citect SCADA 2018 R2 is required before implementing `search_graphics_library`, verifying installed **Starter Projects**, transitive `include.dbf` resolution, and whether individual **Genie**/**Symbol**/**Template** names inside `.ctl`/`.ctt`/`.ctm` files can be indexed fast offline vs. requiring a one-time COM warm-up per `(project_name, include_chain_fingerprint)`.

## Phase-0 Spike B Addendum (2026-12-12)

Executed live on the canonical Citect SCADA 2018 R2 machine (`D:\ProgramData\AVEVA\Citect SCADA 2018 R2`, install root `D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2`) from worktree branch `t3/d9ebb2ca` at `76ea472`. Zero production code changed; all DBF/library reads were read-only (`rb` opens), and the two throwaway COM probes (x86 C#, `%TEMP%\opencode\spikeb`, deleted after use) launched `CtDraw32` only to `Quit()` it again (PIDs 14220 and 1968, both verified exited; no `CtDraw32`/`CitectIDE`/`Citect32` running at spike end; pump simulator PID 9904 on `:1504` untouched throughout).

### Starter discovery sources (verified)

`CitectHostEnvironment.DiscoverStarterProjects` candidates, in order: (1) `[CTEDIT]Starter` from `citect.ini` via registry `DefaultINIPath` = `D:\ProgramData\AVEVA\Citect SCADA 2018 R2\Starter` (contains all 7 `.ctz` below); (2) sibling `Starter` folder of the **User** root (same directory here); (3) the data root itself (`D:\ProgramData\AVEVA\Citect SCADA 2018 R2\*.ctz`, non-recursive: 0 files). `[CTEDIT]USER=D:\ProgramData\AVEVA\Citect SCADA 2018 R2\User` holds the installed **Projects** (17 directories incl. `Tab_Style_Include`, `SA_Include`, `SA_Library`, `SA_Controls`, `SxW_Style_Include`, `CSV_Include`, `Library_Controls`, `Library_Equipment`, `Include`, `System`).

### Installed `.ctz` starters, in-memory `INCLUDE.DBF` peek, transitive chains

Every `.ctz` is a ZIP with `include.DBF` (lowercase at archive root) peekable in memory via `ZipArchive` (repo precedent: `ProjectEngineeringService.cs:1479` `ZipFile.OpenRead`) with no temp extraction. `INCLUDE.DBF` schema everywhere: `NAME C(64)`, `COMMENT C(48)`; live (non-deleted) `NAME` rows in stored order are the starter's built-in **Includes**. Transitive resolution = DFS pre-order over installed **Projects**' `INCLUDE.DBF` (same walk as `BuildChain`), visited-set deduped:

| Starter `.ctz` (bytes / zip entries) | Style | `default_includes` (ctz `INCLUDE.DBF`) | Transitive chain (DFS) |
|---|---|---|---|
| `SA_Style_1_MultiRes` (3,983,394 / 334) | `situational_awareness` | `SA_Include, SA_Library, SA_Controls` | `SA_Include, Include, SA_Controls, SA_Library` |
| `Tab_Style_1_HD1080_titlebar` (3,277,713 / 174) | `tab_style` | `Tab_Style_Include` | `Tab_Style_Include, Library_Controls` |
| `Tab_Style_1_SXGA_titlebar` (3,070,070 / 174) | `tab_style` | `Tab_Style_Include` | `Tab_Style_Include, Library_Controls` |
| `Tab_Style_1_WUXGA_titlebar` (3,278,602 / 174) | `tab_style` | `Tab_Style_Include` | `Tab_Style_Include, Library_Controls` |
| `Tab_Style_1_XGA_titlebar` (3,023,800 / 174) | `tab_style` | `Tab_Style_Include` | `Tab_Style_Include, Library_Controls` |
| `SxW_Style_1_HD1080_titlebar` (3,889,049 / 226) | `other` | `SxW_Style_Include, Library_Equipment` | `SxW_Style_Include, Tab_Style_Include, Library_Controls, Library_Equipment` |
| `SxW_Style_1_HD768_titlebar` (3,868,262 / 226) | `other` | `SxW_Style_Include, Library_Equipment` | `SxW_Style_Include, Tab_Style_Include, Library_Controls, Library_Equipment` |

Direct installed-project `INCLUDE.DBF` rows for reference: `Tab_Style_Include→[Library_Controls]`, `SA_Include→[Include, SA_Controls]`, `SA_Library→[SA_Controls]`, `SxW_Style_Include→[Tab_Style_Include, Library_Controls]`, `Library_Equipment→[Library_Controls]`; `CSV_Include`, `Include`, `Library_Controls`, `SA_Controls`, `System` are roots (no rows), no cycles anywhere. **No `classic` starter is installed** (no matching `.ctz`; the `Include` project alone is not a **Starter Project**), so `classic` must be gracefully omitted by `list_starter_styles` on this machine class.

### `.ctt`/`.ctl`/`.ctm` binary directory format (offline-parseable, exact)

All three extensions share one container format, proven across all 186 library files in the 10 system projects:

- **16-byte header**: `09 00 0C 00`, 8 timestamp bytes, `u32` at offset 12 = directory capacity in slots (including empty trailing slots).
- **Directory records**: 42 bytes each from offset 16 — `u16` flags (byte 0: `1` = live slot, `0` = empty; byte 1: exactly one slot per file carries `1`, semantics unproven — ignore), object name 32 bytes CP1252 null-padded at +2 (read to first NUL), `u32` body offset at +34, `u32` body size at +38. Bodies follow the directory (entry 0's body is physically last in several files — never assume directory order = body order; bodies are irrelevant for cataloguing).
- **Live-entry rule**: name non-empty and byte 0 = 1 (they coincide in every file inspected; empty `global.ctl` placeholders are 352 bytes / capacity 8 / 0 live).

Live object totals (10 system projects): `.ctt` 820, `.ctl` 3,271, `.ctm` 610 (4,701 total). Per starter chain: SA = 4,176 (`.ctl` 3,048 / `.ctm` 492 / `.ctt` 636, 193 files), Tab = 192 (27/61/104, 9 files), SxW = 308 (43/105/160, 18 files), `Include` alone = 3,408 (2,689/104/615, 155 files), `CSV_Include` alone = 217. Template names carry `@RES` suffixes including `@-HD1080`, `@-4K`, `@User` forms — the bridge's regex fallback `ExtractTemplatesFromCttBytes` (requires `@(HD1080|…)` with no dash) misses SA names entirely; the directory parse supersedes it.

### `SYMBOL.DBF` is empty on every installed project

Schema: `TYPE C(16), PROJECT C(64), LIBRARY C(254), SYMBOLNAME C(32)` (record length 367). All 17 installed projects (incl. `Example`, `ValveDemoLive`) hold header-only files (162–163 bytes, 0 records), as do all 7 starter `.ctz` archives. Stock `list_graphics_library` symbol entries are therefore always 0 on this machine class; the V3 catalog must source **Symbols** from `.ctl` directories (below), merging any future `SYMBOL.DBF` live rows if they ever appear.

### COM enumeration verdict (live, bind-only, no `ProjectSelect`)

Two throwaway x86 probes against `GraphicsBuilder.Application` (`LibraryFirstObject`/`LibraryNextObject`/`LibraryObjectFirstPropertyEx`, then `Quit()`):

- **Type 1 ("Genie" per help) enumerates only `.ctm` files**, resolved by bare stem ignoring extension: `VALVES→VALVES.CTM` 8/8 exact, `MOTORS→MOTORS.CTM` 10/10, `agitator→AGITATOR.CTM` 2/2, `sa_valve→sa_valve.ctm` 31/31, `sa_trend→sa_trend.ctm` 7/7 (names/order identical to the offline directory). `.ctl`-only stems (`Progress`, `tab_base`, `buttons`) return 0; extension-qualified library names (`VALVES.ctl`) return 0 for every type.
- **Type 2 returns empty everywhere; Type 3 throws `DISP_E_EXCEPTION 0x80020009` everywhere** (independently confirming the live note at `GraphicsBuilderBridge.cs:2717`).
- **`LibraryObjectFirstPropertyEx`**: `.ctm` objects succeed with substitution fields (`Motor_2_east→Tag`, `base_info→Equipment/Prefix`, `valve1_s→Tag`); **14/14 probed `.ctl` objects throw `DISP_E_EXCEPTION`** (`Spinner1_1`, `valve_1_n_g`, `agit_1_Pos1_g`, `pv_128_sym`, `page_footer`, `meo_state2`, `pie0`, `d5`, `xpnormal`, `bar001`, …). Stock `.ctl` objects are therefore **Symbols** (no substitution parameters; consistent with the `LibraryObjectPlaceEx` help example placing `agit_1_Pos1_g` with `GenieOrSymbol=2`), and stock `.ctm` objects are the property-bearing **Super Genies**.
- Timing: Type-1 enumeration per `.ctm` library 0.001–0.027 s typical with a 0.806 s cold-load outlier (`sa_trend` first touch); `FirstPropertyEx` 0.021–0.068 s cold, ~0.001 s steady-state success, 0.000–0.013 s on exceptions.

**Verdict: COM enumeration is rejected as the catalog source** — it cannot reach `.ctl` or `.ctt` names at any speed (Type 2 dead, Type 3 excepting, Type 1 `.ctm`-only), it requires a running Builder, and exhaustive per-object property probing (e.g. ~3,048 SA-chain `.ctl` entries × 1–13 ms ≈ 3–40 s) still yields no symbol/genie names. Offline directory parsing is complete and exact.

### Offline benchmark

Directory-seek parse (read 16-byte header + `capacity×42` directory bytes only, never bodies; Python, best of 3): SA chain **4,176 entries / 193 files in 0.012 s**; Tab chain 192 entries in 0.0006 s; SxW chain 308 in 0.0010 s; `Include` alone 3,408 in 0.0096 s. (Full-file parse including bodies for all 10 projects took 6.17 s — bodies are never needed.) .NET Framework implementation will be at parity or faster; the sub-second metadata-only requirement is comfortably met with zero Builder contact.

### Locks for #38 (`list_starter_styles`, `create_project`, `set_project_includes`)

1. **Grouping rules** (by `.ctz` stem, dynamic scan — no hardcoded paths): `SA_Style_1_*` → `situational_awareness`; `Tab_Style_1_*` → `tab_style`; `SxW_Style_1_*` → `other`; anything else → `other`. A style with no installed `.ctz` is omitted (`classic` omitted here). `default_starter` per style: prefer a `*_HD1080_titlebar*` stem, else name-sorted first (gives `SA_Style_1_MultiRes`, `Tab_Style_1_HD1080_titlebar` — preserving the V1 `create_project` default — and `SxW_Style_1_HD1080_titlebar`).
2. `default_includes[]` = the default starter's ctz `INCLUDE.DBF` live `NAME` rows in stored order (matrix above). `starters[]` = all stems in the style, name-sorted.
3. `sample_templates[]` algorithm: primary `.ctt` = first `.ctt` file in the style's transitive DFS chain (project order, then filename); preferred template = existing `SelectPreferredTemplate` rule (`blank@HD1080` exact → first `blank`/`blank@*` → first `*@HD1080` → first live); sample = preferred first, then remaining live names in directory order, truncated to 5. Expected on this machine: `tab_style` (`tab_style_1.ctt`, 104 live) → `[blank@HD1080, blank@XGA, poppa@XGA, poppa@WUXGA, blank@SXGA]`; `situational_awareness` (`situational_awareness.ctt`, 21 live) → `[blank@-HD1080, faceplateheader@-HD1080, faceplate@-HD1080, information@-HD1080, headerbar@-HD1080]`; `other` (`sxw_style_1.ctt`, 44 live) → `[blank@HD1080, rightpanel@HD1080, file@HD768, poppa@HD1080, blank@HD768]`.
4. `create_project` `starter_style` resolves through this grouping to `default_starter`; passing both `starter_name` and `starter_style` stays `validation_failed`; additive `includes` append after the ctz built-ins, deduped order-preserved (note the SA built-ins already list `SA_Controls`, which transitive resolution also reaches — dedupe must be on the direct list only, chain walk handles the rest). `set_project_includes` `mode` needs no spike-driven change.

### Locks for #39 (`search_graphics_library`)

1. **Catalog source: offline directory parse** (format above) across the full recursive **Include** chain (DFS pre-order, own project first, visited-set — same walk as `BuildChain`), plus `SYMBOL.DBF` live rows merged if present. Zero COM contact for metadata search; `inspect_genie` remains the on-demand arbiter of substitution fields for returned matches only; `include_preview` keeps its capped COM capture lane.
2. **Kind mapping by source-file extension**: `.ctt` → `template`, `.ctm` → `super_genie`, `.ctl` → `symbol`; `SYMBOL.DBF` rows → `symbol`, deduped against `.ctl` entries by `(source_project, library, symbol_name)` case-insensitively when both exist. **`kind: "genie"` is a superset convenience filter matching `super_genie ∪ symbol`** entries (stock property-bearing objects live in `.ctm`; stock `.ctl` are symbols; a custom property-bearing `.ctl` **Genie** is indistinguishable offline, so the genie filter must include the `.ctl` pool) — each entry's own `kind` field always carries its extension truth. Entry schema: `{kind, name, library (file stem), library_file (filename with extension), source_project, search_order}`.
3. **Cache/invalidation**: key `(project_name, include_chain_fingerprint)`; fingerprint = DFS-chain join of per-project stamps `(name|directory|INCLUDE.DBF stamp|SYMBOL.DBF stamp|sorted "file:length:lastWriteTimeUtcTicks" for every .ctt/.ctl/.ctm)`, reusing the existing `FileStamp` pattern (`GraphicsLibraryService`), recomputed by stat-only on every call (file creation/deletion changes the stamp list). No Builder session is ever required to warm or validate the cache.
4. Implementation guidance: replace the bridge's regex `.ctt` fallback (`ExtractTemplatesFromCttBytes`) with directory parsing for template discovery (keep `SelectPreferredTemplate` ordering); V1 `list_graphics_library` output is unchanged (file-level kinds + `SYMBOL.DBF` rows) for backwards compatibility.
