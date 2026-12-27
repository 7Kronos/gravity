using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Compiler.Locking;

/// <summary>
/// One entity major in the lock. <paramref name="Shipped"/> is the last shape a release
/// carried: the accepted one itself once shipped, an earlier minor while a new one is being
/// designed on top of it, <c>null</c> when nothing shipped yet.
/// </summary>
internal sealed record LockEntry(DeclKey Key, Shape Accepted, Shape? Shipped)
{
    public bool IsShipped => Shipped is not null && Shipped.Minor == Accepted.Minor;

    public string Version => Key + "." + Accepted.Minor.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A major that shipped and is no longer in any contract. An entity keeps its last
/// <paramref name="Minor"/> and is never declared again; a type or enum keeps the
/// <paramref name="Digest"/> of its shape, the only one its number may stand for.
/// </summary>
internal sealed record RetiredMajor(int Minor, string? Digest);

/// <summary>
/// The accepted contracts of a model (ADR 0001, decisions 7 and 8). The text is the DSL
/// itself in canonical form with pinned, fully-qualified names, so a diff of the lock reads
/// like a diff of the model.
/// </summary>
internal sealed record LockFile(ImmutableSortedDictionary<DeclKey, LockEntry> Entries)
{
    public const int Format = 1;

    /// <summary>Majors that shipped once and that nothing in <see cref="Entries"/> holds any more.</summary>
    public ImmutableSortedDictionary<DeclKey, RetiredMajor> Retired { get; init; } =
        ImmutableSortedDictionary.Create<DeclKey, RetiredMajor>(DeclKeyComparer.Instance);

    /// <summary>Whether a shipped shape has <paramref name="key"/> in its closure.</summary>
    public bool Ships(DeclKey key) => Entries.Values.Any(e => e.Shipped?.Declarations.ContainsKey(key) == true);

    /// <summary>Every major this file knows of, retired ones included.</summary>
    public IEnumerable<DeclKey> Majors => Entries.Values
        .SelectMany(e => e.Accepted.Declarations.Keys.Concat(e.Shipped?.Declarations.Keys ?? Enumerable.Empty<DeclKey>()))
        .Concat(Retired.Keys);

    private const string Header =
        "// The accepted contract of every entity of this model. Written by gravc, reviewed like code.\n"
        + "// `gravc lock accept` records a change, `gravc lock ship` freezes what a release carries.\n";

    public static LockFile Empty { get; } =
        new(ImmutableSortedDictionary.Create<DeclKey, LockEntry>(DeclKeyComparer.Instance));

    /// <summary>Reads a lock file. Any doubt about its content is an error, and then the result is <c>null</c>.</summary>
    public static LockFile? Read(string path, string text, List<Diagnostic> diagnostics)
    {
        // The format decides whether the rest may be read at all, so it is checked alone.
        var format = Regex.Match(text, @"\A\uFEFF?(\s|//[^\n]*(\n|\z))*lock\s+format\s+([0-9]+)\s*;", RegexOptions.CultureInvariant);
        if (!format.Success)
        {
            Malformed("it does not start with 'lock format " + Format + ";'", new SourceSpan(path, 1, 1, 0));
            return null;
        }
        string number = format.Groups[3].Value;
        if (number != Format.ToString(CultureInfo.InvariantCulture))
        {
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, LockRuleIds.Lock003,
                "the lock file has format " + number + "; this gravc reads format " + Format
                    + ". Use the gravc version that wrote it, or a later one",
                new SourceSpan(path, 1, 1, 0)));
            return null;
        }

        int errorsBefore = diagnostics.Count;
        var syntax = Parser.ParseLock(path, text.TrimStart('\uFEFF'));
        foreach (var d in syntax.Diagnostics) Malformed(d.Message, d.Span);
        var entries = Empty.Entries.ToBuilder();
        if (diagnostics.Count == errorsBefore)
        {
            foreach (var e in syntax.Entries)
            {
                var key = new DeclKey(e.Name, e.Major);
                var entry = Entry(key, e);
                if (entry is not null && !entries.TryAdd(key, entry)) Malformed(key + " appears twice", e.Span);
            }
        }
        var retired = Empty.Retired.ToBuilder();
        foreach (var r in syntax.Retired)
        {
            var key = new DeclKey(r.Name, r.Major);
            if (entries.ContainsKey(key)) Malformed(key + " is both retired and present", r.Span);
            else if (!retired.TryAdd(key, new RetiredMajor(r.Minor, r.Digest))) Malformed(key + " is retired twice", r.Span);
        }
        return diagnostics.Count == errorsBefore ? new LockFile(entries.ToImmutable()) { Retired = retired.ToImmutable() } : null;

