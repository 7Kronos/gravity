# Gravity.Dsl.Ast

Public, versioned AST records for the [Gravity DSL](https://github.com/) — a textual
definition language for AI-constrained enterprise software development.

This is the **read-only contract emitters consume**. The Gravity compiler parses,
resolves, and validates `.gravity` source, then publishes an instance of these
records to any registered emitter through the `Gravity.Dsl.Emitter` host. Emitters
do not depend on the compiler; they depend on this package and on `Gravity.Dsl.Emitter`.

## AST version contract

The package exposes a single constant:

```csharp
public static class AstVersion
{
    public const string Value = "1.3.0";
}
```

`AstVersion` is **independent of the DSL grammar version**. The grammar can grow
additively without changing the AST version; only a breaking change to a public
record on this package bumps the major.

### 1.3.0 (ADR 0001)

Additions only, all `init` properties: no constructor changed, so an emitter built
against an earlier 1.x still loads, and a model with a single version of everything
reads as it did.

| Record | Added |
| --- | --- |
| `EntityDecl` | `Minor`, `Migrate` |
| `ValueTypeDecl`, `EnumDecl` | `Deprecates`, `Migrate` |
| `EnumDecl`, `LifecycleDecl` | `Fallbacks`, `StateFallbacks` |
| `FieldDecl`, `PropertyDecl` | `Default` |
| `RelationDecl`, `CommandDecl` | `TargetVersion`, `ReturnsVersion` |

New records: `LiteralValue` and its cases, `MigrateBlock` and its steps.
`DeprecatesClause.UntilIso8601` becomes `string?`: `null` when no date was written.
`EntityDecl.Version` remains the major. An emitter that ignores the additions is
correct as long as the model has one version of everything; with several, it must at
least write each to a place of its own.

### 1.2.0 (ADR 0002)

`CommandDecl.SideEffectEvent` becomes `string?`: `null` when a command declares
no `with side_effect`. The compiled signature is unchanged, so an emitter built
against `1.1.0` still loads, and every model that existed before reads as it did.
An emitter that reads the property must handle `null` before its users write a
command without a side effect. Search for every read of it: the compiler does not
point at them all, because appending, concatenating or interpolating a `null`
string raises no warning and prints a blank.

### 1.1.0 (Phase 8)

Single additive change: `NamedTypeRef` gains an optional `int? Version` slot,
appended as the **last** positional parameter with a default of `null`. The
4-argument constructor signature from `1.0.0` is preserved — source compiled
against `1.0.0` that constructed `new NamedTypeRef(name, isOpt, isArr, span)`
continues to compile and run identically against `1.1.0` (the default kicks in,
`Version = null`). Pattern matching using named properties (`is NamedTypeRef n`
then reading `n.Name`, `n.IsOptional`, etc.) is unaffected. Per the FR-111
compatibility promise, no other AST record changes shape. See `specs/002-phase-8-versioning/`
(FR-110, FR-111, FR-112, FR-113) for the versioning surface.

Emitters declare the AST version range they support (see
`Gravity.Dsl.Emitter.IEmitter.SupportedAstVersions`). The emitter host refuses
incompatible emitters with a clear error at startup. This is how the Gravity
project keeps third-party emitters working across grammar revisions.

## Additive-only versioning policy (AST level)

- A new optional field on an existing record is **non-breaking** if it has a default
  that preserves the prior semantics. Such a change is shipped in a minor version
  of this package and does **not** bump `AstVersion`'s major.
- A new record type is **non-breaking** and ships in a minor version.
- Removing a field, narrowing a field's type, or changing a record's shape in a
  way that existing emitters cannot tolerate is **breaking** and requires:
  1. A major bump of `AstVersion.Value`.
  2. A documented migration path for third-party emitters.
  3. A deprecation window in which both AST versions are published in parallel.

This policy mirrors the DSL's own additive-only-by-default principle (constitution
Principle IV) at the AST contract level.

## Read-only contract (Principle III, VI)

Every record is a C# `record` with `init`-only properties; every collection is an
`ImmutableArray<T>` or `ImmutableSortedDictionary<TKey, TValue>`. There is no API
on this package that lets downstream code redefine domain meaning at build time —
that is the central governance mechanism of the Gravity DSL.

In particular, `AnnotationDecl.Arguments` uses `ImmutableSortedDictionary` (not
`ImmutableDictionary`) so iteration order is byte-stable across runs and platforms.
This is required for deterministic emitter output and is part of the contract.

## Compatibility

- Target framework: `net9.0`.
- No external dependencies beyond `System.Collections.Immutable` (BCL).

## License

Apache-2.0. See `LICENSE` in the repository root.
