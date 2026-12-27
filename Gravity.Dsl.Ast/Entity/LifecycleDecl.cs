using System.Collections.Immutable;

namespace Gravity.Dsl.Ast;

/// <summary>
/// An entity's <c>lifecycle { states { ... } transitions { ... } }</c> block.
/// Per FR-024, state identifiers and event identifiers live in disjoint per-entity
/// name spaces; a state and an event may share a textual name.
/// </summary>
public sealed record LifecycleDecl(
    ImmutableArray<string> States,
    ImmutableArray<TransitionDecl> Transitions,
    SourceSpan Span)
{
    /// <summary>
    /// Added state to the existing state handed to a reader that does not know it.
    /// Every target emits states as an enum, so they follow the rule of enum variants (ADR 0001).
    /// </summary>
    public ImmutableSortedDictionary<string, string> StateFallbacks { get; init; }
        = ImmutableSortedDictionary.Create<string, string>(System.StringComparer.Ordinal);
}
