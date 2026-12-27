using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Gravity.Dsl.Ast;

namespace Gravity.Dsl.Tests.Helpers;

/// <summary>
/// Compares two AST trees ignoring <see cref="SourceSpan"/> values and the file path.
/// Used by round-trip tests where the second parse necessarily produces different line/column
/// information. Reads every public property, so a member added to the AST is compared the day
/// it appears.
/// </summary>
internal static class SpanIgnoringEquality
{
    public static bool Equal(SourceFile? a, SourceFile? b) => Dump(a) == Dump(b);

    /// <summary>Every value reachable from <paramref name="node"/>, positions left out.</summary>
    public static string Dump(object? node)
    {
        var sb = new StringBuilder();
        Write(sb, node);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case string s:
                sb.Append('"').Append(s).Append('"');
                return;
            case IEnumerable items:
                sb.Append('[');
                foreach (var item in items)
                {
                    Write(sb, item);
                    sb.Append(';');
                }
                sb.Append(']');
                return;
        }
        var type = node.GetType();
        if (type.IsPrimitive || type.IsEnum || node is decimal)
        {
            sb.Append(Convert.ToString(node, System.Globalization.CultureInfo.InvariantCulture));
            return;
        }
        if (node is ITuple tuple)
        {
            for (int i = 0; i < tuple.Length; i++) Write(sb, tuple[i]);
            return;
        }
        sb.Append(type.Name).Append('{');
        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType != typeof(SourceSpan) && p.GetIndexParameters().Length == 0
                && !(node is SourceFile && p.Name == nameof(SourceFile.Path)))
            .OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            sb.Append(p.Name).Append('=');
            Write(sb, p.GetValue(node));
            sb.Append(',');
        }
        sb.Append('}');
    }
}
