using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Cli;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Validation;

namespace Gravity.Dsl.Tests.Helpers;

/// <summary>A model on disk, driven through the same entry points as the CLI and the build.</summary>
internal sealed class ModelDirectory : IDisposable
{
    public ModelDirectory(string source = "", string file = "model.gravity")
    {
        Directory.CreateDirectory(Root);
        if (source.Length > 0) Write(source, file);
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "gravity-model-" + Guid.NewGuid().ToString("N"));

    public string LockPath => Path.Combine(Root, "gravity.lock");

    public string Lock => File.ReadAllText(LockPath);

    public void Write(string source, string file = "model.gravity")
    {
        string path = Path.Combine(Root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, source);
    }

    public LockCommands.LockResult Run(string verb, string? entity = null) => LockCommands.Run(verb, Root, null, entity);

    /// <summary>Runs a verb that has to succeed.</summary>
    public ModelDirectory Must(string verb, string? entity = null)
    {
        var result = Run(verb, entity);
        result.Success.Should().BeTrue(because: verb + ": " + Text(result.Diagnostics));
        return this;
    }

    public async Task<ImmutableArray<Diagnostic>> Check() =>
        (await CompilerPipeline.Check(Root, new DateOnly(2026, 1, 1))).Diagnostics;

    /// <summary>Generates with one emitter and returns the files by path relative to its output.</summary>
    public async Task<SortedDictionary<string, string>> Gen(string emitter, string? config = null)
    {
        if (config is not null) File.WriteAllText(Path.Combine(Root, ".gravity.yaml"), config);
        string output = Path.Combine(Root, "out-" + Guid.NewGuid().ToString("N"));
        var result = await CompilerPipeline.Gen(Root, output, new DateOnly(2026, 1, 1), new[] { emitter },
            new[]
            {
                typeof(Gravity.Dsl.Emitter.Sample.Outline.OutlineEmitter).Assembly.Location,
                typeof(Gravity.Dsl.Emitter.JsonSchema.JsonSchemaEmitter).Assembly.Location,
                typeof(Gravity.Dsl.Emitter.PostgresDdl.PostgresDdlEmitter).Assembly.Location,
            });
        result.Success.Should().BeTrue(because: Text(result.Diagnostics));
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(output, "*", SearchOption.AllDirectories))
        {
            files[Path.GetRelativePath(output, f).Replace('\\', '/')] = File.ReadAllText(f);
        }
        Directory.Delete(output, recursive: true);
        return files;
    }

    public static string Text(IEnumerable<Diagnostic> diagnostics) =>
        string.Join("\n", diagnostics.Select(d => d.RuleId + " " + d.Message));

    /// <summary>Resolves and validates a source that lives in memory.</summary>
    public static (ResolvedModel? Model, ImmutableArray<Diagnostic> Diagnostics) Compile(params string[] sources)
    {
        var files = sources.Select((s, i) =>
        {
            var parsed = Parser.Parse("/m/f" + i + ".gravity", s);
            parsed.Diagnostics.Should().BeEmpty();
            return parsed.File!;
        }).ToList();
        var resolved = Resolver.Resolve(files, "/m");
        var diagnostics = resolved.Diagnostics.ToList();
        if (resolved.Model is not null)
        {
            diagnostics.AddRange(Validator.Validate(resolved.Model, Array.Empty<string>(), new DateOnly(2026, 1, 1)));
        }
        return (resolved.Model, diagnostics.ToImmutableArray());
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
