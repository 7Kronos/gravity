using System.Collections.Immutable;

namespace Gravity.Dsl.Ast;

/// <summary>
/// A user-defined value type declaration (<c>type Name { field: TypeRef; ... }</c>).
/// Per FR-012, fields are an ordered list and order is preserved in emitter output.
/// </summary>
public sealed record ValueTypeDecl(
    string Name,
    int Version,
    ImmutableArray<FieldDecl> Fields,
    ImmutableArray<AnnotationDecl> Annotations,
    SourceSpan Span)
    : TopLevelDecl(Name, Version, Span)
{
    /// <summary>The previous major this one follows, or <c>null</c> (ADR 0001).</summary>
    public DeprecatesClause? Deprecates { get; init; }

    /// <summary>The <c>migrate</c> block from the major named by <see cref="Deprecates"/>, or <c>null</c>.</summary>
    public MigrateBlock? Migrate { get; init; }
}
