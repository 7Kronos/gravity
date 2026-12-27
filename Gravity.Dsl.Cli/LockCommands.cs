using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Locking;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Validation;
using Gravity.Dsl.Compiler.Versioning;
using RuleIds = Gravity.Dsl.Compiler.Validation.RuleIds;

namespace Gravity.Dsl.Cli;

/// <summary>
/// The verbs that write the lock file (ADR 0001), and nothing else. Each one is safe to run
/// again: with nothing left to do it leaves the file untouched and succeeds.
/// </summary>
public static class LockCommands
{
    /// <summary>The verbs of <c>gravc lock</c>.</summary>
    public static IReadOnlyList<string> Verbs { get; } = new[] { "create", "accept", "ship", "retire" };

    /// <summary>Outcome of a verb. <see cref="Notes"/> says what was recorded, one line per contract.</summary>
    public sealed record LockResult(bool Success, ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<string> Notes);

    /// <summary>Runs <paramref name="verb"/> on the model under <paramref name="inputRoot"/>.</summary>
    /// <param name="verb">One of <see cref="Verbs"/>.</param>
    /// <param name="inputRoot">Root directory of the model.</param>
    /// <param name="lockFile">Lock file, or <c>null</c> for <c>gravity.lock</c> in <paramref name="inputRoot"/>.</param>
    /// <param name="entity"><c>Name@major</c>, for <c>retire</c>.</param>
    public static LockResult Run(string verb, string inputRoot, string? lockFile = null, string? entity = null)
    {
        if (inputRoot is null) throw new ArgumentNullException(nameof(inputRoot));
        var location = LockLocation.ForDirectory(inputRoot, lockFile);
        var diagnostics = new List<Diagnostic>();
        var notes = new List<string>();
        var model = Load(inputRoot, diagnostics);
        if (model is null) return Done(false);

        var judge = new LockJudge(location.File, location.Command);
        var declared = LockJudge.Entities(model).Select(e => e.Key).ToHashSet();
        bool exists = File.Exists(location.File);
        var current = verb == "create" && !exists && location.IsFree(diagnostics)
            ? LockFile.Empty
            : diagnostics.Count > 0 ? null : location.Read(model.Files.Select(f => f.Path), diagnostics);
        if (current is null) return Done(false);

        LockFile? next;
        switch (verb)
        {
            case "create" when !exists:
            case "accept":
                next = judge.Accept(model, current, diagnostics, notes);
                break;
            case "create":
                judge.Check(model, current, declared, diagnostics);
                if (diagnostics.Count > 0)
                {
                    diagnostics.Insert(0, Error("the lock file already exists and is not replaced", location));
                    return Done(false);
                }
                next = current;
                break;
            case "ship":
                judge.Check(model, current, declared, diagnostics);
                next = diagnostics.Count > 0 ? null : Ship(current, notes);
                break;
            case "retire":
                next = Retire(current, model, entity, location, diagnostics, notes);
                break;
            default:
                throw new ArgumentException("unknown lock verb '" + verb + "'", nameof(verb));
        }
        if (next is null) return Done(false);

        if (exists && notes.Count == 0) notes.Add(location.File + " is up to date");
        else if (!Write(location, next, diagnostics)) return new LockResult(false, diagnostics.ToImmutableArray(), ImmutableArray<string>.Empty);
        return Done(true);

        LockResult Done(bool success) => new(success, diagnostics.ToImmutableArray(), notes.ToImmutableArray());
    }

