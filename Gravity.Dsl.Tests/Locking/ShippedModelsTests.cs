using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.IntegrationHarness.Shared;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests.Locking;

/// <summary>The models of this repository and their committed locks agree.</summary>
public sealed class ShippedModelsTests
{
    private static string Repo(params string[] parts) =>
        Path.GetFullPath(Path.Combine(new[] { SamplesLoader.RegistrySamplesDir(), "..", ".." }.Concat(parts).ToArray()));

    [Theory]
    [InlineData("samples", "registry")]
    [InlineData("Playground", "Gravity.Playground.HrDemo")]
    [InlineData("tests", "fixtures", "cli_plugin")]
    public void CommittedLock_IsWhatGravcWrites(params string[] path)
    {
        using var model = new ModelDirectory();
        foreach (var f in Directory.GetFiles(Repo(path), "*.gravity")) model.Write(File.ReadAllText(f), Path.GetFileName(f));
        model.Must("create").Lock.Should().Be(File.ReadAllText(Path.Combine(Repo(path), "gravity.lock")).Replace("\r\n", "\n"));
    }

    [Fact]
    public void HarnessLock_IsWhatGravcWrites()
    {
        using var model = new ModelDirectory(Fixtures.MinimalEmployeeGravity, "Employee.gravity");
        model.Must("create").Lock.Should().Be(Fixtures.MinimalEmployeeLock);
    }

    [Fact]
    public async Task VersionedExampleOfTheSkill_IsCanonicalAndCompiles()
    {
        string source = File.ReadAllText(Repo("skills", "gravity-dsl", "examples", "versioned.gravity")).Replace("\r\n", "\n");
        SourceWriter.Write(Parser.Parse("versioned.gravity", source).File!).Should().Be(source);
        using var model = new ModelDirectory(source);
        (await model.Must("create").Check()).Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        GeneratedCode.Compile(await model.Gen("csharp"));
    }
}
