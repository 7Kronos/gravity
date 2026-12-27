using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Gravity.Dsl.Cli;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests.Emitter.Versions;

/// <summary>
/// Every built-in emitter on one model where an entity, a type and an enum have two majors,
/// used across files and namespaces.
/// </summary>
public sealed class TwoMajorsTests
{
    private const string Shared = """
        namespace shared;

        type Money version 1 { value: Decimal; unit: Unit@1; }
        type Money version 2 deprecates version 1 {
            amount: Decimal;
            unit: Unit@2;
            migrate { rename value to amount; }
        }
        enum Unit version 1 { Eur, Usd }
        enum Unit version 2 deprecates version 1 { Euro, Usd migrate { rename Eur to Euro; } }
        type Receipt version 1 { ok: Boolean; }

        """;

    private const string People = """
        namespace hr;
        import "shared.gravity";

        entity Employee version 1 {
            identity id: UUID;
            relations { boss: Employee@1? cardinality one; }
            properties { pay: Money@1; history: Map<String, Money@1[]>; }
            lifecycle { states { In, Out; } transitions { In -> Out on Left; } }
            events { Left { last: Money@1; }; }
            commands { Raise(by: Money@1) returns Money@1 with side_effect Left; }
        }

        entity Employee version 2 deprecates version 1 {
            identity id: String;
            relations { boss: Employee@2? cardinality one; first: Employee@1 cardinality one; }
            properties { pay: Money@2; history: Map<String, Money@2[]>; }
            lifecycle { states { In, Out; } transitions { In -> Out on Left; } }
            events { Left { last: Money@2; }; }
            commands { Raise(by: Money@2) returns Money@2 with side_effect Left; }
            migrate { change id by hand; change relation boss by hand; add relation first by hand; }
        }

        entity Badge version 3 {
            identity id: UUID;
            relations { owner: Employee@2 cardinality one; }
            commands { Print() returns Receipt; }
        }

        """;

    private static ModelDirectory Model()
    {
        var model = new ModelDirectory(People, "people.gravity");
        model.Write(Shared, "shared.gravity");
        return model.Must("create");
    }

    private static string Config(string emitter, string rest) => "emitters:\n  " + emitter + ":\n    enabled: true\n    output: \"out\"\n" + rest;

    private static string[] Properties(Type type) => type.GetProperties()
        .Where(p => p.Name != "EqualityContract").Select(p => p.Name + ": " + p.PropertyType.Name).ToArray();

    [Fact]
    public async Task CSharp_WithPastMajors_CompilesEveryMajorUnderItsPermanentName()
    {
        using var model = Model();
        var files = await model.Gen("csharp", Config("csharp", "    past_majors: true\n"));
        var assembly = GeneratedCode.Compile(files);
        assembly.GetExportedTypes().Select(t => t.FullName).Should().BeEquivalentTo(
            "shared.Money", "shared.MoneyV2", "shared.Unit", "shared.UnitV2", "shared.Receipt",
            "hr.Employee", "hr.EmployeeState", "hr.Left", "hr.Raise",
            "hr.EmployeeV2", "hr.EmployeeStateV2", "hr.LeftV2", "hr.RaiseV2",
            "hr.BadgeV3", "hr.BadgeStateV3", "hr.PrintV3");

        // Each major is made of what it pins.
        Properties(assembly.GetType("shared.Money")!).Should().Equal("Value: Decimal", "Unit: Unit");
        Properties(assembly.GetType("shared.MoneyV2")!).Should().Equal("Amount: Decimal", "Unit: UnitV2");
        assembly.GetType("hr.Employee")!.GetProperty("Pay")!.PropertyType.FullName.Should().Be("shared.Money");
        assembly.GetType("hr.EmployeeV2")!.GetProperty("Pay")!.PropertyType.FullName.Should().Be("shared.MoneyV2");
        assembly.GetType("hr.EmployeeV2")!.GetProperty("State")!.PropertyType.FullName.Should().Be("hr.EmployeeStateV2");
        assembly.GetType("hr.EmployeeV2")!.GetProperty("Boss")!.PropertyType.Should().Be(typeof(string));
        assembly.GetType("hr.EmployeeV2")!.GetProperty("First")!.PropertyType.Should().Be(typeof(Guid));
        assembly.GetType("hr.BadgeV3")!.GetProperty("Owner")!.PropertyType.Should().Be(typeof(string));
        files.Keys.Should().Contain("out/hr/EmployeeV2.cs").And.Contain("out/hr/EmployeeEventsV2.cs");
    }

    [Fact]
    public async Task CSharp_ByDefault_CompilesTheLatestMajorsAndWhatTheyPin()
    {
        using var model = new ModelDirectory("""
            namespace hr;
            type Money version 1 { value: Decimal; }
            type Money version 2 deprecates version 1 { amount: Decimal; migrate { rename value to amount; } }
            type Old version 1 { a: Int; }
            type Old version 2 deprecates version 1 { a: Int; }
            entity Employee version 1 { identity id: UUID; properties { pay: Money@1; old: Old@1; } }
            entity Employee version 2 deprecates version 1 {
                identity id: UUID;
                properties { pay: Money@2; bonus: Money@1; }
                migrate { remove old by hand; add bonus by hand; }
            }

            """).Must("create");
        var assembly = GeneratedCode.Compile(await model.Gen("csharp"));
        assembly.GetExportedTypes().Select(t => t.Name).Should().BeEquivalentTo(
            "Money", "MoneyV2", "OldV2", "EmployeeV2", "EmployeeStateV2");
    }

