# MCP Client Setup — CitechMCP

CitechMCP is a single 32-bit (x86) .NET Framework 4.8 executable speaking MCP over **stdio**. Any stdio MCP client (Claude Desktop, Cursor, VS Code, or a hand-rolled JSON-RPC driver such as `examples/bool-demo/drive_mcp.py`) can use it: the client launches the exe, the exe discovers the local Citect SCADA 2018 installation by itself (CLI override > env override > registry > standard paths), and all diagnostics go to stderr / rolling log files so stdout stays pure protocol frames.

## Build (once, on the workstation)

```powershell
dotnet build src\CitechMcp.Server\CitechMcp.Server.csproj -c Release -p:Platform=x86
```

Verified output path used below (`bin\x86\Release\net48` — note the platform segment):

```
D:\CitechMcp_project_\src\CitechMcp.Server\bin\x86\Release\net48\CitechMcp.Server.exe
```

> Copy-paste configs use the absolute path for **this** workstation. On another machine, replace `D:\CitechMcp_project_` with that machine's repo root. Optional server args: `--citect-home <path>`, `--user-root <path>` (also available as env vars `CITECHMCP_CITECT_HOME` / `CITECHMCP_USER_ROOT`).

## Claude Desktop (`claude_desktop_config.json`)

```json
{
  "mcpServers": {
    "CitechMCP": {
      "command": "D:\\CitechMcp_project_\\src\\CitechMcp.Server\\bin\\x86\\Release\\net48\\CitechMcp.Server.exe",
      "args": []
    }
  }
}
```

## Cursor (`.cursor/mcp.json`)

```json
{
  "mcpServers": {
    "CitechMCP": {
      "command": "D:\\CitechMcp_project_\\src\\CitechMcp.Server\\bin\\x86\\Release\\net48\\CitechMcp.Server.exe",
      "args": []
    }
  }
}
```

## VS Code (`.vscode/mcp.json`)

```json
{
  "servers": {
    "CitechMCP": {
      "type": "stdio",
      "command": "D:\\CitechMcp_project_\\src\\CitechMcp.Server\\bin\\x86\\Release\\net48\\CitechMcp.Server.exe",
      "args": []
    }
  }
}
```

## Smoke test (first prompt to the agent)

```
Use the CitechMCP server: call diagnose_environment, then list_projects.
Confirm the Citect SCADA 2018 R2 paths resolve via the registry tier and note studio_lockout_active.
Then run query_variable_tags for project BoolDemoLive and inspect_graphics_page for page BoolDemo.
Report the tag names/addresses and the graphics objects (AN + class) you find.
```

Expected: `diagnose_environment` reports version `8.20.0000` with paths resolved from the registry tier on a standard install; the demo project from `examples/bool-demo/` answers with its three tags and 7 graphics objects.

## Studio Lockout rule (important)

- **DBF writes and `pack_project` require Citect Studio (`CitectIDE.exe`) closed.** If Studio is running, those calls fail fast with `studio_lockout` — by design, because Studio caches configuration tables in memory and could silently overwrite external edits. Close Studio and retry; the server never kills Studio or Graphics Builder for you.
- **Graphics Builder (`CtDraw32.exe`) may stay open** — graphics tools attach to the running Builder when it has the target project selected, and never terminate it.
- `compile_project` itself does not require Studio to be closed (compile alongside Studio is the normal Citect workflow); only its `pack_first` phase and standalone `pack_project` are lockout-guarded.
- Every Core DBF write rebuilds the affected table's `.ndx` index immediately (vendor `ReIndex.exe`), so a normal sequence — write tags, build graphics, compile — needs no separate pack step before compiling.

## Troubleshooting

- Server exits instantly: confirm the path is the **x86 Release** exe above (not `bin\Release` without the platform segment) and that .NET Framework 4.8 is installed.
- No diagnostics on stdout?: by design — stdout is protocol-only. Check `%LOCALAPPDATA%\CitechMcp\logs\citechmcp-YYYYMMDD.log` and stderr.
- Paths resolve to the wrong install: pass `--citect-home` / `--user-root` in the client config `args`, or set `CITECHMCP_CITECT_HOME` / `CITECHMCP_USER_ROOT` in the client env block.
