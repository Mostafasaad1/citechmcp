# 5: DBF engine & generic Topology tools

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/5](https://github.com/Mostafasaad1/citechmcp/issues/5)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** The dBASE III engine and generic Topology tools end-to-end via MCP: `describe_table`, `list_records`, `upsert_record`, and `delete_record` over allow-listed Topology tables on real `.dbf` files, with dynamic headers, ANSI byte-width enforcement, patch upserts, logical deletes, atomic swaps, stale-index invalidation, and the full write-guard chain from the first mutating tool.  
**Blocked by:** #2, #3  
**Status:** ready-for-agent

- [ ] `describe_table` returns the domain table name, real `dbf_file`, and live header fields/widths/types for allow-listed tables only
- [ ] List/upsert/delete round-trip on a temporary fixture Project; persisted bytes match system-ANSI encoding and field overflow fails the operation with no silent truncation
- [ ] Patch semantics hold: omitted fields keep existing values, explicit empty clears, keys match case-insensitively with caller casing stored
- [ ] Pre-existing duplicate keys surface a `duplicate_key` warning on reads and fail writes to that key
- [ ] Logically deleted rows are hidden by default and visible with `include_deleted:true`
- [ ] Every write enforces **Studio Lockout**, **System Project** write-block, per-Project write lock (fail-fast when held), pre-write **Snapshot Backup**, atomic swap, and stale `.ndx` removal
- [ ] Deletes without force list blocking dependents; forced deletes cascade logically over Topology dependents and return the full manifest
