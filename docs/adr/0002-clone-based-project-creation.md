# Clone-Based Project Creation over Blank Schema Synthesis

New Citect SCADA 2018 projects are created by cloning an existing Starter Project (either Citect's built-in Starter/Tab_Style/SA project or a user-supplied template `.ctz`/folder) and registering the cloned directory in `master.dbf`, rather than synthesizing 50+ empty `.dbf` files from hardcoded binary schemas in code.

## Considered Options

- **Synthesizing blank `.dbf` tables from hardcoded schemas**: Rejected because Citect SCADA 2018 expects dozens of exact column definitions, lengths, and companion metadata files, and a truly blank project lacks standard `Include` libraries (Templates, Genies, Symbols) needed immediately by Graphics Builder.

## Consequences

- `create_project` depends on a valid local Starter Project or user-supplied template path being discoverable on the host machine.
- Cloned projects inherit clean 2018 `.dbf` headers automatically, reducing schema-drift bugs in the DBF writer.
