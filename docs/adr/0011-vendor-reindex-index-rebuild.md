# Vendor ReIndex.exe Rebuilds Indexes After Native Pack

Native `pack_project` (ADR 0010) compacts `.dbf` tables without Citect, but deleting stale `.ndx` files (ADR 0003) leaves projects the compiler rejects with `F4019 File not indexed`, and nothing in-session rebuilds indexes. Pack therefore invokes the vendor `Bin\ReIndex.exe <iniPath> <dbfFullPath> <keyColumn>` once per rewritten or missing-index table (live-proved on this install: exit 0 prints `result: 0` and recreates the sibling `.ndx` without touching DBF bytes; unknown key column exits 5; the vendor indexer keys `equip` on `CLUSTER`, not `NAME` — exit 9 vs 0), behind a Core seam (`IProjectIndexRebuilder`) with the Server-side process runner; rebuild failures are pack warnings, never pack errors, and surface downstream as structured `F4019` diagnostics if still missing.

## Considered Options

- **COM `ProjectPackDatabase` for index rebuild**: Rejected — the Studio-embedded Builder session it requires is exactly the lockout catch-22 ADR 0010 removed (standalone `CtDraw32` spawns its Studio companion, whose presence trips Studio Lockout, and closing Studio kills the Builder child).
- **Hand-written Clipper `.ndx` writer**: Rejected for now — unproven format/key discovery effort against a working vendor tool that already speaks the project's own index definitions.
- **Delete indexes and record the limitation**: Rejected — every Core-written project then fails compile at `F4019` before any real diagnostic, making `compile_project` useless on agent-built projects.

## Consequences

- `pack_project` results gain `indexes_rebuilt` / `indexes_rebuilt_count`; vendors exe resolution goes through the host environment's install root (`Bin\ReIndex.exe`), and `citect.ini` through the registry `DefaultINIPath` with a sibling-`Config` fallback.
- `compile_project` without a prior pack can still report `F4019` on projects whose indexes Core writes deleted — the structured Errlog diagnostic (ADR 0010) names the missing index instead of failing silently.
- The `equip` index is built on `CLUSTER` per the vendor indexer, which may differ from the identity contract used for record matching (`NAME`) — index presence, not key semantics, is what the compiler gates on.
