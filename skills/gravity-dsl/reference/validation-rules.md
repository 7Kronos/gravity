# Gravity DSL — diagnostics & validation rules

The compiler runs in stages: **lex → parse → resolve → validate**. Each stage can
emit diagnostics with a stable rule id, a `path:line:col` span, and a severity
(`Error` blocks compilation; `Warning` does not). Catalog transcribed from
`Lexer.cs`, `Parser.cs`, `Validation/RuleIds.cs`, and `Validation/Validator.cs`.

## Lexical (`LEX`)

| Id     | Severity | Meaning |
|--------|----------|---------|
| LEX001 | Error    | Unexpected character, unterminated string literal, or unterminated block comment. |
| LEX002 | Error    | Unknown string escape sequence (only `\"` `\\` `\n` `\t` `\r` are valid). |

## Parse (`PARSE`)

| Id      | Severity | Meaning |
|---------|----------|---------|
| PARSE000 | Error | Expected a specific token but got another (generic "expected X but got Y"). |
| PARSE001 | Error | Expected `entity`, `type`, or `enum` at top level. |
| PARSE002 | Error | Duplicate section (`identity`/`relations`/`properties`/`lifecycle`/`events`/`commands`) in one entity. |
| PARSE003 | Error | Unexpected token in entity body; expected a section keyword or `}`. |
| PARSE004 | Error | Entity is missing its required `identity` section. |
| PARSE005 | Error | Relation target used `[]`; use `cardinality many` instead. |
| PARSE006 | Error | `cardinality` value is not `one` or `many`. |
| PARSE007 | Error | Expected `states` or `transitions` inside a `lifecycle` body. |
| PARSE008 | Error | Duplicate annotation argument key. |
| PARSE009 | Error | Expected an annotation value (string, integer, decimal, bool, or identifier). |
| PARSE010 | Error | Maximum nesting depth exceeded. |
| PARSE020 | Error | Bad `version` / `@N` suffix: not a positive integer, leading zero, whitespace after `@`, on a primitive, or a minor where only a major is allowed (type, enum, `deprecates`, reference). |
| PARSE021 | Error | Annotation integer value out of `Int64` range. |
| PARSE022 | Error | Malformed `migrate` step. |

## Name resolution (`RES`)

| Id     | Severity | Meaning |
|--------|----------|---------|
| RES001 | Error    | Circular import. |
| RES002 | Error    | An import that cannot be resolved. |
| RES003 | Error    | A name, or the version of it a reference pins, is not declared in scope. |
| RES004 | Error    | A declaration appears twice, or two of its versions are not joined by `deprecates`. |
| RES005 | Error    | A name imported from two files. |
| RES006 | Error    | An import outside the input root. |
| RES007 | Error    | A reference without `@N` to a declaration that has several versions. |
| RES008 | Error    | Two members of one kind under one name (fields, values, states, events, commands). |

## Semantic validation (`VAL`)

### Phase 0–3 rules

| Id     | Severity | Meaning |
|--------|----------|---------|
| VAL001 | Error    | A `transitions` entry names a `From`/`To` state not declared in `states {}`. |
| VAL002 | Error    | A transition's `on` event is not declared in `events {}`. |
| VAL003 | Error    | A command's `side_effect` event is not declared in `events {}`. |
| VAL004 | Warning  | A declared state (other than the first) has no incoming transition. |
| VAL005 | Warning  | The `identity` field type is not `UUID` (UUID recommended). |
| VAL006 | Error    | Annotation namespace is not claimed by any registered emitter. |
| VAL009 | Error    | A `deprecates ... until` date that was written is not a well-formed / valid `YYYY-MM-DD`. |
| VAL010 | Error    | A relation combines `?` (optional) with `cardinality many`. |
| VAL031 | Error    | A `Map<K, V>` key type is not a non-optional, non-array scalar primitive. |

> `VAL007` (a namespace claimed by two emitters) is enforced by the emitter host,
> not the core validator.

### Phase 8 — additive-only / breaking-change rules

These compare a higher major against the one it `deprecates`, once the steps of its
`migrate` block are applied: what they report is **undeclared**. The lock (`LOCK005`)
uses the same rules for an edit in place.

