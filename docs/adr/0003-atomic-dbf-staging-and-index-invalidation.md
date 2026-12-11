# Atomic DBF Staging, External Backups, and Index Invalidation

Every mutating `.dbf` operation validates the entire batch in memory first, snapshots affected `.dbf` files to timestamped backups under `%LOCALAPPDATA%\CitechMcp\backups\<project>\` (outside the Citect project directory), writes via atomic temp-file swap, and deletes stale `.ndx` index files for modified tables so Citect rebuilds clean indexes on Pack or Compile.

## Considered Options

- **In-place row-by-row `.dbf` updates with backups inside the project folder**: Rejected because partial batch failures corrupt project state, backups inside the project directory pollute `.ctz` archives and Studio listings, and mutating `.dbf` files without clearing `.ndx` files causes stale-index lookup failures in Citect Studio and the compiler.

## Consequences

- Deleting `.ndx` files means the next Pack or Compile rebuilds indexes automatically; read paths in CitechMCP scan `.dbf` files directly and never depend on `.ndx` files.
- Every mutating table write is reversible via `restore_project_backup`.
