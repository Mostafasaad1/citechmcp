# Generic Topology Record Tools with a Frozen Table Allow-List

Topology tables (Cluster, Computer, Board, Port, IO Device, and the Alarm/Trend/Report Server records) are exposed to agents through generic list/upsert/delete tools parameterized by table name, bounded by a frozen allow-list and a `describe_table` schema tool, while Variable Tags, Equipment, Graphics, Build, and Backup operations remain specialized tools. Topology records are small, structurally uniform DBF rows whose per-table differences are validation rules the engine enforces internally, so generic tools satisfy granular individual-record management (story 10) without multiplying tool count or freezing a separate tool signature per table.

## Considered Options

- **Per-entity specialized tools for every table**: Rejected because five-plus Topology entities times CRUD operations would blow past the coarse-grained tool budget and duplicate identical validate/backup/swap plumbing per tool.
- **One generic record toolset for everything, including Variable Tags and Equipment**: Rejected because tags and equipment need domain-shaped bulk semantics — fail-all atomic batches, hierarchy handling, and rich filters — that raw table records do not express.

## Consequences

- Variable Tag and Equipment writes never go through the generic upsert; they use the specialized bulk tools only.
- The Topology table allow-list is frozen for V1; adding a table to it is a deliberate architecture change, not a config tweak.