| Id     | Severity | Meaning |
|--------|----------|---------|
| VAL020 | Error    | Field removed (entity property, value-type field, or event payload field), or another field became the identity. |
| VAL021 | Error    | Type narrowed on a surviving field (e.g. `Long`→`Int`, optional lost, array lost, `DateTime`→`Date`). |
| VAL022 | Error    | A lifecycle state was removed. |
| VAL023 | Error    | A command was removed. |
| VAL024 | Error    | An event was removed. |
| VAL025 | Warning  | A lifecycle transition was removed. |
| VAL026 | Error    | A command argument change is breaking (added required arg, narrowed arg type). |
| VAL027 | Error    | The `deprecates` chain is broken (a skipped link). |
| VAL028 | Error    | `deprecates` names a version that does not exist. |
| VAL029 | Error    | `deprecates` references itself / a forward version. |
| VAL030 | Error    | The deprecation window has expired (the `until` date is in the past). Never without a date. |
| VAL032 | Error    | A required field, or a required single relation, was added without a default. |
| VAL033 | Error    | The type of a surviving field changed without being narrowed, a wider one included. |
| VAL034 | Error    | An enum value was removed. |
| VAL035 | Error    | An enum value or a state was added without a `fallback`. |
| VAL036 | Error    | The answer or the side effect of a command changed. |
| VAL037 | Error    | A `migrate` step names nothing, contradicts another, or describes no difference; or the block has no `deprecates`. |
| VAL038 | Error    | A literal is not a value of its type (default, `add`, `remove`). |
| VAL039 | Error    | A `fallback` names an undeclared value, itself, or leads to nothing the older major knows. |
| VAL040 | Error    | A difference no other rule names: a changed default or fallback, another order of enum values or states. Reported in place only. |

## Lock file (`LOCK`)

`gravity.lock` holds the accepted contracts of the model. Each message names the
command or the edit that settles it.

| Id      | Severity | Meaning |
|---------|----------|---------|
| LOCK001 | Error | There is no lock file, or more than one. If the model ever had one, restore it from version control or move it to the place the message names. `gravc lock create --input <dir>` is for a model that never had any. |
| LOCK002 | Error | The lock file cannot be read, or a merge or an edit altered a shipped shape. Keep each contract from the side that shipped it. |
| LOCK003 | Error | The lock file has a format this `gravc` does not know. |
| LOCK004 | Error | An acceptable change, or a changed `migrate` step, is not accepted yet: `gravc lock accept`. |
| LOCK005 | Error | A major change to a shipped version, or a version number used a second time: put it back, or declare the next major. |
| LOCK006 | Error | The minor in the source is not the one the change calls for. |
| LOCK007 | Error | A version in the lock is gone from the source: put it back, `accept` if it never shipped, `retire` if it did. |
| LOCK008 | Error | `check --shipped` only: an accepted version was never shipped. |

The C# emitter adds `CSE001` (error): two declarations would generate one C# name,
such as a declared `MoneyV2` beside `Money` version 2.

## Pre-flight checklist (run before claiming a `.gravity` file is valid)

**Structure**
- [ ] At most one `namespace`, first if present; `import`s before declarations.
- [ ] Every `entity` has exactly one `identity` section.
- [ ] No section repeated within an entity.
- [ ] Identity type is `UUID` (else accept the `VAL005` warning consciously).

**Types**
- [ ] Every primitive is one of the eight exact spellings.
- [ ] `@N` only on named refs, adjacent to `@`, no leading zero, before `?`/`[]`.
- [ ] No `@N` on primitives.
- [ ] Every reference to a declaration with several versions has its `@N`.
- [ ] No `[]` on a relation target; no `?` + `cardinality many`.

**Lifecycle**
- [ ] Every transition `From`/`To` is a declared state.
- [ ] Every transition `on` event is a declared event.
- [ ] Every command `side_effect` that is stated is a declared event.
- [ ] Every reachable state has an incoming transition (else `VAL004` warning).

**Syntax punctuation**
- [ ] Each event is `Name { ... };` — trailing `;` after `}` (or `Name {};`).
- [ ] Command args have no trailing `;`; the command ends `... side_effect E;`, or
      `... returns R;` when it has none.
- [ ] Fields and the state list end with `;`.

**Annotations**
- [ ] Namespaces are claimed by an emitter; no duplicate argument keys.

**Versioning**
- [ ] A major change is a new major, chained with `deprecates version M`, with a
      `migrate` step for every difference that is not derived.
- [ ] An `until` date, if written, is valid and in the future.
- [ ] A minor change to a shipped entity raises its minor by one, and so does a
      minor change to a type or enum for **every** entity that carries it.
- [ ] New enum values and states come last and have a `fallback`.
- [ ] `gravity.lock` was updated by `gravc lock accept`, never by hand.

**Formatting** (see `canonical-format.md`)
- [ ] 4-space indent, LF, one blank line between sections/decls, single trailing
      newline, no trailing whitespace.
