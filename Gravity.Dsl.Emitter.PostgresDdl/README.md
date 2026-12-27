# Gravity.Dsl.Emitter.PostgresDdl

PostgreSQL DDL reference emitter for the Gravity DSL.

It produces two coordinated artifact sets per `.gravity` source:

- **`schema/`** — idempotent baseline DDL: one file per entity (carrying its
  `CREATE TABLE IF NOT EXISTS`, lifecycle-state enum, foreign-key constraints,
  and btree / GIN indexes), one file per namespace-scope value type (composite
  `CREATE TYPE`), one file per namespace-scope enum (`CREATE TYPE … AS ENUM`).
  Every block is wrapped in the appropriate idempotency envelope so re-applying
  the script is a no-op.
- **`migrations/`** — a per-entity-version migration ledger: `V1__<Entity>.sql`
  creates the objects of major 1, `V2__<Entity>.sql` those of major 2, and so on.
  Majors live side by side (`invoice_v1`, `invoice_v2`), each foreign key pointing
  at the major the relation pins. Moving rows from one to the other is not
  generated: it follows the `migrate` block of the model, parts of which only the
  application can supply. A minor change alters the major's own `CREATE TABLE`;
  applying it to a table that already exists is up to you.

Relations emit foreign-key columns: cardinality-one → `<relation>_id UUID
REFERENCES …` plus a btree index; cardinality-many → `<relation>_ids UUID[]`
plus a GIN index, matching the dominant query plans each cardinality
participates in.

The target PostgreSQL schema is configurable (`schema: public` by default).

Consumed alongside `Gravity.Dsl.MsBuild` via the same two-package
`<PackageReference>` layout the JSON Schema emitter documents:

```xml
<PackageReference Include="Gravity.Dsl.MsBuild"            Version="..." />
<PackageReference Include="Gravity.Dsl.Emitter.PostgresDdl" Version="..." />
```

PostgreSQL 14+ is the dialect floor. See
`specs/006-phase-5-postgres-ddl-emitter/spec.md` for the locked contract.
