using System;
using System.Globalization;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Compiler.Resolution;

namespace Gravity.Dsl.Compiler.Versioning;

/// <summary>VAL038: whether a literal is a value of a pinned type.</summary>
internal static class Literals
{
    /// <summary>Returns <c>null</c> when <paramref name="value"/> fits, otherwise why it does not.</summary>
    public static string? WhyNot(LiteralValue value, TypeRef type, ResolvedModel model)
    {
        string text = "'" + SourceWriter.Literal(value) + "'";
        string rendered = TypeRefRenderer.Render(type);
        if (value is NullLiteral)
        {
            return Narrowing.Opt(type) ? null : text + " is not a value of " + rendered + ", which is not optional";
        }
        if (Narrowing.Arr(type) || value is EmptyListLiteral)
        {
            return Narrowing.Arr(type) && value is EmptyListLiteral
                ? null : text + " is not a value of " + rendered + "; an array takes '[]' only, a single value no '[]'";
        }
        if (type is MapTypeRef || value is EmptyMapLiteral)
        {
            return type is MapTypeRef && value is EmptyMapLiteral
                ? null : text + " is not a value of " + rendered + "; a map takes '{}' only";
        }
        var scalar = ((ScalarLiteral)value).Value;
        bool fits = type switch
        {
            PrimitiveTypeRef p => Fits(scalar, p.Kind),
            NamedTypeRef n => scalar is AnnotationIdentValue id
                && model.Declarations.TryGetValue(new DeclKey(n.Name, n.Version ?? 1), out var d)
                && d is EnumDecl e && e.Variants.Contains(id.Value),
            _ => false
        };
        return fits ? null : text + " is not a value of " + rendered;
    }

    private static bool Fits(AnnotationValue value, PrimitiveKind kind) => (kind, value) switch
    {
        (PrimitiveKind.String, AnnotationStringValue) => true,
        (PrimitiveKind.Int, AnnotationIntValue i) => i.Value is >= int.MinValue and <= int.MaxValue,
        (PrimitiveKind.Long, AnnotationIntValue) => true,
        (PrimitiveKind.Decimal, AnnotationIntValue or AnnotationDecimalValue) => true,
        (PrimitiveKind.Boolean, AnnotationBoolValue) => true,
        (PrimitiveKind.Uuid, AnnotationStringValue s) => Guid.TryParseExact(s.Value, "D", out _),
        (PrimitiveKind.Date, AnnotationStringValue s) =>
            DateOnly.TryParseExact(s.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        (PrimitiveKind.DateTime, AnnotationStringValue s) => DateTimeOffset.TryParseExact(
            s.Value, new[] { "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _),
        _ => false
    };
}
