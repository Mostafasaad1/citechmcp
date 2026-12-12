# In-Process 32-Bit CtAPI with Read-Only Default Runtime Write Gate

CitechMCP V2 integrates with a running Citect SCADA **Runtime** (`Citect32.exe`) by P/Invoking 32-bit `ctapi.dll` directly from the existing x86 server process (see ADR-0001), defaulting all **Runtime** tools (`runtime_status`, `runtime_read_tags`, `runtime_capture_screenshot`) to read-only inspection behind an explicit `--allow-runtime-writes` startup flag (the **Runtime Write Gate**). Both `runtime_write_tag` and `runtime_call_cicode` fail closed unless `--allow-runtime-writes` is enabled. On `runtime_start`, CitechMCP runs a read-only `Citect.ini` pre-flight check (never auto-synthesizing multi-server Computer Setup sections), mutating `[CtEdit]Run` only when `switch_active_project: true` is explicitly passed (with a **Snapshot Backup** of `Citect.ini`), and keeps **Studio Lockout** active while **Runtime** is running.

## Considered Options

- **External OPC/Modbus polling only**: Rejected because it cannot read internal memory tags, inspect Runtime status, or execute Cicode diagnostics inside `Citect32.exe`.
- **Separate Runtime helper process**: Rejected because CitechMCP is already a 32-bit x86 process (ADR-0001) and can call 32-bit `ctapi.dll` in-process without adding IPC complexity.
- **Allowing live tag writes or `ctCicode` by default, or silently rewriting `Citect.ini`**: Rejected because an AI agent attached to a shared engineering workstation could toggle live plant equipment, invoke arbitrary Cicode actions, or switch the workstation's active production project unexpectedly.

## Consequences

- Closed-loop agent workflows follow an explicit, safe cycle: `edit → compile → runtime_start → verify → runtime_stop → edit`.
- Any live **Variable Tag** write or `ctCicode` invocation fails closed unless the operator intentionally launches the server with `--allow-runtime-writes`.
- `runtime_stop` stops only a Runtime this server session started; it refuses to terminate a Runtime the user launched themselves.
- A Phase-0 CtAPI spike against a live compiled project (`ValveDemoLive`) is required before implementing Runtime tools to verify `ctapi.dll` load paths, `ctOpen` local-only behavior, `ctCicode` execution, and clean shutdown semantics.
