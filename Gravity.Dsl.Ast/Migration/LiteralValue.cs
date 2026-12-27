namespace Gravity.Dsl.Ast;

/// <summary>
/// A literal written as a field default (<c>currency: String = "EUR";</c>) or as the
/// value of a migration step (<c>add currency = "EUR";</c>). See ADR 0001.
/// </summary>
public abstract record LiteralValue;

/// <summary>A string, number, boolean or enum-variant literal. Variants are <see cref="AnnotationIdentValue"/>.</summary>
public sealed record ScalarLiteral(AnnotationValue Value) : LiteralValue;

/// <summary>The <c>null</c> literal: legal on optional fields only.</summary>
public sealed record NullLiteral : LiteralValue;

/// <summary>The <c>[]</c> literal: an empty array.</summary>
public sealed record EmptyListLiteral : LiteralValue;

/// <summary>The <c>{}</c> literal: an empty map.</summary>
public sealed record EmptyMapLiteral : LiteralValue;
