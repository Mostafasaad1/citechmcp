# 3: MCP stdio transport & environment diagnosis

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/3](https://github.com/Mostafasaad1/citechmcp/issues/3)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** Real MCP over stdio: a client can initialize, list tools, and call `diagnose_environment`, which reports resolved Citect SCADA 2018 paths with their source tier, whether Citect Studio and Graphics Builder are running, and the available Starter Projects — with no overrides set on this machine's non-standard install.  
**Blocked by:** #2  
**Status:** ready-for-agent

- [x] Stdio hosting proven on .NET Framework 4.8/x86 via SDK-first spike, or the hand-rolled minimal JSON-RPC subset is implemented instead; the verdict is recorded as an ADR/spec amendment
- [x] `initialize`, `tools/list`, `tools/call`, `resources/list`, `resources/read`, and `ping` work over stdio newline-delimited JSON-RPC with stdout carrying only protocol frames
- [x] `diagnose_environment` resolves install, User root, and Starter discovery correctly with source tier (CLI/env/registry/standard) reported per path
- [x] Studio/Builder running states are reported, making clear Studio-only **Studio Lockout** relevance
- [x] Subprocess stdio-framing smoke test passes and an MCP Inspector handshake/list/call/resources check is performed
