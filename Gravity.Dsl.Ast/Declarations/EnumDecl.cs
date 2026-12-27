using System.Collections.Immutable;

namespace Gravity.Dsl.Ast;

/// <summary>
/// A user-defined enum declaration (<c>enum Name { A, B, C }</c>). Variants are
/// stored in declaration order (FR-013).
/// </summary>
public sealed record EnumDecl(
    string Name,
    int Version,
    ImmutableArray<string> Variants,
    ImmutableArray<AnnotationDecl> Annotations,
    SourceSpan Span)
    : TopLevelDecl(Name, Version, Span)
{
    /// <summary>
    /// Added variant to the existing variant handed to a reader that does not know it
    /// (<c>GBP fallback EUR</c>, ADR 0001). Variants written without a fallback are absent.
    /// </summary>
    public ImmutableSortedDictionary<string, string> Fallbacks { get; init; }
        = ImmutableSortedDictionary.Create<string, string>(System.StringComparer.Ordinal);

    /// <summary>The previous major this one follows, or <c>null</c> (ADR 0001).</summary>
    public DeprecatesClause? Deprecates { get; init; }

    /// <summary>The <c>migrate</c> block from the major named by <see cref="Deprecates"/>, or <c>null</c>.</summary>
    public MigrateBlock? Migrate { get; init; }
}
