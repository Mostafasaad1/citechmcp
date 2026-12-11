# 14: Graphics library, Genie probing & page lifecycle

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/14](https://github.com/Mostafasaad1/citechmcp/issues/14)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** Read-side Graphics: list **Graphics Pages** and the graphics library (**Templates**, **Genies**, **Symbols**, Super Genies) across the **Include** chain with source annotation, probe a Genie's exact substitution parameters via never-persisted scratch pages with an in-memory cache, inspect a page's objects by **AN**, and create pages from Templates under strict identity rules.  
**Blocked by:** #4, #6  
**Status:** ready-for-agent

- [x] Page and library listings traverse the chain by default and annotate `source_project`; Super Genies are catalogued as their own kind
- [ ] `inspect_genie` returns exact substitution parameters for `.ctl` Genies; cache is memory-only and invalidated by Project writes, Include changes, and Builder restart (fake-bridge call counts prove reuse and invalidation)
- [x] Probing never persists a scratch page file
- [x] `inspect_graphics_page` returns objects with **AN**, type, and key properties
- [x] `create_graphics_page` fails when the name exists as a PAGES row or `.ctg` file (including orphans), with name matched case-insensitively and canonical casing returned
- [x] Offline fake-bridge tests pass; a live-category smoke probes and creates on a disposable clone
