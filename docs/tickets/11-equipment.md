# 11: Equipment query, bulk upsert & delete

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/11](https://github.com/Mostafasaad1/citechmcp/issues/11)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** Hierarchical **Equipment** end-to-end: query across the **Include** chain, atomic fail-all bulk upsert of dotted hierarchy records whose parents may be satisfied in-batch, in-Project, or in-chain, and dependent-blocking deletes with recursive forced cascade — so **Variable Tags** can link cleanly via equipment and item.  
**Blocked by:** #6  
**Status:** ready-for-agent

- [x] Query filters by name pattern and **Cluster** across the chain by default, with `source_project`, limit/offset pagination, `total_count`, and `truncated` like tag queries
- [x] Bulk upsert is domain-shaped, patch-semantics, and fail-all; parent prefixes of dotted names may come from the same batch regardless of row order
- [x] A non-empty `type` must exist in `EQTYPE` across the chain (existence only); empty type is allowed; **Cluster** must exist
- [x] `delete_equipment` without force is blocked by child Equipment or linked Variable Tags and returns the dependent list
- [x] Forced delete cascades logically over the Equipment subtree and linked tags, returning the full affected manifest under one all-or-nothing batch
