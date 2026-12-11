# Unified x86 Dual-Engine Architecture (Direct DBF + Graphics Builder COM)

CitechMCP runs as a single 32-bit (`x86`) C# (.NET Framework 4.8) local `stdio` MCP server combining two distinct automation engines: a direct dBASE III `.dbf` read/write engine for Project Engineering tables (`variable.dbf`, `equip.dbf`, `units.dbf`, `ports.dbf`, `boards.dbf`, `clusters.dbf`, `master.dbf`, etc.) and `CtDraw32.exe` COM (`GraphicsBuilder`) strictly for Graphics Page authoring and `ProjectCompile`. Because Citect SCADA 2018 exposes no public COM or REST API for configuration tables, direct `.dbf` editing is the only reliable programmatic write path, while `x86` targeting is mandatory to bind the 32-bit Graphics Builder COM server in-process/out-of-process cleanly.

## Considered Options

- **Two separate MCP servers (e.g., Python DBF server + C# COM server)**: Rejected because splitting project tables and graphics across two processes duplicates project discovery, Include-chain resolution, backup management, and forces the AI client to coordinate state across two servers.
- **UI automation against Citect Studio**: Rejected as brittle, slow, and unsuited for bulk tag/equipment creation.

## Consequences

- CitechMCP must enforce a hard **Studio Lockout** that refuses `.dbf` writes whenever `CitectIDE.exe` is running, because Studio caches tables in memory and can lock or silently overwrite external edits.
- All configuration writes must preserve exact Citect SCADA 2018 dBASE III column headers and field widths.
