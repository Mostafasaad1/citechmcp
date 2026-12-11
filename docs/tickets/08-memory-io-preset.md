# 8: Memory/Disk IO Device preset

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/8](https://github.com/Mostafasaad1/citechmcp/issues/8)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** `provision_io_device` with the Memory/Disk preset: one call wires a valid **Board**, **Port**, and **IO Device** chain on a named **Computer** using driver values researched from the installed Citect SCADA 2018 R2 definitions and frozen as fixtures, so agents can immediately point **Variable Tags** at it.  
**Blocked by:** #7  
**Status:** ready-for-agent

- [x] Board, Port, and IO Device names are explicit parameters; missing required names fail validation listing what is missing
- [x] Preset field values match the researched 2018 R2 driver definitions captured as versioned fixtures
- [x] Raw override parameters (driver/protocol/special options/address) win over preset values
- [x] Existing identical Board/Port rows are reused; conflicting same-name rows fail the batch
- [x] The result returns the created/reused chain references a Variable Tag needs
