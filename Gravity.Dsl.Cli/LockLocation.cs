using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Locking;

namespace Gravity.Dsl.Cli;

/// <summary>
/// Where the lock file of a model is. By default it is <c>gravity.lock</c> in the root of the
/// model, the directory given to <c>--input</c>.
/// </summary>
/// <param name="ModelRoot">Directory the sources of the model are under.</param>
/// <param name="ExplicitFile">Path given by the caller, or <c>null</c> for the default.</param>
public sealed record LockLocation(string ModelRoot, string? ExplicitFile)
{
    /// <summary>Default file name of the lock.</summary>
    public const string FileName = "gravity.lock";

    /// <summary>Path of the lock file, whether it exists or not.</summary>
    public string File => string.IsNullOrEmpty(ExplicitFile) ? Path.Combine(ModelRoot, FileName) : ExplicitFile;

    internal static LockLocation ForDirectory(string inputRoot, string? lockFile) => new(inputRoot, lockFile);

    /// <summary>
    /// The lock file for a list of sources, for a caller that has no input directory: the
    /// <c>gravity.lock</c> between <paramref name="boundary"/> and the common directory of the
    /// sources, else the place it is expected in, the boundary itself. That place does not
    /// move when a source is added elsewhere. A second lock on the way is refused by <see cref="Read"/>.
    /// </summary>
    public static string Find(IReadOnlyList<string> sources, string boundary)
    {
        string root = CompilerPipeline.ComputeResolverRoot(sources.ToArray());
        string stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(boundary));
        if (!IsUnder(root, stop)) return Path.Combine(root, FileName);
        string found = Path.Combine(stop, FileName);
        for (string? dir = root; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            string candidate = Path.Combine(dir, FileName);
            if (System.IO.File.Exists(candidate)) found = candidate;
            if (string.Equals(Path.TrimEndingDirectorySeparator(dir), stop, StringComparison.Ordinal)) break;
        }
        return found;
    }

    /// <summary>
    /// What a build must notice besides the timestamps of its sources: the list of them, which
    /// lock file applies and what it says.
    /// </summary>
    public static string Inputs(IReadOnlyList<string> sources, string lockFile) =>
        string.Join("\n", sources) + "\nlock " + lockFile + " " + (System.IO.File.Exists(lockFile)
            ? Convert.ToHexString(SHA256.HashData(System.IO.File.ReadAllBytes(lockFile)))
            : "missing") + "\n";

    /// <summary>The command line of a lock verb on this model, as a user would type it.</summary>
    internal string Command(string verb)
    {
        string? holder = Path.GetDirectoryName(Path.GetFullPath(File));
        bool isDefault = Path.GetFileName(File) == FileName && holder is not null && IsUnder(Path.GetFullPath(ModelRoot), holder);
        string input = isDefault && Path.GetFullPath(Path.Combine(ModelRoot, FileName)) != Path.GetFullPath(File)
            ? holder! : ModelRoot;
        return "gravc lock " + verb + " --input " + Quote(input) + (isDefault ? string.Empty : " --lock " + Quote(File));
    }

    /// <summary>
    /// Reads the lock. A missing file is an error naming the command that creates it: it must
    /// never read as "nothing to check".
    /// </summary>
    internal LockFile? Read(IEnumerable<string> sources, List<Diagnostic> diagnostics)
    {
        if (!System.IO.File.Exists(File))
        {
            if (!IsFree(diagnostics)) return null;
            string? above = Above();
            Refuse("this model has no lock file at " + File + ". If it ever had one, restore it from version control: a new one forgets what shipped. "
                + (above is null
                    ? "Only for a model that never had any, create it with `" + Command("create") + "` and commit it" + Alternative()
                    : "There is one at " + above + "; if it is the lock of this model, use its directory as the input or name it"), diagnostics);
            return null;
        }
        var nearer = Nearer(sources);
        if (nearer.Count > 0)
        {
            Refuse("this model has more than one lock file: " + File + " and " + string.Join(", ", nearer)
                + ". Keep the one that holds what shipped, in one place above every source, and delete the others", diagnostics);
            return null;
        }
        return LockFile.Read(File, System.IO.File.ReadAllText(File), diagnostics);
    }

    /// <summary>
    /// A build expects the lock in the project directory, but `gravc --input` reads only the
    /// one in its own input. Where the sources sit lower, both find a lock created there.
    /// </summary>
    private string Alternative()
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ModelRoot));
        if (Path.GetFileName(File) != FileName || root == Holder || !IsUnder(root, Holder)) return string.Empty;
        return ". If you also run gravc on a directory below, such as " + root
            + ", create it there with that directory as the input: the build finds it there too";
    }

    /// <summary>Whether a first lock may be created here: not when one was left in a directory below.</summary>
    internal bool IsFree(List<Diagnostic> diagnostics)
    {
        var below = Below();
        if (below.Count == 0) return true;
        Refuse("this model has no lock file at " + File + ", but there is one at " + string.Join(", ", below)
            + ". It holds what shipped: if it is the lock of this model, move it to " + File + " instead of creating another", diagnostics);
        return false;
    }

    private void Refuse(string message, List<Diagnostic> diagnostics) => diagnostics.Add(
        new Diagnostic(DiagnosticSeverity.Error, LockRuleIds.Lock001, message, new SourceSpan(File, 1, 1, 0)));

    private string Holder => Path.GetDirectoryName(Path.GetFullPath(File))!;

    /// <summary>Other locks between a source and this one.</summary>
    private List<string> Nearer(IEnumerable<string> sources)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (Path.GetFileName(File) != FileName) return new List<string>();
        foreach (var source in sources)
        {
            for (string? dir = Path.GetDirectoryName(Path.GetFullPath(source));
                dir is not null && dir != Holder && IsUnder(dir, Holder) && seen.Add(dir);
                dir = Path.GetDirectoryName(dir))
            {
                string candidate = Path.Combine(dir, FileName);
                if (System.IO.File.Exists(candidate)) found.Add(candidate);
            }
        }
        return found.ToList();
    }

    /// <summary>Locks in the directories below the place of this one, build output aside.</summary>
    private List<string> Below()
    {
        var found = new List<string>();
        if (Path.GetFileName(File) != FileName || !Directory.Exists(Holder) || Path.GetPathRoot(Holder) == Holder) return found;
        var pending = new Stack<string>(new[] { Holder });
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        while (pending.Count > 0)
        {
            foreach (var dir in Directory.GetDirectories(pending.Pop(), "*", options))
            {
                if (Path.GetFileName(dir) is "bin" or "obj" or "node_modules" or ".git") continue;
                pending.Push(dir);
                string candidate = Path.Combine(dir, FileName);
                if (System.IO.File.Exists(candidate)) found.Add(candidate);
            }
        }
        found.Sort(StringComparer.Ordinal);
        return found;
    }

    /// <summary>The nearest lock above, within the repository.</summary>
    private string? Above()
    {
        for (string? dir = Holder; dir is not null && !Path.Exists(Path.Combine(dir, ".git")); )
        {
            dir = Path.GetDirectoryName(dir);
            if (dir is not null && Path.Combine(dir, FileName) is var candidate && System.IO.File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static bool IsUnder(string path, string ancestor) =>
        string.Equals(path, ancestor, StringComparison.Ordinal)
        || path.StartsWith(Path.EndsInDirectorySeparator(ancestor) ? ancestor : ancestor + Path.DirectorySeparatorChar,
            StringComparison.Ordinal);

    private static string Quote(string path) => path.Contains(' ', StringComparison.Ordinal) ? "\"" + path + "\"" : path;
}
