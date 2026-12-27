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
        var current = verb == "create" && !exists ? LockFile.Empty : location.Read(diagnostics);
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
                next = Retire(current, declared, entity, location, diagnostics, notes);
                break;
            default:
                throw new ArgumentException("unknown lock verb '" + verb + "'", nameof(verb));
        }
        if (next is null) return Done(false);

        if (exists && notes.Count == 0) notes.Add(location.File + " is up to date");
        else Write(location.File, next.Write());
        return Done(true);

        LockResult Done(bool success) => new(success, diagnostics.ToImmutableArray(), notes.ToImmutableArray());
    }

    private static LockFile Ship(LockFile file, List<string> notes)
    {
        var entries = file.Entries;
        foreach (var entry in file.Entries.Values.Where(e => !e.IsShipped))
        {
            entries = entries.SetItem(entry.Key, entry with { Shipped = entry.Accepted });
            notes.Add("shipped " + entry.Version);
        }
        return new LockFile(entries);
    }

    private static LockFile? Retire(
        LockFile file, IReadOnlySet<DeclKey> declared, string? entity, LockLocation location,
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
        if (declared.Contains(key))
        {
            diagnostics.Add(Error(key + " is still in the source; remove its declaration first", location));
            return null;
        }
        if (!file.Entries.ContainsKey(key))
        {
            notes.Add(key + " is not in the lock; nothing to retire");
            return file;
        }
        notes.Add("retired " + key);
        return new LockFile(file.Entries.Remove(key));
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

    /// <summary>Written beside and renamed, so an interrupted run leaves the old lock or the new one.</summary>
    private static void Write(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal) == text) return;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, path, overwrite: true);
    }

    private static Diagnostic Error(string message, LockLocation location) =>
        new(DiagnosticSeverity.Error, CliRuleIds.Cli005, message, new SourceSpan(location.File, 1, 1, 0));
}
