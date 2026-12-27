using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    /// nearest existing <c>gravity.lock</c> from the common directory of the sources up to
    /// <paramref name="boundary"/>, else where it is expected.
    /// </summary>
    public static string Find(IReadOnlyList<string> sources, string boundary)
    {
        string root = CompilerPipeline.ComputeResolverRoot(sources.ToArray());
        string expected = Path.Combine(root, FileName);
        string stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(boundary));
        if (!IsUnder(root, stop)) return expected;
        for (string? dir = root; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            string candidate = Path.Combine(dir, FileName);
            if (System.IO.File.Exists(candidate)) return candidate;
            if (string.Equals(Path.TrimEndingDirectorySeparator(dir), stop, StringComparison.Ordinal)) break;
        }
        return expected;
    }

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
    internal LockFile? Read(List<Diagnostic> diagnostics)
    {
        if (!System.IO.File.Exists(File))
        {
            diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, LockRuleIds.Lock001,
                "this model has no lock file. Create it once with `" + Command("create") + "` and commit it",
                new SourceSpan(File, 1, 1, 0)));
            return null;
        }
        return LockFile.Read(File, System.IO.File.ReadAllText(File), diagnostics);
    }

    private static bool IsUnder(string path, string ancestor) =>
        string.Equals(path, ancestor, StringComparison.Ordinal)
        || path.StartsWith(Path.EndsInDirectorySeparator(ancestor) ? ancestor : ancestor + Path.DirectorySeparatorChar,
            StringComparison.Ordinal);

    private static string Quote(string path) => path.Contains(' ', StringComparison.Ordinal) ? "\"" + path + "\"" : path;
}
