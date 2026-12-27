---
name: gravity-dsl
description: >-
  Read and write Gravity DSL (.gravity) source perfectly. Use when authoring,
  editing, reviewing, or generating .gravity files — declaring domain entities
  (identity, relations, properties, lifecycle, events, commands), value types,
  enums, versioning/deprecation, and namespaced annotations — or when you need
  the exact grammar, canonical formatting, or validation rules of the Gravity
  reference compiler.
---

# Gravity DSL — read & write

Gravity DSL is a textual definition language that declares domain entities and
drives multi-target codegen. A `.gravity` file is the single source of truth;
everything downstream (C#, JSON Schema, Postgres DDL, …) is generated from it.
This skill lets you read any `.gravity` file and write byte-perfect, canonically
formatted, compiler-valid source.

The grammar here is transcribed from the reference compiler — the lexer
(`TokenKind.cs`, `Lexer.cs`), the recursive-descent parser (`Parser.cs`), the
canonical serializer (`SourceWriter.cs`), and the validator
(`Validator.cs` / `RuleIds.cs`). When in doubt, those files are authority.

## When you need more detail

- **`reference/grammar.md`** — full EBNF, every token, lexical rules, the `@N`
  version-suffix rules. Read this to parse/understand arbitrary source.
- **`reference/canonical-format.md`** — the exact byte-level formatting the
  compiler's `SourceWriter` produces. Read this when *writing* source so output
  round-trips identically.
- **`reference/validation-rules.md`** — every `LEX`, `PARSE`, and `VAL`
  diagnostic with meaning and severity. Read this to avoid emitting invalid DSL.
- **`examples/`** — complete, valid, canonically-formatted `.gravity` files.

## File structure (top to bottom)

A file is parsed in this order. Every part is optional — even an empty file
parses (it produces a `SourceFile` with no declarations).

```gravity
namespace hr;                      // 0 or 1, must be first if present

import "common/contact.gravity";   // 0 or more, after namespace
import "Employee.gravity";

// then 0 or more top-level declarations: entity | type | enum
type ContactInfo { email: String; phone: String?; }
enum ContractType { CDI, CDD, Freelance, Intern }
entity Employee version 1 { /* ... */ }
```

- `namespace` is a dotted identifier (`a.b.c`), terminated by `;`. At most one,
  and it must precede imports and declarations.
- `import "path";` takes a string literal path; zero or more, before declarations.
- Top-level declarations are `entity`, `type` (value type), and `enum`. They may
  be interleaved in any order. Leading annotations attach to the next declaration.

## Type system

**Primitives** (case-sensitive, exactly these eight):
`String`, `Int`, `Long`, `Decimal`, `Boolean`, `Date`, `DateTime`, `UUID`.

**Modifiers** on a type reference, written as suffixes:

| Suffix | Meaning           | Example        |
|--------|-------------------|----------------|
| `?`    | optional/nullable | `String?`      |
| `[]`   | array             | `Money[]`      |
| `?[]`  | optional + array  | `Money?[]`     |
| `@N`   | version-qualified | `Money@2`      |

- `@N` may appear on any **named** reference (fields, relation targets, `returns`),
  written **before** `?`/`[]` (`Money@2?[]`). It is **rejected** on primitives.
  It is required once the target has several versions (`RES007`); leave it out
  before that.
- `?` and `[]` may be written in either order in source, but canonical form is
  always `?[]`.

**Maps** declare key/value dictionaries: `Map<KeyType, ValueType>` (e.g.
`external_ids: Map<String, String>`). The key must be a non-optional, non-array
scalar primitive (else `VAL031`); the value may be any type, including a nested
`Map`. The map as a whole accepts the `?`/`[]` modifiers (`Map<String, String>?`).
Canonical form puts a single space after the comma. Emits as C#
`ImmutableDictionary<K, V>`, JSON Schema `object` + `additionalProperties`, and
Postgres `JSONB`.

**Value types** group named fields; **enums** list variants:

```gravity
type ContactInfo {
  email:     String;
  phone:     String?;
  preferred: ContactMethod;
}

enum ContactMethod { Email, Phone, None }
```

Both `type` and `enum` may carry an optional `version N` (default `1`).

A field, property or argument may have a default: `currency: String = "EUR";`.
Literals are strings, numbers, booleans, enum values, `null`, `[]` and `{}`
(`VAL038` when it does not fit the type).

## Entity declaration

```gravity
entity TimeEntry version 1 {

  identity id: UUID;                              // REQUIRED — exactly one

  relations {                                     // optional
    employee:  Employee  cardinality one;
    approver:  Employee? cardinality one  semantic approved_by;
  }

  properties {                                    // optional
    date:        Date;
    hours:       Decimal;
    description: String?;
  }

  lifecycle {                                     // optional
    states { Draft, Submitted, Approved; }
    transitions {
      Draft     -> Submitted on Submitted;
      Submitted -> Approved  on Approved;
    }
  }

  events {                                        // optional
    Submitted { submitted_at: DateTime; };
    Approved  { approver_id: UUID; approved_at: DateTime; };
  }

  commands {                                      // optional
    Submit()
      returns SubmissionResult
      with side_effect Submitted;
    Approve(approver_id: UUID)
      returns ApprovalResult
      with side_effect Approved;
  }
}
```

**Section rules**

- `identity <field>: <Type>;` is **required**; exactly one per entity. The type
  should be `UUID` (any other type is a `VAL005` warning, not an error).
- Every other section is optional. A section may appear **at most once**
  (a duplicate is `PARSE002`).
- In **source** the six sections may appear in any order. In **canonical output**
  they are always emitted in this fixed order:
  `identity → relations → properties → lifecycle → events → commands`.
- `relations`: `name: Target[?] cardinality one|many [semantic ident];`
  - `?` + `cardinality many` is forbidden (`VAL010`). Use `cardinality many`
    with no `?` for an empty-collection relation.
  - `[]` is not allowed on a relation target (`PARSE005`) — use `cardinality many`.
- `lifecycle.states { A, B, C; }` — comma-separated identifiers, optional trailing
  `;` before `}`, trailing comma tolerated.
- `lifecycle.transitions { From -> To on Event; }` — every `From`/`To` must be a
  declared state (`VAL001`) and every `Event` must be a declared event (`VAL002`).
- `events`: `Name { field: Type; ... };` — note the **trailing semicolon** after
  the closing brace. Empty payload is written `Name {};`.
- `commands`: `Name(arg: Type, ...) returns ResultType [with side_effect Event];`
  - `with side_effect` is optional: the event the answering system publishes
    because it accepted the command. Leave it out when it publishes none.
  - The `side_effect` event, when stated, must be a declared event (`VAL003`).
  - `returns` names one type, with `@N` when that type has several versions.

## Versioning, migration and the lock

An entity's version is `major.minor` (`version 2` is 2.0). Types and enums have a
major only. Majors coexist in the source, each chained to the previous one:

```gravity
type Money version 2 deprecates version 1 {
  amount: Decimal;
  currency: String = "EUR";
  migrate {
    rename value to amount;
  }
}

entity Employee version 2 deprecates version 1 until "2026-12-31" {
  // ...
  migrate {
    rename pay to salary;          // both ways
    add grade = 1;                 // value when reading an old message
    remove nickname = null;        // value an old reader gets
    change code by hand;           // no derivation: the target supplies code
    rename event Left to Departed { add reason = "none"; }
    command Raise { change returns by hand; }
  }
}
```

- `until` is optional. When written it must be a valid date (`VAL009`), and the
  build fails after it (`VAL030`).
- Every difference between two majors is derived or declared (`VAL020`–`VAL036`).
  Derived: optional or defaulted additions, new events and commands, raised pins.
  A widened type is derived upward only: write `change x down by hand`.
- A new enum value or state goes **last** and names its fallback, in a minor as in a
  major: `Disputed fallback Pending`.
- `gravity.lock`, in the root of the model, holds what was accepted. **Never edit
  it.** After changing a model, choose:

| The change to a **shipped** entity | Do |
| --- | --- |
| Optional or defaulted field, new event or command, new enum value with a fallback | Raise its minor by one, then `gravc lock accept`. For a shared type or enum, raise the minor of every entity that carries it: `gravc check` lists them. |
| Anything else (removal, rename, type, order of enum values or states, default, answer, side effect) | Add a new major beside the old one, leave the old one as it is, pin the references, then `gravc lock accept`. |

  An entity that never shipped takes any change with `gravc lock accept` alone.
  Reordering fields, arguments, events, commands or relations needs nothing, but it
  reorders the parameters of generated C# constructors.
- A changed `migrate` step on a shipped major needs `gravc lock accept` only. Say so to
  the author: it changes how stored messages are read.
- Never run `gravc lock create` because a lock is missing: ask for the old one first. A new
  one forgets what shipped.
- Do not run `gravc lock ship` or `gravc lock retire` unless asked: they belong to the
  release of the model.

## Annotations

Target-specific hints use namespaced annotations. The core grammar stays small;
emitters claim namespaces and validate their own keys.

```gravity
@csharp(summary: "Order aggregate")
entity Order version 1 {
  identity id: UUID;
  properties {
    email: String @json_schema(format: "email") @graphql(searchable: true);
  }
}
```

- Form: `@namespace` or `@namespace.name`, optionally `(key: value, ...)`.
- **Argument keys must be plain identifiers** — reserved words are not allowed.
  `@csharp(namespace: "...")` is a **parse error** because `namespace` is a
  keyword; pick a non-reserved key. Keys `true`/`false` are likewise illegal.
- Values are string, integer, decimal, `true`/`false`, or a bare identifier.
  Duplicate keys in one annotation are `PARSE008`.
- A namespace not claimed by a **registered** emitter is `VAL006`. With the stock
  CLI only `csharp` is registered; `json_schema`, `postgres`, and any other
  namespace require their emitter assembly via `--plugin` (or the matching
  `.gravity.yaml` config). So `@json_schema` above validates only when the
  JSON-Schema emitter is loaded; `@graphql` is purely illustrative — no GraphQL
  emitter ships in this repo, so that namespace would always be `VAL006` here.
- Annotation placement that the parser accepts: **leading** on top-level decls
  (`entity`/`type`/`enum`) and on `relations` entries; **trailing** on
  `properties` entries (after the type, before `;`). Event/command annotations
  are not parsed from source in v1.

## Authoring workflow (how to write perfectly)

1. Decide namespace and imports.
2. Declare shared value types / enums / command-result types first.
3. Declare entities; always start the body with `identity`.
4. Keep section order canonical (see above) so output matches `SourceWriter`.
5. Apply the formatting rules in `reference/canonical-format.md` (4-space indent,
   LF, one blank line between sections, `};` on events, etc.).
6. Run the **pre-flight checklist** in `reference/validation-rules.md` before
   claiming the file is valid.
7. If a real compiler is available, verify with the CLI (e.g.
   `dotnet run --project Gravity.Dsl.Cli -- gen --input <dir> --output <out>`),
   which lexes, parses, resolves, and validates.
