# 6: Project lifecycle & Includes

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/6](https://github.com/Mostafasaad1/citechmcp/issues/6)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** Project lifecycle end-to-end: discover registered **Projects** with fail-closed **System Project** classification, inspect a Project's recursive **Include** chain with broken links flagged, create a Project by cloning a **Starter Project** (default Tab_Style starter) into the fixed destination with guarded registry registration, and replace a Project's Includes atomically.  
**Blocked by:** #5  
**Status:** ready-for-agent

- [x] `list_projects` marks shipped-name and `*_Include` Projects as system/read-only via the frozen classifier and reports classifier hits
- [x] `inspect_project` returns the recursive Include chain with broken or circular links flagged; the walk never hangs
- [x] `create_project` with no starter named uses the installed default starter, failing with the available-starter list if it is absent; explicit installed or custom `.ctz`/folder starters work
- [x] Destination is always the resolver-derived User-root/Project-name path; duplicate names or paths fail, and a failed registration cleans up the just-cloned directory
- [x] Registration is a guarded DBF write (lockout, backup, atomic swap, invalidation)
- [x] `set_project_includes` replaces the user Include list atomically, rejecting cycles and missing targets; reads still flag pre-existing broken chains
- [ ] A live-category smoke creates a disposable Project on this install
