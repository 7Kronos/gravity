using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Emitter;
using Gravity.Dsl.Emitter.CSharp;
using Xunit;

namespace Gravity.Dsl.Tests.Emitter.CSharp;

/// <summary>
/// ADR 0002, point 3: a plugin can own the command types and mark their answers.
/// <c>emit_commands: false</c> suppresses <c>&lt;Entity&gt;Commands.cs</c>, and value
/// types are <c>partial</c> so the plugin can add to them.
/// </summary>
public sealed class EmitCommandsToggleTests
{
    private static async Task<IReadOnlyDictionary<string, string>> Emit(bool? emitCommands)
    {
        const string src =
@"namespace hr;
type PauseResult { ok: Boolean; }
entity Worker version 1 {
  identity id: UUID;
  properties {
    name: String;
  }
  lifecycle {
    states { Active; }
    transitions {}
  }
  events {
    Hired { occurred_at: DateTime; };
  }
  commands {
    Pause(reason: String) returns PauseResult with side_effect Hired;
    CanPause() returns PauseResult;
  }
}";
        var parsed = Parser.Parse("Fixture.gravity", src);
        parsed.Diagnostics.Should().BeEmpty(because: "fixture must parse cleanly");
        var resolve = Resolver.Resolve(new[] { parsed.File! }, inputRoot: "/tmp");
        resolve.Model.Should().NotBeNull();

        var values = ImmutableSortedDictionary<string, object>.Empty
            .Add("output", "gen/csharp")
            .Add("namespace", "AcmeCo.Domain")
            .Add("file_scoped_namespaces", true);
        if (emitCommands.HasValue)
        {
            values = values.Add("emit_commands", emitCommands.Value);
        }

        var configs = new Dictionary<string, EmitterConfig>(System.StringComparer.Ordinal)
        {
            ["csharp"] = new EmitterConfig(
                TargetName: "csharp", Enabled: true, Output: "gen/csharp",
                Values: values),
        };
        var registry = EmitterRegistry.FromInstances(new IEmitter[] { new CSharpEmitter() });
        var run = await EmitterHost.Run(resolve.Model!, configs, registry, outputRoot: null);
        run.Diagnostics.Should().BeEmpty();
        return run.EmitterBuffers["csharp"].Snapshot()
            .ToDictionary(kv => Path.GetFileName(kv.Key), kv => kv.Value);
    }

    [Fact]
    public async Task EmitCommandsFalse_SuppressesOnlyTheCommandsFile()
    {
        var files = await Emit(emitCommands: false);

        files.Keys.Should().BeEquivalentTo(
            "Worker.cs", "WorkerState.cs", "WorkerEvents.cs", "PauseResult.cs");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task EmitCommandsDefaultOrTrue_EmitsTheCommandsFile(bool? emitCommands)
    {
        var files = await Emit(emitCommands);

        files.Should().ContainKey("WorkerCommands.cs");
    }

    [Fact]
    public async Task ACommandWithoutSideEffect_NamesNone()
    {
        var commands = (await Emit(emitCommands: true))["WorkerCommands.cs"];

        commands.Should().Contain("/// Side effect: Hired\n");
        commands.Should().Contain("/// Returns: PauseResult\n/// </summary>\npublic sealed record CanPause()");
    }

    [Fact]
    public async Task ValueTypes_ArePartial()
    {
        var files = await Emit(emitCommands: false);

        files["PauseResult.cs"].Should().Contain("public sealed partial record PauseResult(");
    }
}