    /// <summary>A single version keeps the plain name it always had, whatever its number.</summary>
    [Fact]
    public async Task CSharp_ByDefault_DoesNotRenameASingleVersion()
    {
        using var model = new ModelDirectory("entity Employee version 3 { identity id: UUID; }\n").Must("create");
        GeneratedCode.Compile(await model.Gen("csharp")).GetExportedTypes().Select(t => t.Name)
            .Should().BeEquivalentTo("Employee", "EmployeeState");
    }

    /// <summary>Major 1 is gone, and major 2 still answers to the name it was given beside it.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("    past_majors: true\n")]
    public async Task CSharp_KeepsTheNameOfAMajor_OnceTheOthersAreRetired(string option)
    {
        const string first = "type Money version 1 { a: Int; }\nentity Order version 1 { identity id: UUID; properties { m: Money@1; } }\n";
        const string second = "type Money version 2 deprecates version 1 { a: Int; }\n"
            + "entity Order version 2 deprecates version 1 { identity id: UUID; properties { m: Money@2; } }\n";
        using var model = new ModelDirectory(first + second).Must("create").Must("ship");
        string[] Names(System.Collections.Generic.IReadOnlyDictionary<string, string> files) => GeneratedCode.Compile(files)
            .GetExportedTypes().Select(t => t.Name).Where(n => n.EndsWith("V2", StringComparison.Ordinal) || option.Length == 0).ToArray();

        var before = Names(await model.Gen("csharp", Config("csharp", option)));
        before.Should().BeEquivalentTo("MoneyV2", "OrderV2", "OrderStateV2");
        model.Write(second.Replace(" deprecates version 1", ""));
        model.Must("retire", "Order@1");
        Names(await model.Gen("csharp", Config("csharp", option))).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData("type MoneyV2 version 1 { a: Int; }", "type Money version 1 { a: Int; }\ntype Money version 2 deprecates version 1 { a: Int; }")]
    [InlineData("type EmployeeStateV2 version 1 { a: Int; }", "entity Employee version 1 { identity id: UUID; }\nentity Employee version 2 deprecates version 1 { identity id: UUID; }")]
    public async Task CSharp_RefusesTwoDeclarationsUnderOneName(string declared, string majors)
    {
        using var model = new ModelDirectory(declared + "\n" + majors + "\n").Must("create");
        model.Write("entity Filler version 1 { identity id: UUID; }\n", "filler.gravity");
        model.Must("accept");
        System.IO.File.WriteAllText(System.IO.Path.Combine(model.Root, ".gravity.yaml"), Config("csharp", "    past_majors: true\n"));
        string output = System.IO.Path.Combine(model.Root, "out");
        var result = await CompilerPipeline.Gen(model.Root, output, new DateOnly(2026, 1, 1), new[] { "csharp" });
        result.Success.Should().BeFalse();
        result.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("CSE001");
        System.IO.Directory.GetFiles(model.Root, "*.cs", System.IO.SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task JsonSchema_RefersToThePinnedMajor()
    {
        using var model = Model();
        var files = await model.Gen("json-schema", Config("json-schema", ""));
        string At(string name) => files.Single(f => f.Key.EndsWith("/" + name, StringComparison.Ordinal)).Value;
        At("Employee.v1.json").Should().Contain("Money.v1.json").And.NotContain("v2.json");
        At("Employee.v2.json").Should().Contain("Money.v2.json").And.NotContain("Money.v1.json");
        At("Money.v2.json").Should().Contain("Unit.v2.json");
        At("Badge.json").Should().Contain("Receipt.json");

        // Nothing points at a file that is not there.
        foreach (var (path, body) in files)
        {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(body, "\"\\$ref\": \"([^#\"]+)\""))
            {
                var target = new Uri(new Uri("file:///" + path), m.Groups[1].Value).AbsolutePath.TrimStart('/');
                files.Keys.Should().Contain(target, because: path + " refers to it");
            }
        }
    }

    [Fact]
    public async Task PostgresDdl_GivesEachMajorItsOwnObjects()
    {
        using var model = Model();
        var files = await model.Gen("postgres-ddl", Config("postgres-ddl", ""));
        string At(string name) => files.Single(f => f.Key.Contains("schema/", StringComparison.Ordinal) && f.Key.EndsWith("/" + name, StringComparison.Ordinal)).Value;
        At("Employee.v1.sql").Should().Contain("money_v1").And.Contain("employee_v1").And.NotContain("_v2");
        At("Employee.v2.sql").Should().Contain("pay public.money_v2")
            .And.Contain("first_id UUID").And.Contain("boss_id TEXT")
            .And.Contain("REFERENCES public.employee_v1(").And.Contain("REFERENCES public.employee_v2(");
        At("Badge.sql").Should().Contain("owner_id TEXT").And.Contain("REFERENCES public.employee_v2(");
        files.Where(f => f.Key.Contains("migrations/", StringComparison.Ordinal)).Select(f => f.Value)
            .Should().OnlyContain(sql => !sql.Contains("ADD COLUMN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Outline_WritesOneFilePerMajor()
    {
        using var model = Model();
        var files = await model.Gen("outline", Config("outline", ""));
        files.Keys.Select(k => k[(k.LastIndexOf('/') + 1)..]).Should().BeEquivalentTo(
            "Employee.v1.md", "Employee.v2.md", "Money.v1.md", "Money.v2.md", "Unit.v1.md", "Unit.v2.md", "Badge.md", "Receipt.md");
        files.Single(f => f.Key.EndsWith("Employee.v2.md", StringComparison.Ordinal)).Value
            .Should().Contain("returns: Money@2").And.Contain("Employee@1");
    }
}
