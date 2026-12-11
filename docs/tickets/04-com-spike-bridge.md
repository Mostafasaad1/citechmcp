# 4: Graphics Builder COM spike & bridge skeleton

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/4](https://github.com/Mostafasaad1/citechmcp/issues/4)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** Spike evidence for the Graphics Builder COM model, plus a bridge skeleton that attaches to a running Builder on the same **Project**, opens a disposable page without persisting it, enumerates objects by **AN**, places one **Genie** on the scratch page, and compiles a tiny Project capturing raw diagnostics text. No graphics tools are exposed yet.  
**Blocked by:** #2  
**Status:** ready-for-agent

- [x] Attach verifies the open Project; a mismatched Project fails fast with `builder_project_mismatch`
- [ ] Scratch-page probing leaves no persisted page file in the Project (directory listing before/after identical)
- [x] Page objects are enumerable with stable **AN** handles suitable for stateless edits
- [ ] Tiny Project compile returns pass/fail and identifies the raw text source that structured **Compile Diagnostics** will parse
- [x] `.ctm` file class is determined and the Super Genie placement verdict (in or out of V1) is recorded, with a **Super Genie** glossary draft if the class is proven
- [x] Late-bound IDispatch is proven sufficient, or the early-bound fallback is triggered and recorded; all bridge calls run on a single STA thread