    /// <summary>LOCK008 for each accepted version no release carried yet: a release that has one forgot <c>lock ship</c>.</summary>
    public static ImmutableArray<Diagnostic> Unshipped(string inputRoot, string? lockFile = null)
    {
        var location = LockLocation.ForDirectory(inputRoot, lockFile);
        var diagnostics = new List<Diagnostic>();
        var file = location.Read(Array.Empty<string>(), diagnostics);
        foreach (var entry in file?.Entries.Values.Where(e => !e.IsShipped) ?? Enumerable.Empty<LockEntry>())
        {
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, LockRuleIds.Lock008,
                entry.Version + " was accepted but never shipped; before a release, run `" + location.Command("ship") + "` and commit the lock",
                new SourceSpan(location.File, 1, 1, 0)));
        }
        return diagnostics.ToImmutableArray();
    }

    private static LockFile Ship(LockFile file, List<string> notes)
    {
        var entries = file.Entries;
        foreach (var entry in file.Entries.Values.Where(e => !e.IsShipped))
        {
            entries = entries.SetItem(entry.Key, entry with { Shipped = entry.Accepted });
            notes.Add("shipped " + entry.Version);
        }
        // A type a shipped contract holds again is judged there. An entity never comes back.
        var next = file with { Entries = entries };
        return next with { Retired = next.Retired.RemoveRange(next.Retired.Where(r => r.Value.Digest is not null && next.Ships(r.Key)).Select(r => r.Key)) };
    }

    private static LockFile? Retire(
        LockFile file, ResolvedModel model, string? entity, LockLocation location,
        List<Diagnostic> diagnostics, List<string> notes)
    {
        int at = entity?.LastIndexOf('@') ?? -1;
        if (at <= 0 || !int.TryParse(entity.AsSpan(at + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int major))
        {
            diagnostics.Add(Error("'" + entity + "' does not name an entity major; write it as in the lock, 'hr.Employee@1'", location));
            return null;
        }
        var key = new DeclKey(entity![..at], major);
        if (model.Declarations.ContainsKey(key))
        {
            diagnostics.Add(Error(key + " is still in the source; remove its declaration first", location));
            return null;
        }
        if (!file.Entries.TryGetValue(key, out var entry))
        {
            notes.Add(key + " is not in the lock; nothing to retire");
            return file;
        }
        notes.Add("retired " + key);

        // What the source can no longer migrate from goes with it.
        bool Orphaned(TopLevelDecl d) =>
            d.DeprecatesClause() is { } from && !model.Declarations.ContainsKey(new DeclKey(d.Name, from.Version));
        var next = file with
        {
            Entries = file.Entries.Remove(key).ToImmutableSortedDictionary(e => e.Key, e => e.Value with
            {
                Accepted = e.Value.Accepted.WithoutMigrations(Orphaned),
                Shipped = e.Value.Shipped?.WithoutMigrations(Orphaned),
            }, DeclKeyComparer.Instance),
        };
        if (entry.Shipped is not { } shipped) return next;
        var retired = next.Retired.ToBuilder();
        retired[key] = new RetiredMajor(shipped.Minor, null);
        foreach (var (k, decl) in entry.Accepted.Declarations)
        {
            if (decl is EntityDecl || !shipped.Declarations.ContainsKey(k) || next.Ships(k)) continue;
            retired.TryAdd(k, new RetiredMajor(0, ShapeDiff.Digest(ShapeDiff.Text(decl))));
        }
        return next with { Retired = retired.ToImmutable() };
    }

    /// <summary>
    /// The model, provided it is valid on its own. Which emitters are installed and what day
    /// it is do not change a contract, so annotation namespaces and expiry are left to check.
    /// </summary>
    private static ResolvedModel? Load(string inputRoot, List<Diagnostic> diagnostics)
    {
        var (files, parse) = CompilerPipeline.ParseAll(inputRoot);
        diagnostics.AddRange(parse.Where(IsError));
        if (diagnostics.Count > 0) return null;
        var resolved = Resolver.Resolve(files, inputRoot);
        diagnostics.AddRange(resolved.Diagnostics.Where(IsError));
        if (resolved.Model is null) return null;
        diagnostics.AddRange(Validator.Validate(resolved.Model, Array.Empty<string>(), default)
            .Where(d => IsError(d) && d.RuleId != RuleIds.Val006));
        return diagnostics.Count > 0 ? null : resolved.Model;

        static bool IsError(Diagnostic d) => d.Severity == DiagnosticSeverity.Error;
    }

    /// <summary>
    /// Reads the text back before it replaces anything: a lock no command can read would leave
    /// its author without a way out. Written beside and renamed, so an interrupted run
    /// leaves the old lock or the new one.
    /// </summary>
    internal static bool Write(LockLocation location, LockFile file, List<Diagnostic> diagnostics)
    {
        string path = location.File, text = file.Write();
        var doubts = new List<Diagnostic>();
        if (LockFile.Read(path, text, doubts)?.Write() != text)
        {
            diagnostics.Add(Error("the lock file was not written, because gravc could not read it back; this is a defect of gravc"
                + string.Concat(doubts.Select(d => ". " + d.Message)), location));
            return false;
        }
        if (File.Exists(path) && File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal) == text) return true;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, path, overwrite: true);
        return true;
    }

    private static Diagnostic Error(string message, LockLocation location) =>
        new(DiagnosticSeverity.Error, CliRuleIds.Cli005, message, new SourceSpan(location.File, 1, 1, 0));
}
