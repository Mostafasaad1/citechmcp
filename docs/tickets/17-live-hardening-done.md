# 17: Live hardening & V1 done gate

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/17](https://github.com/Mostafasaad1/citechmcp/issues/17)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** The V1 done gate on the canonical machine: a `LiveCitect` end-to-end run against a disposable cloned Project (topology → Memory device → bulk tags/Equipment → Pack → Template page with probed Genie → preview → Compile, plus an induced compile-error diagnostics pass), the full offline suite, and the MCP Inspector check — with every spike verdict folded back into the spec, ADRs, and glossary.  
**Blocked by:** #9, #12, #13, #15, #16  
**Status:** ready-for-agent

- [ ] Live end-to-end succeeds on a disposable clone with no manual Builder interaction, including an induced compile error parsed into the expected structured diagnostic
- [ ] Full offline xUnit suite green, including the subprocess stdio-framing smoke
- [ ] MCP Inspector handshake/list/call/resources check recorded as passing
- [ ] Spike outcomes are reflected in the docs: MCP transport verdict (ADR amendment), COM binding model, `.ctm`/Super Genie verdict and glossary term if proven, `.ctz` clone mechanism, preset values, and per-table identity keys
- [ ] No spec behavior remains unverified by either the offline suite or the live run
