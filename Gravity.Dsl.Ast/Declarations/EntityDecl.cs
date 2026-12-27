using System.Collections.Immutable;

namespace Gravity.Dsl.Ast;

/// <summary>
/// An <c>entity</c> declaration: identity, relations, properties, lifecycle, events,
/// and commands. See FR-020 et seq. for the surface contract. <c>Version</c> is the
/// major; <see cref="Minor"/> counts the accepted minor changes inside it (ADR 0001).
/// </summary>
public sealed record EntityDecl(
    string Name,
    int Version,
    DeprecatesClause? Deprecates,
    IdentityDecl Identity,
    ImmutableArray<RelationDecl> Relations,
    ImmutableArray<PropertyDecl> Properties,
    LifecycleDecl Lifecycle,
    ImmutableArray<EventDecl> Events,
    ImmutableArray<CommandDecl> Commands,
    ImmutableArray<AnnotationDecl> Annotations,
    SourceSpan Span)
    : TopLevelDecl(Name, Version, Span)
{
    /// <summary>The minor in <c>version major.minor</c>; 0 when a bare integer was written.</summary>
    public int Minor { get; init; }

    /// <summary>The <c>migrate</c> block from the major named by <see cref="Deprecates"/>, or <c>null</c>.</summary>
    public MigrateBlock? Migrate { get; init; }
}
