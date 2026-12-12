# Consolidated V2 DBF Surfaces and File-Level Cicode Authoring

CitechMCP V2 exposes Alarms (`digalm.dbf`, `anaalm.dbf`, `advalm.dbf`, `category.DBF`) and Trends (`trend.dbf`) through lean, domain-grouped tools (`list_alarms`, `bulk_upsert_alarms`, `delete_alarms`, `list_alarm_categories`, `upsert_alarm_categories`, `list_trends`, `bulk_upsert_trends`, `delete_trends`) reusing the V1 atomic DBF staging, **Snapshot Backup**, **Studio Lockout**, and `VendorReIndexRunner` pipeline, while exposing **Cicode Files** (`.ci`) via file-level CRUD (`list`, `read`, `write`, `delete`) that delegates syntax and semantic validation to `CtCmp32.exe` via `compile_project`.

## Considered Options

- **Per-table CRUD tools for every alarm subtype**: Rejected because adding 12+ alarm/trend tools on top of V1's 28 tools bloats the MCP tool catalog and degrades LLM tool selection.
- **In-process Cicode AST parser and function-level patcher**: Rejected because Cicode's grammar and built-in function catalog are Citect-version-specific, making a custom parser brittle compared to `CtCmp32.exe` itself.
- **Strict Variable Tag rejection on `trend.dbf` `EXPR`**: Rejected because `EXPR` legitimately holds Cicode expressions (e.g., `Valve_Temp * 1.8 + 32`); only plain-identifier `EXPR` values are strictly validated against `variable.dbf`.

## Consequences

- V1 tool schemas remain 100% backwards-compatible (strictly additive tools and optional fields).
- Alarm and Trend writes inherit V1's full referential integrity (`Cluster` and `Variable Tag` checks) and index consistency guarantees.
- `compile_project` diagnostic parsing must cleanly surface `.ci` file names and line numbers from `Errlog.dbf` so agents can iterate on Cicode errors directly.
