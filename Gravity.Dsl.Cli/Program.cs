using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Gravity.Dsl.Cli;

/// <summary>
/// <c>gravc</c> CLI entry point. <c>check</c> (parse + resolve + validate + compare
/// with the lock), <c>gen</c> (check + emit), and <c>lock</c> (the only verbs that write
/// the lock file). All stream diagnostics in the
/// canonical <c>path:line:col: severity ruleId: message</c> format and exit
/// non-zero on any error diagnostic. CultureInfo is pinned to invariant on the
/// current thread for determinism.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;

        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        try
        {
            return args[0] switch
            {
                "check" => await RunCheck(args).ConfigureAwait(false),
                "gen" => await RunGen(args).ConfigureAwait(false),
                "lock" => RunLock(args),
                "--help" or "-h" or "help" => UsageExit(0),
                _ => UsageExit(1, "unknown command '" + args[0] + "'"),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("gravc: " + ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunCheck(string[] args)
    {
        var parsed = ParseArgs(args, allowOutput: false);
        if (parsed is null) return 1;
        if (!TryResolveAsOf(parsed.AsOfRaw, out var asOf)) return 1;
        if (!TryExpandPlugins(parsed.Plugins, out var pluginAssemblies)) return 1;
        var result = await CompilerPipeline.Check(parsed.Input, asOf, parsed.Emitters, pluginAssemblies, parsed.Lock).ConfigureAwait(false);
        PrintDiagnostics(result.Diagnostics);
        if (!result.Success) return 1;
        if (!parsed.Shipped) return 0;
        var unshipped = LockCommands.Unshipped(parsed.Input, parsed.Lock);
        PrintDiagnostics(unshipped);
        return unshipped.IsEmpty ? 0 : 1;
    }

    private static async Task<int> RunGen(string[] args)
    {
        var parsed = ParseArgs(args, allowOutput: true);
        if (parsed is null) return 1;
        if (string.IsNullOrEmpty(parsed.Output))
        {
            Console.Error.WriteLine("gravc: gen requires --output <dir>");
            return 1;
        }
        if (!TryResolveAsOf(parsed.AsOfRaw, out var asOf)) return 1;
        if (!TryExpandPlugins(parsed.Plugins, out var pluginAssemblies)) return 1;
        var result = await CompilerPipeline.Gen(parsed.Input, parsed.Output!, asOf, parsed.Emitters, pluginAssemblies, parsed.Lock).ConfigureAwait(false);
        PrintDiagnostics(result.Diagnostics);
        return result.Success ? 0 : 1;
    }

    /// <summary><c>gravc lock create|accept|ship|retire</c>.</summary>
    private static int RunLock(string[] args)
    {
        if (args.Length < 2 || !LockCommands.Verbs.Contains(args[1]))
        {
            return UsageExit(1, "lock requires one of: " + string.Join(", ", LockCommands.Verbs));
        }
        string? input = null, lockFile = null, entity = null;
        for (int i = 2; i < args.Length; i++)
        {
            string name = args[i];
            if (name is not ("--input" or "--lock" or "--entity"))
            {
                Console.Error.WriteLine("gravc: unknown argument '" + name + "'");
                return 1;
            }
            if (++i >= args.Length) { Console.Error.WriteLine("gravc: " + name + " requires a value"); return 1; }
            if (name == "--input") input = args[i];
            else if (name == "--lock") lockFile = args[i];
            else entity = args[i];
        }
        if (input is null)
        {
            Console.Error.WriteLine("gravc: --input <dir> is required");
            return 1;
        }
        if ((args[1] == "retire") != (entity is not null))
        {
            Console.Error.WriteLine("gravc: --entity <Name@major> is required by 'lock retire' and taken by it only");
            return 1;
        }
        var result = LockCommands.Run(args[1], input, lockFile, entity);
        PrintDiagnostics(result.Diagnostics);
        foreach (var note in result.Notes) Console.Out.WriteLine(note);
        return result.Success ? 0 : 1;
    }

    /// <summary>
    /// Expand each <c>--plugin</c> value to a concrete list of emitter assembly paths.
    /// A value that points at a directory is scanned for <c>*.dll</c> ordinally; a value
    /// that points at a file is taken verbatim. Missing paths are reported as <c>CLI003</c>
    /// and abort the run before the registry is built — surfacing the error early keeps
    /// the CLI's behaviour symmetric with the MSBuild task, which fails fast if a
    /// <c>&lt;GravityDslEmitterAssembly&gt;</c> item path does not resolve on disk.
    /// </summary>
    private static bool TryExpandPlugins(List<string> plugins, out List<string>? assemblies)
    {
        assemblies = null;
        if (plugins.Count == 0) return true;
        var expanded = new List<string>();
        foreach (var raw in plugins)
        {
            if (Directory.Exists(raw))
            {
                var dlls = Directory.GetFiles(raw, "*.dll", SearchOption.TopDirectoryOnly);
                Array.Sort(dlls, StringComparer.Ordinal);
                expanded.AddRange(dlls);
            }
            else if (File.Exists(raw))
            {
                expanded.Add(raw);
            }
            else
            {
                Console.Error.WriteLine(
                    "gravc " + CliRuleIds.Cli004 + ": --plugin path does not exist: " + raw);
                return false;
            }
        }
        assemblies = expanded;
        return true;
    }

    /// <summary>
    /// FR-141 / FR-142: resolve the <c>--as-of</c> value to a <see cref="DateOnly"/>.
    /// Delegates to <see cref="MsBuildDateResolver.TryResolve"/> (plan.md §3.8); the
    /// helper is the one allowed <see cref="DateTime.UtcNow"/> call site and is shared
    /// verbatim with the MSBuild task so the two entry points cannot drift on date
    /// defaulting (LD-7 + LD-11 "Build integration parity").
    /// </summary>
    private static bool TryResolveAsOf(string? raw, out DateOnly asOf)
    {
        if (!MsBuildDateResolver.TryResolve(raw, out asOf, out var error))
        {
            Console.Error.WriteLine(
                "gravc " + CliRuleIds.Cli002 + ": --as-of " + error);
            return false;
        }
        return true;
    }

    private static void PrintDiagnostics(System.Collections.Immutable.ImmutableArray<Gravity.Dsl.Ast.Diagnostic> diags)
    {
        foreach (var d in diags)
        {
            var line = DiagnosticFormatter.Format(d);
            if (d.Severity == Gravity.Dsl.Ast.DiagnosticSeverity.Error)
            {
                Console.Error.WriteLine(line);
            }
            else
            {
                Console.Out.WriteLine(line);
            }
        }
    }

    private static ParsedArgs? ParseArgs(string[] args, bool allowOutput)
    {
        string? input = null;
        string? output = null;
        string? asOfRaw = null;
        string? lockFile = null;
        bool shipped = false;
        var emitters = new List<string>();
        var plugins = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--input":
                    if (++i >= args.Length) { Console.Error.WriteLine("gravc: --input requires a value"); return null; }
                    input = args[i];
                    break;
                case "--shipped" when !allowOutput:
                    shipped = true;
                    break;
                case "--output":
                    if (!allowOutput) { Console.Error.WriteLine("gravc: --output not valid for this command"); return null; }
                    if (++i >= args.Length) { Console.Error.WriteLine("gravc: --output requires a value"); return null; }
                    output = args[i];
                    break;
                case "--emitter":
                    if (++i >= args.Length) { Console.Error.WriteLine("gravc: --emitter requires a value"); return null; }
                    emitters.Add(args[i]);
                    break;
                case "--plugin":
                    if (++i >= args.Length) { Console.Error.WriteLine("gravc: --plugin requires a value"); return null; }
                    plugins.Add(args[i]);
                    break;
                case "--as-of":
                    if (++i >= args.Length) { Console.Error.WriteLine("gravc: --as-of requires a value"); return null; }
                    asOfRaw = args[i];
                    break;
                case "--lock":
                    if (++i >= args.Length) { Console.Error.WriteLine("gravc: --lock requires a value"); return null; }
                    lockFile = args[i];
                    break;
                default:
                    Console.Error.WriteLine("gravc: unknown argument '" + args[i] + "'");
                    return null;
            }
        }
        if (input is null)
        {
            Console.Error.WriteLine("gravc: --input <dir> is required");
            return null;
        }
        return new ParsedArgs(input, output, emitters, plugins, asOfRaw, lockFile, shipped);
    }

    private static int UsageExit(int code, string? message = null)
    {
        if (message is not null) Console.Error.WriteLine("gravc: " + message);
        PrintUsage();
        return code;
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("usage: gravc <command> [options]");
        Console.Error.WriteLine("  gravc check --input <dir> [--plugin <path>]* [--as-of YYYY-MM-DD] [--lock <file>] [--shipped]");
        Console.Error.WriteLine("  gravc gen --input <dir> --output <dir> [--emitter <name>]* [--plugin <path>]* [--as-of YYYY-MM-DD] [--lock <file>]");
        Console.Error.WriteLine("  gravc lock create --input <dir> [--lock <file>]   accept the current shapes as unshipped");
        Console.Error.WriteLine("  gravc lock accept --input <dir> [--lock <file>]   accept the changes made since");
        Console.Error.WriteLine("  gravc lock ship   --input <dir> [--lock <file>]   freeze every accepted version");
        Console.Error.WriteLine("  gravc lock retire --input <dir> --entity <Name@major> [--lock <file>]");
        Console.Error.WriteLine("                                                    retire a shipped version removed from the source");
        Console.Error.WriteLine();
        Console.Error.WriteLine("  --plugin <path>  Additional emitter assembly (DLL) or directory containing");
        Console.Error.WriteLine("                   *.dll emitter assemblies. May be repeated.");
        Console.Error.WriteLine("  --lock <file>    Lock file of the model; gravity.lock in the input directory by default.");
        Console.Error.WriteLine("  --shipped        Also fail when an accepted version was never shipped; for a release build.");
    }

    private sealed record ParsedArgs(string Input, string? Output, List<string> Emitters, List<string> Plugins, string? AsOfRaw, string? Lock, bool Shipped);
}
