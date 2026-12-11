# 12: Pack & Compile

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/12](https://github.com/Mostafasaad1/citechmcp/issues/12)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** `pack_project` and `compile_project` through Graphics Builder: Pack runs only when explicitly called, Compile packs first only when `pack_first` is explicitly true, a modal watchdog fails fast with dialog text instead of hanging, and Compile Diagnostics come back structured alongside the raw compile text.  
**Blocked by:** #4, #10  
**Status:** ready-for-agent

- [x] `pack_project` physically removes logically deleted rows and rebuilds indexes on a disposable Project; nothing else triggers Pack implicitly
- [x] `compile_project` defaults `pack_first` to false; with true it packs first, and a Pack failure aborts the compile returning Pack diagnostics
- [x] Compile attaches under the same-Project session rule and fails with `builder_modal_dialog` (dialog text in details) when a modal blocks, inside the compile timeout budget
- [x] Diagnostics include table, record, field, code, and message parsed from the compile output, with the raw text always preserved in the result
- [ ] An induced compile error in a fixture Project yields the expected parsed diagnostic; a clean provisioned Project with tags compiles pass
