# Strict DBF Referential Integrity vs. Non-Blocking Graphics Expression Checks

Project Engineering DBF writes enforce strict pre-write referential integrity (rejecting tags or equipment whose Cluster, IO Device, data type, or parent reference is missing from the Project and its Include chain), whereas Graphics Builder wiring tools cross-check tag and equipment references against the live DBF cache and emit non-blocking warnings rather than failing.

## Considered Options

- **Strict rejection on Graphics Builder bindings**: Rejected because Graphics Builder animation properties and Genie substitutions legitimately contain Cicode expressions, function calls, literals, and runtime macros (e.g., `BitAnd(Status, 4)` or `?1?`) that are not plain Variable Tag names.

## Consequences

- Agents receive immediate typos/missing-tag warnings when wiring pages without breaking valid Cicode expressions or Super Genie substitutions.
- All tool calls require an explicit `project_name` parameter so DBF validation and Graphics Builder targeting never drift out of sync via hidden mutable session state.
