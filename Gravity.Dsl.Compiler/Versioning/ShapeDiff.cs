using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Parsing;
using RuleIds = Gravity.Dsl.Compiler.Validation.RuleIds;

namespace Gravity.Dsl.Compiler.Versioning;

/// <summary>
/// Compares two pinned declarations of one name. The single classifier behind both checks
/// of ADR 0001: between coexisting majors, and of an edit in place against the lock.
/// Severity is the classification: an error is a major difference, a warning or an info a
/// minor one.
/// </summary>
internal static class ShapeDiff
{
    /// <summary>Reports every named difference. <paramref name="prevIdentity"/> and <paramref name="nextIdentity"/> give the identity type of a relation's target on each side.</summary>
    public static void Compare(
        TopLevelDecl prev, TopLevelDecl next, string fqn,
        Func<DeclKey, TypeRef?> prevIdentity, Func<DeclKey, TypeRef?> nextIdentity, DiagnosticSink sink)
    {
        DiffRules.ApplyVal020(prev, next, fqn, sink);
        DiffRules.ApplyVal021(prev, next, fqn, sink);
        DiffRules.ApplyVal022(prev, next, fqn, sink);
        DiffRules.ApplyVal023(prev, next, fqn, sink);
        DiffRules.ApplyVal024(prev, next, fqn, sink);
        DiffRules.ApplyVal025(prev, next, fqn, sink);
        DiffRules.ApplyVal026(prev, next, fqn, sink);
        DiffRules.ApplyFieldChanges(prev, next, fqn, sink);
        DiffRules.ApplyRelationChanges(prev, next, fqn, prevIdentity, nextIdentity, sink);
        DiffRules.ApplyValueChanges(prev, next, fqn, sink);
        DiffRules.ApplyCommandChanges(prev, next, fqn, sink);
    }

    /// <summary>
    /// <see cref="Compare"/> for an edit in place, where nothing may go unnamed: when no
    /// major difference was found, everything the named minor ones account for is taken
    /// away from both sides, and whatever still differs is refused as major (VAL040).
    /// </summary>
    public static void CompareInPlace(
        TopLevelDecl prev, TopLevelDecl next, string fqn,
        Func<DeclKey, TypeRef?> prevIdentity, Func<DeclKey, TypeRef?> nextIdentity, DiagnosticSink sink)
    {
        if (prev.GetType() != next.GetType())
        {
            Unclassified("is no longer the same kind of declaration");
            return;
        }
        var found = new DiagnosticSink();
        Compare(prev, next, fqn, prevIdentity, nextIdentity, found);
        var named = found.Flush();
        foreach (var d in named) sink.Add(d, fqn, next.Version);
        if (named.Any(d => d.Severity == DiagnosticSeverity.Error)) return;

        string? moved = MovedValue(prev, next);
        if (moved is not null)
        {
            Unclassified("has '" + moved + "' added before existing values; add it last, targets may number them");
        }
        else if (Text(Common(prev, next)) != Text(Common(next, prev)))
        {
            Unclassified("changed the default, the fallback or the meaning of something it already had, or the order of its values");
        }

        void Unclassified(string what) => sink.Add(new Diagnostic(
            DiagnosticSeverity.Error, RuleIds.Val040,
            fqn + "@" + next.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + what,
            next.Span), fqn, next.Version);
    }

    /// <summary>Whether two pinned declarations have one shape. The minor and the migration are not part of it.</summary>
    public static bool Same(TopLevelDecl a, TopLevelDecl b) => Text(a) == Text(b);

    /// <summary><see cref="Same"/>, except that a relation may point at another major of its target.</summary>
    public static bool SameButRelationPins(TopLevelDecl a, TopLevelDecl b) => Same(WithoutPins(a), WithoutPins(b));

    /// <summary>Whether two pinned declarations migrate from the same major by the same steps.</summary>
    public static bool SameMigration(TopLevelDecl a, TopLevelDecl b) =>
        Written(a) == Written(a.WithMigration(b.DeprecatesClause(), b.MigrateBlock()));

    /// <summary>Short digest of a shape written as text.</summary>
    public static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();

