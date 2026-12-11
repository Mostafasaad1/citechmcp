# 7: Standalone Topology provisioning

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/7](https://github.com/Mostafasaad1/citechmcp/issues/7)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** `provision_standalone_topology` with ensure-semantics on a freshly cloned Project: exactly one **Cluster**, one **Computer**, and one each Alarm/Trend/Report **Server** record (`<Role>Server1`, Primary), reusing identical existing rows, creating missing rows, and failing the whole batch on conflicting values.  
**Blocked by:** #6  
**Status:** ready-for-agent

- [x] On a starter clone that already carries matching rows, the tool reuses them and reports created-vs-reused per record
- [x] Missing rows are created with `dns_name` defaulting to `localhost`; no Board/Port/**IO Device** and no alarm/trend tag configuration is created
- [x] A same-key row with different values fails the whole batch listing the conflict, leaving tables unchanged
- [x] Cluster and Computer names are explicit parameters; the batch runs under the standard write guards
