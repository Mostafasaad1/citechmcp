# 2: Foundation skeleton & test seams

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/2](https://github.com/Mostafasaad1/citechmcp/issues/2)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** The prefactoring foundation every later ticket plugs into: a buildable x86 .NET Framework 4.8 solution on this machine, the two edge seams, a single tool registry with in-process dispatch, the standard success/error envelope, and daily rolling logs — proven by one placeholder tool round-tripping through dispatch in tests.  
**Blocked by:** None (can start immediately)  
**Status:** ready-for-agent

- [ ] Solution builds as x86 .NET Framework 4.8 using a provisioned .NET 8 SDK with .NET Framework reference assemblies
- [ ] `ICitectHostEnvironment` and `IGraphicsBuilderBridge` seams exist with fake implementations usable from tests
- [ ] One tool registry (name, schema, handler) is the single source for tool listing metadata and dispatch
- [ ] Success results use `{ok:true, data, warnings[]}` and failures use `{ok:false, error:{code, message, details}}`
- [ ] Diagnostics go to stderr and a daily rolling log file; stdout is reserved for transport framing
- [ ] xUnit suite runs green through the dispatch boundary against the placeholder tool