    /// <summary>The shape of a pinned declaration as text, without its minor and its migration.</summary>
    public static string Text(TopLevelDecl decl) => Written(decl.WithMigration(null, null));

    private static TopLevelDecl WithoutPins(TopLevelDecl decl) => decl is EntityDecl e
        ? e with { Relations = e.Relations.Select(r => r with { TargetVersion = null }).ToImmutableArray() }
        : decl;

    private static string Written(TopLevelDecl decl)
    {
        var sb = new StringBuilder();
        SourceWriter.WriteLockDeclaration(sb, decl is EntityDecl e ? e with { Minor = 0 } : decl,
            new SourceWriter.SinceMarks(decl.Version, ImmutableDictionary<(string, int, string), int>.Empty), string.Empty);
        return sb.ToString();
    }

    private static string? MovedValue(TopLevelDecl prev, TopLevelDecl next)
    {
        var (before, after) = (Values(prev), Values(next));
        for (int i = 0; i < before.Length; i++)
        {
            if (after[i] != before[i]) return before.Contains(after[i]) ? null : after[i];
        }
        return null;
    }

    private static ImmutableArray<string> Values(TopLevelDecl decl) => decl switch
    {
        EnumDecl n => n.Variants,
        EntityDecl e => e.Lifecycle.States,
        _ => ImmutableArray<string>.Empty
    };

    /// <summary>
    /// <paramref name="decl"/> reduced to the members <paramref name="other"/> has too. A
    /// relation target's major is dropped: its move was named, and judged, by the relation rule.
    /// </summary>
    private static TopLevelDecl Common(TopLevelDecl decl, TopLevelDecl other)
    {
        switch (decl, other)
        {
            case (ValueTypeDecl v, ValueTypeDecl o):
                return v with { Fields = Fields(v.Fields, o.Fields) };
            case (EnumDecl n, EnumDecl o):
                return n with
                {
                    Variants = Keep(n.Variants, o.Variants, x => x),
                    Fallbacks = Fallbacks(n.Fallbacks, o.Variants),
                };
            case (EntityDecl e, EntityDecl o):
                return e with
                {
                    Relations = Keep(e.Relations, o.Relations, r => r.Name)
                        .Select(r => r with { TargetVersion = null }).ToImmutableArray(),
                    Properties = Keep(e.Properties, o.Properties, p => p.Name),
                    Lifecycle = e.Lifecycle with
                    {
                        States = Keep(e.Lifecycle.States, o.Lifecycle.States, x => x),
                        StateFallbacks = Fallbacks(e.Lifecycle.StateFallbacks, o.Lifecycle.States),
                        Transitions = Keep(e.Lifecycle.Transitions, o.Lifecycle.Transitions,
                            t => t.From + ">" + t.To + ">" + t.OnEvent),
                    },
                    Events = Keep(e.Events, o.Events, v => v.Name)
                        .Select(v => v with { Payload = Fields(v.Payload, o.Events.First(x => x.Name == v.Name).Payload) })
                        .ToImmutableArray(),
                    Commands = Keep(e.Commands, o.Commands, c => c.Name)
                        .Select(c => c with { Arguments = Fields(c.Arguments, o.Commands.First(x => x.Name == c.Name).Arguments) })
                        .ToImmutableArray(),
                };
            default:
                return decl;
        }
    }

    private static ImmutableArray<FieldDecl> Fields(ImmutableArray<FieldDecl> mine, ImmutableArray<FieldDecl> theirs) =>
        Keep(mine, theirs, f => f.Name);

    private static ImmutableArray<T> Keep<T>(ImmutableArray<T> mine, ImmutableArray<T> theirs, Func<T, string> name)
    {
        var known = theirs.Select(name).ToHashSet(StringComparer.Ordinal);
        return mine.Where(x => known.Contains(name(x))).ToImmutableArray();
    }

    private static ImmutableSortedDictionary<string, string> Fallbacks(
        ImmutableSortedDictionary<string, string> mine, ImmutableArray<string> theirs) =>
        mine.RemoveRange(mine.Keys.Where(k => !theirs.Contains(k)));
}
