using System.Collections.Immutable;

namespace Gravity.Dsl.Ast;

/// <summary>
/// A line in an entity's <c>commands</c> block. <see cref="ReturnsType"/> is
/// mandatory (FR-026). <see cref="SideEffectEvent"/> is the event the answering
/// system publishes because it accepted the command, <c>null</c> when it publishes
/// none (ADR 0002); the validator checks that the entity declares it.
/// </summary>
public sealed record CommandDecl(
    string Name,
    ImmutableArray<FieldDecl> Arguments,
    string ReturnsType,
    string? SideEffectEvent,
    ImmutableArray<AnnotationDecl> Annotations,
    SourceSpan Span)
{
    /// <summary>The major named by <c>returns Type@N</c>; <c>null</c> when the type has a single version.</summary>
    public int? ReturnsVersion { get; init; }
}
