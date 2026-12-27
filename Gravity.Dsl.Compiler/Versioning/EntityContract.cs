using System.Collections.Immutable;
using Gravity.Dsl.Ast;

namespace Gravity.Dsl.Compiler.Versioning;

/// <summary>
/// The accepted contract of one major of one entity (ADR 0001, decision 9), as recorded
/// in the lock file.
/// </summary>
/// <param name="Key">The entity and its major.</param>
/// <param name="Minor">The accepted minor.</param>
/// <param name="IsShipped">Whether a release carried this version; a shipped shape is frozen.</param>
/// <param name="IsLatest">Whether this is the highest major the source declares.</param>
/// <param name="Closure">
/// The entity and every declaration its shape reaches, at the major it pins. Declarations are the
/// source ones: ask <c>ResolvedModel.Bindings</c> what a reference inside them names.
/// Entities only pointed at by a relation are not part of it.
/// </param>
/// <param name="Values">
/// History of the values of each enum in the closure, and of the lifecycle states of each
/// entity in it, in declaration order. It belongs to this entity: the same enum may have
/// gained the same value at another minor of another entity.
/// </param>
public sealed record EntityContract(
    DeclKey Key,
    int Minor,
    bool IsShipped,
    bool IsLatest,
    ImmutableSortedDictionary<DeclKey, TopLevelDecl> Closure,
    ImmutableSortedDictionary<DeclKey, ImmutableArray<ValueHistory>> Values)
{
    /// <summary>The major, as pinned by references.</summary>
    public int Major => Key.Version;
}

/// <summary>
/// One enum value or lifecycle state: the minor of the entity at which it appeared, and the
/// existing value to hand to a reader older than that, <c>null</c> when none was declared.
/// </summary>
public sealed record ValueHistory(string Value, int SinceMinor, string? Fallback);
