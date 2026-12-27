using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Validation;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Compiler.Locking;

/// <summary>
/// Compares a model with its lock. <see cref="Check"/> and <see cref="Accept"/> share one
/// judgement, so what a build refuses and what accept refuses cannot drift apart. Changes are
/// always judged against the shape that shipped, never against the last one accepted: an edit
/// made in several steps gets through exactly when it would in one.
/// </summary>
/// <param name="Path">Lock file path, for diagnostics.</param>
/// <param name="Command">Renders the command line of a lock verb, for the fix in a diagnostic.</param>
internal sealed record LockJudge(string Path, Func<string, string> Command)
{
    /// <summary>
    /// Reports every difference between the source and the lock. <paramref name="declared"/> are
    /// the entity majors of the whole model, which may be more than <paramref name="model"/>
    /// when a build compiles it in groups.
    /// </summary>
    public void Check(ResolvedModel model, LockFile file, IReadOnlySet<DeclKey> declared, List<Diagnostic> diagnostics)
    {
        var reused = Reused(model, file, diagnostics);
        foreach (var (key, entity) in Entities(model))
        {
            var entry = file.Entries.GetValueOrDefault(key);
            var source = Shape.FromSource(model, key);
            if (entry is not null && entry.Accepted.SameAs(source)) continue;
            if (reused.Contains(key) || Judge(entry, key, source, entity, IsLatest(key, declared), diagnostics) is null) continue;
            var changes = entry is null ? "it is not in the lock" : "changed since it was accepted" + Summary(entry.Accepted, source, key);
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, LockRuleIds.Lock004,
                Number(key, source) + ": " + changes + "; review it and run `" + Command("accept") + "`", entity.Span));
        }
        foreach (var entry in file.Entries.Values.Where(e => !declared.Contains(e.Key)))
        {
            diagnostics.Add(Gone(entry));
        }
    }

    /// <summary>The lock once every change is accepted, or <c>null</c> when one is refused.</summary>
    public LockFile? Accept(ResolvedModel model, LockFile file, List<Diagnostic> diagnostics, List<string> notes)
    {
        int before = diagnostics.Count;
        var recorded = new List<string>();
        var reused = Reused(model, file, diagnostics);
        var entries = file.Entries.ToBuilder();
        var declared = Entities(model).Select(e => e.Key).ToHashSet();
        foreach (var (key, entity) in Entities(model))
        {
            var entry = file.Entries.GetValueOrDefault(key);
            var source = Shape.FromSource(model, key);
            if (entry is not null && entry.Accepted.SameAs(source)) continue;
            if (reused.Contains(key)) continue;
            var judged = Judge(entry, key, source, entity, IsLatest(key, declared), diagnostics);
            if (judged is null) continue;
            entries[key] = judged;
            recorded.Add("accepted " + Number(key, source) + (entry is null ? " (new)" : Summary(entry.Accepted, source, key)));
        }
        foreach (var entry in file.Entries.Values.Where(e => !declared.Contains(e.Key)))
        {
            if (entry.Shipped is not null)
            {
                diagnostics.Add(Gone(entry));
                continue;
            }
            entries.Remove(entry.Key);
            recorded.Add("dropped " + entry.Version + ", which never shipped");
        }
        if (diagnostics.Count > before) return null;
        notes.AddRange(recorded);
        return file with { Entries = entries.ToImmutable() };
    }

    /// <summary>
    /// A version number names one shape for ever: readers, archives and generated names rely on
    /// it. Reports the declarations that take the number of a retired major, and the new
    /// entity majors below one that shipped.
    /// </summary>
    private HashSet<DeclKey> Reused(ResolvedModel model, LockFile file, List<Diagnostic> diagnostics)
    {
        var found = new HashSet<DeclKey>();
        foreach (var (key, decl) in model.Declarations)
        {
            string? why = null;
            string first = string.Empty;
            if (file.Retired.TryGetValue(key, out var was))
            {
                if (was.Digest is null) why = "was shipped, then retired for good";
                else if (was.Digest != ShapeDiff.Digest(ShapeDiff.Text(PinnedDecls.Pin(model, key).Sorted())))
                {
                    why = "was shipped with another shape, then retired";
                    // An accepted contract that holds the retired shape takes the number back once it ships.
                    var holder = file.Entries.Values.FirstOrDefault(e => e.Accepted.Declarations.TryGetValue(key, out var held)
                        && ShapeDiff.Digest(ShapeDiff.Text(held)) == was.Digest);
                    if (holder is not null)
                    {
                        first = "put that shape back and ship " + holder.Key + " with it first (`" + Command("ship") + "`), or ";
                    }
                }
            }
            else if (decl is EntityDecl && !file.Entries.ContainsKey(key)
                && file.Majors.Any(k => k.Fqn == key.Fqn && k.Version > key.Version && (file.Ships(k) || file.Retired.ContainsKey(k))))
            {
                why = "is new, but a later version of it was shipped";
            }
            if (why is null) continue;
            found.Add(key);
            int next = file.Majors.Concat(model.Declarations.Keys).Where(k => k.Fqn == key.Fqn).Max(k => k.Version) + 1;
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, LockRuleIds.Lock005,
                key + " " + why + ". A version number never gets a second meaning; " + first + "declare version "
                    + next.ToString(CultureInfo.InvariantCulture) + " instead", decl.Span));
        }
        return found;
    }

    /// <summary>The model with <see cref="ResolvedModel.Contracts"/> filled from an up-to-date lock.</summary>
    public static ResolvedModel Attach(ResolvedModel model, LockFile file, IReadOnlySet<DeclKey> declared)
    {
        var contracts = ImmutableSortedDictionary.CreateBuilder<DeclKey, EntityContract>(DeclKeyComparer.Instance);
        foreach (var (key, _) in Entities(model))
        {
            var entry = file.Entries[key];
            var accepted = entry.Accepted;
            var closure = Shape.Walk(key, accepted.Declarations.GetValueOrDefault)
                .Where(r => r.Value != ClosureRole.Identity).Select(r => r.Key).ToList();
            contracts[key] = new EntityContract(key, accepted.Minor, entry.IsShipped, IsLatest(key, declared),
                closure.ToImmutableSortedDictionary(k => k, k => model.Declarations[k], DeclKeyComparer.Instance),
                closure.Where(k => !Shape.ValuesOf(accepted.Declarations[k]).IsEmpty).ToImmutableSortedDictionary(
                    k => k,
                    k => Shape.ValuesOf(accepted.Declarations[k]).Select(v => new ValueHistory(
                        v, accepted.Since[(k.Fqn, k.Version, v)],
                        Shape.FallbacksOf(accepted.Declarations[k]).GetValueOrDefault(v))).ToImmutableArray(),
                    DeclKeyComparer.Instance));
        }
        return model with
        {
            Contracts = contracts.ToImmutable(),
            KnownMajors = file.Majors.Concat(model.Declarations.Keys).Distinct().GroupBy(k => k.Fqn, k => k.Version)
                .ToImmutableSortedDictionary(g => g.Key, g => g.Order().ToImmutableArray(), StringComparer.Ordinal),
        };
    }

    public static IEnumerable<(DeclKey Key, EntityDecl Entity)> Entities(ResolvedModel model) =>
        model.Declarations.Where(d => d.Value is EntityDecl).Select(d => (d.Key, (EntityDecl)d.Value));

    /// <summary>The entry to record for <paramref name="source"/>, or <c>null</c> with the reasons it is refused.</summary>
    private static LockEntry? Judge(
        LockEntry? entry, DeclKey key, Shape source, EntityDecl entity, bool isLatest, List<Diagnostic> diagnostics)
    {
        if (entry?.Shipped is not { } shipped)
        {
            // Never shipped: any change goes. A value added at a raised minor still owes its fallback.
            var free = source.WithHistory(entry?.Accepted);
            var owing = free.MissingFallbacks().ToList();
            foreach (var value in owing)
            {
                Refuse(LockRuleIds.Lock005, RuleIds.Val035 + ": " + value + " was added without a fallback", entity.Span);
            }
            return owing.Count > 0 ? null : new LockEntry(key, free, null);
        }

        string frozen = key + "." + shipped.Minor.ToString(CultureInfo.InvariantCulture);
        var differences = shipped.DifferencesTo(source, key);
        var major = differences.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        foreach (var d in major)
        {
            Refuse(LockRuleIds.Lock005,
                frozen + " is shipped and frozen. " + d.RuleId + ": " + d.Message + ". Put it back, or "
                    + (isLatest
                        ? "declare " + key.Fqn + " version " + (key.Version + 1).ToString(CultureInfo.InvariantCulture)
                            + " deprecates version " + key.Version.ToString(CultureInfo.InvariantCulture)
                            + " with its 'migrate' block (a changed type or enum also takes a new version)"
                        : "make the change in a later major"),
                d.Span);
        }
        if (major.Count > 0) return null;

        bool same = differences.Count == 0;
        // A relation may follow its target to a later major, or that target could never retire.
        if (!isLatest && !ShapeDiff.SameButRelationPins(shipped.Declarations[key], source.Declarations[key]))
        {
            Refuse(LockRuleIds.Lock005, frozen + " is a shipped past major: its own declaration is history and is not edited"
                + Named(differences) + ". Put it back and make the change in the latest major", entity.Span);
            return null;
        }
        int expected = same ? shipped.Minor : shipped.Minor + 1;
        if (source.Minor != expected)
        {
            Refuse(LockRuleIds.Lock006,
                (same ? "nothing differs from the shipped " + frozen : "minor change to the shipped " + frozen + Named(differences))
                    + "; write 'version " + key.Version.ToString(CultureInfo.InvariantCulture) + "."
                    + expected.ToString(CultureInfo.InvariantCulture) + "' on entity " + key.Fqn,
                entity.Span);
            return null;
        }
        var accepted = source.WithHistory(shipped);
        return new LockEntry(key, accepted, same ? accepted : shipped);

        void Refuse(string rule, string message, SourceSpan span) =>
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, rule, message, span));
    }

    private Diagnostic Gone(LockEntry entry) => new(
        DiagnosticSeverity.Error, LockRuleIds.Lock007,
        entry.Version + " is in the lock but no longer in the source. Put it back, or " + (entry.Shipped is null
            ? "run `" + Command("accept") + "` to drop it, it never shipped"
            : "retire it for good with `" + Command("retire") + " --entity " + entry.Key + "`, it was shipped"),
        new SourceSpan(Path, 1, 1, 0));

    private static bool IsLatest(DeclKey key, IReadOnlySet<DeclKey> declared) =>
        !declared.Any(d => d.Fqn == key.Fqn && d.Version > key.Version);

    private static string Number(DeclKey key, Shape shape) =>
        key + "." + shape.Minor.ToString(CultureInfo.InvariantCulture);

    private static string Summary(Shape before, Shape after, DeclKey key) => Named(
        before.DifferencesTo(after, key).Select(d => d.Message)
            .Concat(before.ChangedMigrations(after).Select(k => "the migration of " + k + " changed")));

    private static string Named(IReadOnlyList<Diagnostic> differences) => Named(differences.Select(d => d.Message));

    private static string Named(IEnumerable<string> differences) =>
        string.Join("; ", differences.Distinct()) is { Length: > 0 } all ? " (" + all + ")" : string.Empty;
}
