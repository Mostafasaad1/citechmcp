# 9: Modbus TCP & OPC IO presets

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/9](https://github.com/Mostafasaad1/citechmcp/issues/9)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** The remaining `provision_io_device` presets — Modbus TCP and OPC — with fixture-frozen 2018 R2 driver values, so a complete IO Device chain for either driver is one call away while fully-raw invocation continues to serve any other Citect driver.  
**Blocked by:** #8  
**Status:** ready-for-agent

- [ ] Modbus TCP preset creates a Topology-valid Board/Port/**IO Device** chain from researched, fixture-frozen values
- [ ] OPC preset likewise creates a valid chain from researched, fixture-frozen values
- [ ] Raw overrides keep winning over preset values on both presets
- [ ] A fully-raw invocation with no preset works for an unpreset driver
- [ ] Preset values are covered by tests asserting the exact stored fields
