# CitechMCP V1 Tickets

Mirror of the GitHub sub-issues of [#1 CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1), generated from the published issue bodies. **GitHub Issues is the tracker of record** (see `docs/agents/issue-tracker.md`); keep this folder in sync when ticket text changes there.

Frontier at publication: only #2 is unblocked. After #2, #3 and #4 run in parallel.

| Issue | Ticket | Blocked by |
|---|---|---|
| [#2](https://github.com/Mostafasaad1/citechmcp/issues/2) | [Foundation skeleton & test seams](02-foundation-skeleton.md) | None (can start immediately) |
| [#3](https://github.com/Mostafasaad1/citechmcp/issues/3) | [MCP stdio transport & environment diagnosis](03-mcp-stdio-diagnose.md) | #2 |
| [#4](https://github.com/Mostafasaad1/citechmcp/issues/4) | [Graphics Builder COM spike & bridge skeleton](04-com-spike-bridge.md) | #2 |
| [#5](https://github.com/Mostafasaad1/citechmcp/issues/5) | [DBF engine & generic Topology tools](05-dbf-generic-topology.md) | #2, #3 |
| [#6](https://github.com/Mostafasaad1/citechmcp/issues/6) | [Project lifecycle & Includes](06-project-lifecycle.md) | #5 |
| [#7](https://github.com/Mostafasaad1/citechmcp/issues/7) | [Standalone Topology provisioning](07-standalone-topology.md) | #6 |
| [#8](https://github.com/Mostafasaad1/citechmcp/issues/8) | [Memory/Disk IO Device preset](08-memory-io-preset.md) | #7 |
| [#9](https://github.com/Mostafasaad1/citechmcp/issues/9) | [Modbus TCP & OPC IO presets](09-modbus-opc-presets.md) | #8 |
| [#10](https://github.com/Mostafasaad1/citechmcp/issues/10) | [Variable Tags query, bulk upsert & delete](10-variable-tags.md) | #6, #8 |
| [#11](https://github.com/Mostafasaad1/citechmcp/issues/11) | [Equipment query, bulk upsert & delete](11-equipment.md) | #6 |
| [#12](https://github.com/Mostafasaad1/citechmcp/issues/12) | [Pack & Compile](12-pack-compile.md) | #4, #10 |
| [#13](https://github.com/Mostafasaad1/citechmcp/issues/13) | [Backup lifecycle: list & restore](13-backup-lifecycle.md) | #5 |
| [#14](https://github.com/Mostafasaad1/citechmcp/issues/14) | [Graphics library, Genie probing & page lifecycle](14-graphics-library-pages.md) | #4, #6 |
| [#15](https://github.com/Mostafasaad1/citechmcp/issues/15) | [Graphics mutation & wiring warnings](15-graphics-mutation.md) | #10, #11, #14 |
| [#16](https://github.com/Mostafasaad1/citechmcp/issues/16) | [Preview capture & HMI guidelines resource](16-preview-guidelines.md) | #4, #14 |
| [#17](https://github.com/Mostafasaad1/citechmcp/issues/17) | [Live hardening & V1 done gate](17-live-hardening-done.md) | #9, #12, #13, #15, #16 |
