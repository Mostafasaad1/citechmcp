# MCP stdio Transport via ModelContextProtocol.Core 2.4.1 on net48/x86

The stdio MCP transport is hosted by `ModelContextProtocol.Core` 2.4.1 (its `netstandard2.0` asset) from the net48/x86 Server project, using `StdioServerTransport` plus the SDK's low-level `McpServerHandlers` bridged to the single Core `ToolRegistry`. A time-boxed spike proved this route before production code was written: a minimal net48/x86 host referencing the package restored, built with zero errors, and completed a full `initialize` (2024-11-05 echoed) / `tools/list` / `tools/call` / `ping` exchange over stdio with a clean exit 0 on stdin EOF. Tool results use one consistent wire format — the standard `{ok,data,warnings}` / `{ok:false,error:{code,message,details}}` envelope serialized as a single text content block, with `isError:true` on failure and no `structuredContent` — because the Core dispatch boundary is opaque (`IReadOnlyDictionary<string,object>` arguments, object data) and the envelope must survive transport unchanged.

## Considered Options

- **Hand-rolled minimal JSON-RPC subset** (newline-delimited JSON-RPC 2.0 with manual `initialize` negotiation, `tools/*`, `resources/*`, `ping`, and hand-mapped `-32700`/`-32601`/`-32602` errors, parsed with Newtonsoft.Json): Rejected as the primary route because the SDK spike succeeded on net48/x86; hand-rolling would duplicate protocol-version negotiation and framing that the SDK already handles. It remains the documented fallback if a future SDK upgrade breaks net48.
- **Full `ModelContextProtocol` hosting package (DI/`Microsoft.Extensions.Hosting`)**: Rejected because the low-level Core handlers are sufficient to bridge the existing registry, and the hosting abstractions add dependency weight on .NET Framework 4.8 with no benefit for a single-process stdio server.

## Consequences

- Deployment is the x86 executable plus its side-by-side dependency assemblies (the SDK's netstandard2.0 dependency closure, with binding redirects the SDK-style build generates into `CitechMcp.Server.exe.config`); no runtime installation beyond .NET Framework 4.8 is required, and the Core library remains transport-free.
- Protocol-version negotiation is delegated to the SDK: known client versions (2024-11-05 / 2025-03-26 / 2025-06-18) are echoed, and unknown client versions are answered with the SDK's latest supported version (2025-11-25 in 2.4.1) rather than a fixed `2025-06-18` fallback.
- The SDK transport logs and silently drops unparseable input lines instead of emitting a `-32700` parse-error frame; the drop is logged to stderr (SDK logging is bridged into the Core daily logger) and the server keeps serving subsequent frames.
- SDK diagnostics are bridged to the Core logger (`ILoggerFactory` adapter in the Server project) so stderr and the rolling log file remain the only diagnostic channels and stdout carries protocol frames only.
