namespace Gravity.Dsl.Ast;

/// <summary>
/// <c>deprecates version &lt;major&gt; [until "&lt;ISO-8601&gt;"]</c> clause attached to a
/// declaration that follows an earlier major of the same name (FR-041, ADR 0001).
/// <see cref="UntilIso8601"/> is <c>null</c> when no date was written: such a
/// deprecation never expires. A written date is validated by <c>VAL009</c> and its
/// window enforced by <c>VAL030</c>.
/// </summary>
public sealed record DeprecatesClause(int Version, string? UntilIso8601, SourceSpan Span);
