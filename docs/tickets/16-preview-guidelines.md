# 16: Preview capture & HMI guidelines resource

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/16](https://github.com/Mostafasaad1/citechmcp/issues/16)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** Visual verification: `preview_graphics_page` navigates the attached Builder to the page and returns a captured image (clipboard thumbnail first, cropped full-resolution fallback), and the per-Project `hmi-guidelines` MCP Resource is served from the canonical Project file when present.  
**Blocked by:** #4, #14  
**Status:** ready-for-agent

- [x] Preview navigates within the same-Project Builder session (view change only) and returns MCP image content with correct media type and data
- [ ] When the thumbnail is unavailable or blank, the cropped full-resolution fallback is used; when both are blank the call fails `preview_failed`
- [x] A modal dialog during capture fails fast with `builder_modal_dialog` instead of hanging
- [x] The guidelines resource is `citech://projects/{project_name}/hmi-guidelines` sourced from `<project_dir>/hmi-guidelines.md`
- [x] Absent guidelines file means the resource is not advertised for that Project, with resource listing still succeeding
