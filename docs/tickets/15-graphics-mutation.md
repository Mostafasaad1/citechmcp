# 15: Graphics mutation & wiring warnings

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/15](https://github.com/Mostafasaad1/citechmcp/issues/15)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** `mutate_graphics_page` end-to-end: place **Genies** (with probed substitutions), **Symbols**, and **Primitives**, set core dynamic properties, and delete objects — as fail-fast operations against a closed allow-list with a pre-batch page backup rolled back on any failure, and tag/**Equipment** references cross-checked as non-blocking warnings.  
**Blocked by:** #10, #11, #14  
**Status:** ready-for-agent

- [ ] Primitives are limited to Line/Pipe, Rectangle, Ellipse, Text, Button, Number/Display; properties to geometry, Color/Fill, Visibility, Display Value, Touch Cicode, Alarm Indicator, and Genie substitutions
- [ ] Unknown operations, primitives, or properties fail pre-validation with zero Builder calls made
- [ ] A mid-batch failure stops execution and restores the page from the pre-batch **Snapshot Backup**, reporting applied-then-rolled-back operations plus the failure diagnostic
- [ ] Successful placement returns the new objects' **AN** handles; a batch-of-one acts as the single-object path
- [ ] Plain unresolved tag/Equipment references produce structured warnings without failing, while valid Cicode expressions and macros are never rejected
- [ ] Super Genie placement works only if the COM spike proved the model; otherwise that kind is rejected at validation
