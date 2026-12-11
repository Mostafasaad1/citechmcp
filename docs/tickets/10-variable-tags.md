# 10: Variable Tags query, bulk upsert & delete

**GitHub:** [https://github.com/Mostafasaad1/citechmcp/issues/10](https://github.com/Mostafasaad1/citechmcp/issues/10)  
**Parent:** [CitechMCP V1 Specification](https://github.com/Mostafasaad1/citechmcp/issues/1) (#1)  
**What to build:** **Variable Tags** end-to-end with domain-shaped rows: filtered query across the **Include** chain with source annotation and duplicate flagging, atomic fail-all bulk upsert with strict referential integrity, and logical deletes — importing hundreds of tags never leaves a half-written table.  
**Blocked by:** #6, #8  
**Status:** ready-for-agent

- [ ] Query filters by name pattern, **IO Device**, **Cluster**, and **Equipment** across Project + Include chain by default, annotating `source_project` per row
- [ ] Same-name rows in multiple chain Projects are all returned flagged `duplicate_in_chain`, never silently shadowed
- [ ] Pagination uses limit (default 500, max 5000) + offset with deterministic name sort, `total_count`, and `truncated`
- [ ] Bulk upsert uses patch semantics and validates every merged row first: type is a valid researched Citect type, **Cluster** and **IO Device** exist in chain, **Equipment** exists when set
- [ ] Duplicate tag names within the batch or against the chain fail the whole batch; a failed batch leaves table bytes unchanged with the pre-write backup present
- [ ] `delete_variable_tags` removes rows logically (all-or-nothing per batch); Graphics references never block
