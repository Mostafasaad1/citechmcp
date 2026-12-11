# Native DBF Pack, Errlog.dbf Compile Diagnostics, and Property-Dialog Suppression

Three live-hardening verdicts from Ticket #17 (Phases K–M) require concrete corrections to the build and Graphics Builder COM layers:

1. **Native DBF Pack**: `pack_project` compacts logically deleted (`0x2A`) records directly via `DbfTableFile`, writes atomically with external Snapshot Backups, and deletes stale `.ndx` files **of rewritten tables only** (Phase M live correction: deleting every `.ndx` destroyed untouched Builder `pg*.NDX` form indexes and stalled relaunched Builders) — instead of calling `CtDraw32.exe` COM `ProjectPackDatabase()`. In Citect SCADA 2018 R2, launching `CtDraw32.exe` (with or without `/e`) always spawns `CitectIDE.exe`, creating an unsolvable deadlock against **Studio Lockout**.
2. **`Errlog.dbf` Compile Diagnostics**: `GraphicsBuilder.Application.ProjectCompile()` returns `S_OK` on compiler dispatch even when the project fails to compile, and Citect SCADA 2018 R2 renders compile messages in Citect Studio's WPF UI rather than a Win32 `CtDraw32.exe` window. `GraphicsBuilderBridge.ProjectCompile` therefore waits for `CtCmp32.exe` to exit, and `PackCompileService.CompileProject` parses `<ProjectDir>\Errlog.dbf` directly via `ErrlogDbfReader`, setting `success: false` whenever `ERROR` or `FATAL` diagnostics exist.
3. **Suppress New-Object Property Modals**: `GraphicsBuilderBridge` sets `OptionDisplayPropertiesOnNew = false` once per bound Graphics Builder COM session so `DrawRectangle`, `DrawButton`, `DrawEllipse`, and `DrawPipe` draw cleanly without popping blocking property-sheet modals.

## Considered Options

- **Relaxing Studio Lockout for COM `ProjectPackDatabase()`**: Rejected because keeping Pack inside the DBF engine preserves strict Studio Lockout across all table-mutating tools, runs in milliseconds without launching Citect, and is 100% testable offline.
- **UI Automation / Win32 scraping of Citect Studio's Compile Messages grid**: Rejected as brittle compared to reading the compiler's own structured `Errlog.dbf` table.

## Consequences

- `pack_project` works with zero Citect processes running and drops logically deleted rows deterministically.
- `compile_project` surfaces real structured `CompileDiagnostics` and `success: false` whenever Citect's compiler logs errors to `Errlog.dbf`.
- Graphics Builder mutation batches can place all 6 V1 primitives (`line_pipe`, `rectangle`, `ellipse`, `text`, `button`, `number_display`) without modal-dialog interruptions.
