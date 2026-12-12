# Graphics Full-Resolution Capture and Multi-File Page Lifecycle

CitechMCP V2 extends `preview_graphics_page` with a `mode: "full"` lane that captures the `CtDraw32.exe` client area via Win32 (`PrintWindow` / GDI) and automatically falls back to the V1 `200×110` COM thumbnail whenever the window is minimized, offscreen, or headless. **Graphics Page** lifecycle operations (`delete_graphics_page`, `copy_graphics_page` — same-**Project** scope in V2 — and `overwrite: true` on `create_graphics_page`) prefer Graphics Builder COM methods (verified in the Phase-0 COM spike), fall back to coordinated multi-file (`.ctg`/`.ctf`/`.rdb`) + `pages.dbf` + `VendorReIndexRunner` updates only where COM lacks a method, and always take a **Snapshot Backup** of both the page files and `pages.dbf` before mutating.

## Considered Options

- **Keep `200×110` COM thumbnail only**: Rejected because dense HMI screens and text labels are unreadable at `200×110`, forcing agents to verify layouts blind.
- **Direct file deletion/copy of `.ctg` without `pages.dbf` coordination**: Rejected because Citect **Graphics Pages** span `.ctg`, `.ctf`, `.rdb`, and `pages.dbf`; partial file mutations corrupt Graphics Builder's page catalog and indexes.

## Consequences

- Agents gain readable full-resolution visual feedback during screen authoring while keeping a reliable headless fallback.
- A Phase-0 Graphics COM spike is required before implementation to verify `inspect_graphics_page` property read-back (geometry, text, animation bindings), `PrintWindow` capture reliability, COM page lifecycle methods, and **Super Genie** (`.ctm`) placement viability.