        LockEntry? Entry(DeclKey key, LockEntrySyntax e)
        {
            var accepted = Build(key, e.Minor, e.Declarations, e.Since, e.Span);
            if (accepted is null) return null;
            if (e.Shipped) return Genuine(accepted) ? new LockEntry(key, accepted, accepted) : null;
            if (e.BaseVersion is not { } version) return new LockEntry(key, accepted, null);
            if (version.Major != key.Version || version.Minor != e.Minor - 1)
            {
                Malformed(key + " cannot have shipped " + version.Major + "." + version.Minor + " under "
                    + e.Major + "." + e.Minor, e.Span);
                return null;
            }
            var gone = e.Without.Select(w => new DeclKey(w.Name, w.Version)).ToHashSet();
            var own = e.BaseDeclarations.Select(d => new DeclKey(d.Name, d.Version)).ToHashSet();
            var declarations = accepted.Declarations.Where(d => !gone.Contains(d.Key) && !own.Contains(d.Key))
                .Select(d => d.Key == key ? ((EntityDecl)d.Value) with { Minor = version.Minor } : d.Value)
                .Concat(e.BaseDeclarations);
            var since = accepted.Since.Where(s => new DeclKey(s.Key.Name, s.Key.Version) is var k && !own.Contains(k) && !gone.Contains(k))
                .Concat(e.BaseSince);
            var shipped = Build(key, version.Minor, declarations, since, e.Span);
            return shipped is null || !Genuine(shipped) ? null : new LockEntry(key, accepted, shipped);

            // A merge can join the mark of one side with an edit of the other, without a conflict.
            bool Genuine(Shape shape)
            {
                if (shape.Digest(key) == e.Digest) return true;
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, LockRuleIds.Lock002,
                    "the shape of " + key.Fqn + " " + Number(key, shape) + " is not the one that shipped: a merge or an edit altered it. "
                        + "Restore the whole contract from the side that shipped it, then run `gravc lock accept`", e.Span));
                return false;
            }
        }

        Shape? Build(
            DeclKey key, int minor, IEnumerable<TopLevelDecl> declarations,
            IEnumerable<KeyValuePair<(string Name, int Version, string Value), int>> marks, SourceSpan span)
        {
            var byKey = ImmutableSortedDictionary.CreateBuilder<DeclKey, TopLevelDecl>(DeclKeyComparer.Instance);
            foreach (var d in declarations)
            {
                if (!byKey.TryAdd(new DeclKey(d.Name, d.Version), d.Sorted()))
                {
                    Malformed(d.Name + "@" + d.Version + " is declared twice in " + key, d.Span);
                    return null;
                }
            }
            var dates = marks.ToDictionary(m => m.Key, m => m.Value);
            var reached = Shape.Walk(key, k => byKey.GetValueOrDefault(k)).Keys;
            if (!byKey.TryGetValue(key, out var root) || root is not EntityDecl entity || entity.Minor != minor
                || !reached.SequenceEqual(byKey.Keys) || dates.Values.Any(m => m > minor))
            {
                Malformed("the declarations under " + key + "." + minor + " are not exactly its closure", span);
                return null;
            }
            var since = ImmutableDictionary.CreateBuilder<(string, int, string), int>();
            foreach (var (k, d) in byKey)
            {
                int start = dates.GetValueOrDefault((k.Fqn, k.Version, string.Empty));
                since[(k.Fqn, k.Version, string.Empty)] = start;
                foreach (var v in Shape.ValuesOf(d))
                {
                    since[(k.Fqn, k.Version, v)] = dates.TryGetValue((k.Fqn, k.Version, v), out int at) ? at : start;
                }
            }
            return new Shape(minor, byKey.ToImmutable(), since.ToImmutable());
        }

        void Malformed(string why, SourceSpan span) => diagnostics.Add(new Diagnostic(
            DiagnosticSeverity.Error, LockRuleIds.Lock002,
            "the lock file cannot be read: " + why + ". Restore it from version control. After a merge, keep for each contract the side "
                + "where it is shipped, or has the higher shipped minor, and every `retired` line of both sides, then run `gravc lock accept`",
            span));
    }

    /// <summary>Canonical text: entries by name and major, declarations by name with the entity first, LF only.</summary>
    public string Write()
    {
        var sb = new StringBuilder(Header);
        sb.Append("lock format ").Append(Format.ToString(CultureInfo.InvariantCulture)).Append(";\n");
        if (!Retired.IsEmpty) sb.Append('\n');
        foreach (var (key, was) in Retired)
        {
            sb.Append("retired ").Append(key.Fqn).Append(" version ").Append(key.Version.ToString(CultureInfo.InvariantCulture));
            if (was.Digest is { } digest) sb.Append(" \"").Append(digest).Append('"');
            else sb.Append('.').Append(was.Minor.ToString(CultureInfo.InvariantCulture));
            sb.Append(";\n");
        }
        foreach (var (key, entry) in Entries)
        {
            sb.Append("\ncontract ").Append(key.Fqn).Append(' ').Append(Number(key, entry.Accepted))
              .Append(entry.IsShipped ? " shipped \"" + entry.Accepted.Digest(key) + "\" {\n" : " unshipped {\n");
            Declarations(sb, key, entry.Accepted, entry.Accepted.Declarations.Keys, "    ");
            if (entry.Shipped is { } shipped && !entry.IsShipped)
            {
                sb.Append("\n    shipped ").Append(Number(key, shipped)).Append(" \"").Append(shipped.Digest(key)).Append("\" {\n");
                // Its migrations are not frozen, so only the accepted ones are kept.
                bool any = Declarations(sb, key, shipped.WithoutMigrations(_ => true),
                    shipped.Declarations.Where(d => !entry.Accepted.Declarations.TryGetValue(d.Key, out var now)
                        || !ShapeDiff.Same(d.Value, now)).Select(d => d.Key), "        ");
                var added = entry.Accepted.Declarations.Keys.Where(k => !shipped.Declarations.ContainsKey(k)).ToList();
                if (any && added.Count > 0) sb.Append('\n');
                foreach (var k in added)
                {
                    sb.Append("        without ").Append(k.Fqn).Append(" version ")
                      .Append(k.Version.ToString(CultureInfo.InvariantCulture)).Append(";\n");
                }
                sb.Append("    }\n");
            }
            sb.Append("}\n");
        }
        return sb.ToString();
    }

    private static string Number(DeclKey key, Shape shape) =>
        key.Version.ToString(CultureInfo.InvariantCulture) + "." + shape.Minor.ToString(CultureInfo.InvariantCulture);

    private static bool Declarations(StringBuilder sb, DeclKey root, Shape shape, IEnumerable<DeclKey> keys, string indent)
    {
        var marks = shape.Marks(root.Version);
        bool any = false;
        foreach (var key in keys.OrderBy(k => k == root ? 0 : 1).ThenBy(k => k, DeclKeyComparer.Instance))
        {
            if (any) sb.Append('\n');
            SourceWriter.WriteLockDeclaration(sb, shape.Declarations[key], marks, indent);
            any = true;
        }
        return any;
    }
}

/// <summary>Rule ids of the lock file (ADR 0001).</summary>
public static class LockRuleIds
{
    /// <summary>There is no lock file, or more than one.</summary>
    public const string Lock001 = "LOCK001";

    /// <summary>The lock file cannot be read, or a shipped shape in it was altered.</summary>
    public const string Lock002 = "LOCK002";

    /// <summary>The lock file was written in another format.</summary>
    public const string Lock003 = "LOCK003";

    /// <summary>The source holds a change nobody accepted yet.</summary>
    public const string Lock004 = "LOCK004";

    /// <summary>A shipped version was changed in a way its readers would not survive, or its number was used again.</summary>
    public const string Lock005 = "LOCK005";

    /// <summary>The minor written in the source is not the one the change calls for.</summary>
    public const string Lock006 = "LOCK006";

    /// <summary>The lock holds a version the source no longer declares.</summary>
    public const string Lock007 = "LOCK007";

    /// <summary>A version about to be released was never marked as shipped (<c>check --shipped</c>).</summary>
    public const string Lock008 = "LOCK008";
}
