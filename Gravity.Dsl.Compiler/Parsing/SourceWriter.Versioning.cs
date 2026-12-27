using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Gravity.Dsl.Ast;

namespace Gravity.Dsl.Compiler.Parsing;

/// <summary>Canonical form of the versioning productions (ADR 0001); the inverse of <c>Parser.Versioning.cs</c>.</summary>
public static partial class SourceWriter
{
    /// <summary>
    /// Minor at which a declaration (empty value) or one of its values appeared. Passing a
    /// table selects the lock form: every version is written, minors included.
    /// </summary>
    internal sealed record SinceMarks(int Major, IReadOnlyDictionary<(string Name, int Version, string Value), int> Minors);

    /// <summary>Appends one declaration in lock form, indented by <paramref name="indent"/>.</summary>
    internal static void WriteLockDeclaration(StringBuilder sb, TopLevelDecl decl, SinceMarks since, string indent)
    {
        var body = new StringBuilder();
        WriteTopLevel(body, decl, since);
        foreach (var line in body.ToString().TrimEnd(LF).Split(LF))
        {
            if (line.Length > 0) sb.Append(indent).Append(line);
            sb.Append(LF);
        }
    }

    /// <summary>Canonical text of a literal, as written after <c>=</c>.</summary>
    internal static string Literal(LiteralValue value)
    {
        var sb = new StringBuilder();
        switch (value)
        {
            case ScalarLiteral s: WriteAnnotationValue(sb, s.Value); break;
            case EmptyListLiteral: sb.Append("[]"); break;
            case EmptyMapLiteral: sb.Append("{}"); break;
            default: sb.Append("null"); break;
        }
        return sb.ToString();
    }

    /// <summary>Canonical text of one migration step.</summary>
    internal static string Step(MigrateStep step)
    {
        var sb = new StringBuilder();
        WriteStep(sb, step, string.Empty);
        return sb.ToString();
    }

    private static void WriteVersionSuffix(StringBuilder sb, int? version)
    {
        if (version is { } v) sb.Append('@').Append(v.ToString(CultureInfo.InvariantCulture));
    }

    private static void WriteDefault(StringBuilder sb, LiteralValue? value)
    {
        if (value is not null) sb.Append(" = ").Append(Literal(value));
    }

    private static void WriteDeprecates(StringBuilder sb, DeprecatesClause? dep)
    {
        if (dep is null) return;
        sb.Append(" deprecates version ").Append(dep.Version.ToString(CultureInfo.InvariantCulture));
        if (dep.UntilIso8601 is { } until) sb.Append(" until \"").Append(until).Append('"');
    }

    private static void WriteSince(StringBuilder sb, SinceMarks? since, TopLevelDecl owner, string value)
    {
        if (since is null || !since.Minors.TryGetValue((owner.Name, owner.Version, value), out int minor)) return;
        sb.Append(" since ").Append(since.Major.ToString(CultureInfo.InvariantCulture))
          .Append('.').Append(minor.ToString(CultureInfo.InvariantCulture));
    }

    private static void WriteValue(
        StringBuilder sb, TopLevelDecl owner, string value,
        ImmutableSortedDictionary<string, string> fallbacks, SinceMarks? since)
    {
        sb.Append(value);
        if (fallbacks.TryGetValue(value, out var fallback)) sb.Append(" fallback ").Append(fallback);
        WriteSince(sb, since, owner, value);
    }

    private static void WriteMigrate(StringBuilder sb, MigrateBlock? block, bool blankBefore)
    {
        if (block is null) return;
        if (blankBefore) sb.Append(LF);
        sb.Append(Indent).Append("migrate");
        WriteSteps(sb, block.Steps, Indent);
    }

    private static void WriteSteps(StringBuilder sb, ImmutableArray<MigrateStep> steps, string indent)
    {
        sb.Append(" {").Append(LF);
        foreach (var step in steps)
        {
            sb.Append(indent).Append(Indent);
            WriteStep(sb, step, indent + Indent);
        }
        sb.Append(indent).Append('}').Append(LF);
    }

    private static void WriteStep(StringBuilder sb, MigrateStep step, string indent)
    {
        string kind = step.Target switch
        {
            MigrateTarget.Relation => "relation ",
            MigrateTarget.State => "state ",
            MigrateTarget.Event => "event ",
            MigrateTarget.Command => "command ",
            _ => string.Empty
        };
        switch (step)
        {
            case RenameStep r:
                sb.Append("rename ").Append(kind).Append(r.From).Append(" to ").Append(r.To);
                if (r.Steps.Length > 0)
                {
                    WriteSteps(sb, r.Steps, indent);
                    return;
                }
                WriteByHand(sb, r.ByHand);
                break;
            case AddStep a:
                sb.Append("add ").Append(kind).Append(a.Name);
                WriteValueOrByHand(sb, a.Value);
                break;
            case RemoveStep d:
                sb.Append("remove ").Append(kind).Append(d.Name);
                if (d.Value is not null || d.Target is not (MigrateTarget.Event or MigrateTarget.Command))
                {
                    WriteValueOrByHand(sb, d.Value);
                }
                break;
            case ChangeStep c:
                sb.Append("change ").Append(kind).Append(c.Name);
                WriteByHand(sb, c.ByHand);
                break;
            case WithinStep w:
                sb.Append(kind).Append(w.Name);
                WriteSteps(sb, w.Steps, indent);
                return;
        }
        sb.Append(';').Append(LF);
    }

    private static void WriteValueOrByHand(StringBuilder sb, LiteralValue? value)
    {
        if (value is null) sb.Append(" by hand");
        else WriteDefault(sb, value);
    }

    private static void WriteByHand(StringBuilder sb, HandWritten hand)
    {
        if (hand == HandWritten.Both) sb.Append(" by hand");
        else if (hand == HandWritten.Up) sb.Append(" up by hand");
        else if (hand == HandWritten.Down) sb.Append(" down by hand");
    }
}
