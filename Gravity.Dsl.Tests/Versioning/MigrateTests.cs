using System.Linq;
using FluentAssertions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests.Versioning;

/// <summary>
/// ADR 0001, decision 5: two majors coexist only when every difference between them is
/// derived or declared, in both directions.
/// </summary>
public sealed class MigrateTests
{
    private static string Types(string v1, string v2, string migrate = "") =>
        "type T version 1 { " + v1 + " }\ntype T version 2 deprecates version 1 { " + v2
        + (migrate.Length > 0 ? " migrate { " + migrate + " }" : "") + " }\n";

    private static string Enums(string v1, string v2, string migrate = "") =>
        "enum T version 1 { " + v1 + " }\nenum T version 2 deprecates version 1 { " + v2
        + (migrate.Length > 0 ? " migrate { " + migrate + " }" : "") + " }\n";

    private static string Entities(string v1, string v2, string migrate = "") =>
        "type R version 1 { ok: Boolean; }\ntype Q version 1 { ok: Boolean; }\n"
        + "entity T version 1 { identity id: UUID; " + v1 + " }\n"
        + "entity T version 2 deprecates version 1 { identity id: UUID; " + v2
        + (migrate.Length > 0 ? " migrate { " + migrate + " }" : "") + " }\n";

    private static string[] Rules(string source) => ModelDirectory.Compile(source).Diagnostics
        .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.RuleId).ToArray();

    private static DeclMigration Plan(string source, string name = "T")
    {
        var (model, diagnostics) = ModelDirectory.Compile(source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty(because: ModelDirectory.Text(diagnostics));
        return model!.Migrations[new DeclKey(name, 2)];
    }

    private static string Render(Conversion c) => c.Kind + (c.Value is null ? "" : " " + Compiler.Parsing.SourceWriter.Literal(c.Value));

    private static string Render(MemberMigration m) => (m.From ?? "-") + ">" + (m.To ?? "-") + " " + Render(m.Up) + "/" + Render(m.Down);

    // ------- what needs no declaration -------

    [Theory]
    [InlineData("a: Int;", "a: Int;", "a>a Same/Same")]
    [InlineData("a: Int;", "a: Int; b: Int?;", "a>a Same/Same", "->b Value null/Dropped")]
    [InlineData("a: Int;", "a: Int; b: Int = 3;", "a>a Same/Same", "->b Value 3/Dropped")]
    public void DerivedDifferences_NeedNoStep(string v1, string v2, params string[] plan)
    {
        Plan(Types(v1, v2)).Members.Select(Render).Should().Equal(plan);
    }

    // ------- each undeclared difference is named -------

    [Theory]
    [InlineData("a: Int; b: Int;", "a: Int;", "VAL020")]
    [InlineData("a: Long;", "a: Int;", "VAL021")]
    [InlineData("a: Int;", "a: Int; b: Int;", "VAL032")]
    [InlineData("a: Int;", "a: Long;", "VAL033")]
    [InlineData("a: Int;", "a: Int?;", "VAL033")]
    [InlineData("a: Int;", "a: Int[];", "VAL033")]
    [InlineData("a: Map<String, Int>;", "a: Map<String, String>;", "VAL033")]
    public void UndeclaredTypeDifference_IsAnError(string v1, string v2, string rule)
    {
        var found = ModelDirectory.Compile(Types(v1, v2)).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        found.Should().ContainSingle(because: ModelDirectory.Text(found));
        found[0].RuleId.Should().Be(rule);
        found[0].Message.Should().Contain("'migrate' block of T@2");
    }

    [Fact]
    public void EveryUndeclaredDifference_IsReported()
    {
        Rules(Types("a: Int; b: Int; c: Long;", "c: Int; d: Int;")).Should().BeEquivalentTo("VAL020", "VAL020", "VAL021", "VAL032");
    }

    [Theory]
    [InlineData("commands { C() returns R; }", "commands { C() returns Q; }", "VAL036")]
    [InlineData("events { E { }; } commands { C() returns R; }", "events { E { }; } commands { C() returns R with side_effect E; }", "VAL036")]
    [InlineData("events { E { a: Int; }; }", "events { E { }; }", "VAL020")]
    [InlineData("events { E { }; }", "events { E { a: Int; }; }", "VAL032")]
    [InlineData("events { E { }; }", "", "VAL024")]
    [InlineData("commands { C() returns R; }", "", "VAL023")]
    [InlineData("commands { C() returns R; }", "commands { C(a: Int) returns R; }", "VAL026")]
    [InlineData("lifecycle { states { A, B; } }", "lifecycle { states { A; } }", "VAL022")]
    [InlineData("lifecycle { states { A; } }", "lifecycle { states { A, B; } }", "VAL035")]
    [InlineData("relations { r: T@1 cardinality one; }", "", "VAL020")]
    [InlineData("", "relations { r: T@2 cardinality one; }", "VAL032")]
    [InlineData("properties { a: Int; }", "properties { a: String; }", "VAL033")]
    public void UndeclaredEntityDifference_IsAnError(string v1, string v2, string rule)
    {
        Rules(Entities(v1, v2)).Should().Equal(rule);
    }

    [Theory]
    [InlineData("A, B", "A", "VAL034")]
    [InlineData("A", "A, B", "VAL035")]
    public void UndeclaredEnumDifference_IsAnError(string v1, string v2, string rule)
    {
        Rules(Enums(v1, v2)).Should().Equal(rule);
    }

    // ------- declared -------

    [Fact]
    public void Rename_IsDerivedBothWays()
    {
        Plan(Types("a: Int;", "b: Int;", "rename a to b;")).Members.Select(Render).Should().Equal("a>b Same/Same");
    }

    [Fact]
    public void SwapOfTwoNames_IsTwoRenames()
    {
        Plan(Types("a: Int; b: String;", "a: String; b: Int;", "rename a to b; rename b to a;"))
            .Members.Select(Render).Should().Equal("a>b Same/Same", "b>a Same/Same");
    }

    [Theory]
    [InlineData("rename a to b;", "VAL021")]
    [InlineData("rename a to b up by hand;", "VAL021")]
    [InlineData("rename a to b by hand;", null)]
    public void RenameWithTypeChange_NeedsTheConversionItCannotDerive(string step, string? rule)
    {
        Rules(Types("a: String;", "b: Date;", step)).Should().Equal(rule is null ? System.Array.Empty<string>() : new[] { rule });
    }

    [Fact]
    public void Widening_IsDerivedInOneDirectionOnly()
    {
        Plan(Types("a: Int;", "a: Decimal;", "change a down by hand;")).Members.Select(Render)
            .Should().Equal("a>a Convert/HandWritten");
        Rules(Types("a: Int;", "a: Decimal;", "change a up by hand;")).Should().Equal("VAL033");
    }

    [Fact]
    public void AddAndRemove_CarryTheValuesOfTheOtherSide()
    {
        Plan(Types("a: Int; old: String;", "a: Int; country: String;", "add country = \"FR\"; remove old = \"n/a\";"))
            .Members.Select(Render).Should().Equal(
                "a>a Same/Same", "old>- Dropped/Value \"n/a\"", "->country Value \"FR\"/Dropped");
    }

    /// <summary>A name dropped and taken by something unrelated is not the same field.</summary>
    [Fact]
    public void RemoveThenAddUnderTheSameName_AreTwoMembers()
    {
        Plan(Types("a: Int;", "a: String;", "remove a = 0; add a = \"x\";")).Members.Select(Render)
            .Should().Equal("a>- Dropped/Value 0", "->a Value \"x\"/Dropped");
    }

    [Fact]
    public void NameTakenByAnother_LeavesTheOldOneUndeclared()
    {
        Rules(Types("a: Int; b: Int;", "a: Int;", "rename b to a;")).Should().Equal("VAL020");
    }

    /// <summary>Same type, other meaning: nothing can derive it, so it can be declared.</summary>
    [Fact]
    public void ChangeOfMeaning_IsDeclaredByHand()
    {
        Plan(Types("a: Int;", "a: Int;", "change a by hand;")).Members.Select(Render).Should().Equal("a>a HandWritten/HandWritten");
    }

    [Theory]
    [InlineData("rename x to a;")]
    [InlineData("rename a to x;")]
    [InlineData("remove x = 1;")]
    [InlineData("add x = 1;")]
    [InlineData("add a = 1;")]
    [InlineData("remove a = 1;")]
    [InlineData("change x by hand;")]
    [InlineData("change a;")]
    [InlineData("rename a to a; remove a = 1;")]
    [InlineData("remove relation a = null;")]
    [InlineData("rename state A to B;")]
    [InlineData("remove event E;")]
    [InlineData("change returns by hand;")]
    public void StepThatDescribesNothing_IsVal037(string step)
    {
        Rules(Types("a: Int;", "a: Int;", step)).Should().Contain("VAL037");
    }

    [Fact]
    public void MigrateWithoutDeprecates_IsVal037()
    {
        Rules("type T version 1 { a: Int; migrate { add a = 1; } }\n").Should().Equal("VAL037");
    }

    // ------- types and enums that carry versions themselves -------

    private const string TwoMoneys = """
        type Money version 1 { value: Decimal; }
        type Money version 2 deprecates version 1 { amount: Decimal; migrate { rename value to amount; } }

        """;

    [Theory]
    [InlineData("Money@1", "Money@2")]
    [InlineData("Money@1?", "Money@2?")]
    [InlineData("Money@1[]", "Money@2[]")]
    [InlineData("Map<String, Money@1>", "Map<String, Money@2>")]
    [InlineData("Map<String, Money@1[]>", "Map<String, Money@2[]>")]
    public void RaisedPin_ConvertsThroughTheMigrationOfTheType(string v1, string v2)
    {
        Plan(TwoMoneys + Types("a: " + v1 + ";", "a: " + v2 + ";")).Members.Select(Render).Should().Equal("a>a Convert/Convert");
    }

    [Fact]
    public void LoweredPin_IsNotDerived()
    {
        Rules(TwoMoneys + Types("a: Money@2;", "a: Money@1;")).Should().Equal("VAL021");
        Rules(TwoMoneys + Types("a: Money@2;", "a: Money@1;", "change a by hand;")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("type H version 1 { a: Money; }")]
    [InlineData("type H version 1 { a: Map<String, Money>; }")]
    [InlineData("type H version 1 { a: Money[]; }")]
    [InlineData("entity H version 1 { identity id: UUID; commands { C() returns Money; } }")]
    [InlineData("entity H version 1 { identity id: UUID; events { E { m: Money?; }; } }")]
    public void UnpinnedReferenceToSeveralVersions_IsRes007(string holder)
    {
        Rules(TwoMoneys + holder + "\n").Should().Equal("RES007");
    }

    [Fact]
    public void UnpinnedRelationToSeveralVersions_IsRes007()
    {
        Rules(Entities("", "") + "entity H version 1 { identity id: UUID; relations { t: T cardinality one; } }\n").Should().Equal("RES007");
    }

    [Fact]
    public void ReturnsAndRelations_BindToThePinnedMajor()
    {
        var (model, diagnostics) = ModelDirectory.Compile(TwoMoneys + Entities("", "")
            + "entity H version 1 { identity id: UUID; relations { t: T@1 cardinality one; } commands { C() returns Money@1; } }\n");
        diagnostics.Should().BeEmpty();
        var holder = (EntityDecl)model!.Declarations[new DeclKey("H", 1)];
        model.Bindings.TargetOf(holder.Relations[0]).Should().Be(new DeclKey("T", 1));
        model.Bindings.AnswerOf(holder.Commands[0]).Should().Be(new DeclKey("Money", 1));
    }

    [Fact]
    public void ReturnsOfAMissingMajor_IsRes003()
    {
        Rules(TwoMoneys + "entity H version 1 { identity id: UUID; commands { C() returns Money@7; } }\n").Should().Equal("RES003");
    }

    [Fact]
    public void TwoVersionsOfATypeWithoutAChain_IsRes004()
    {
        Rules("type T version 1 { a: Int; }\ntype T version 2 { a: Int; }\n").Should().Equal("RES004");
    }

    [Fact]
    public void EnumValues_FollowRenamesAndFallbacks()
    {
        Plan(Enums("Live, Old, Kept", "Active, Kept, Gone fallback Paused, Paused fallback Active", "rename Live to Active; remove Old = Kept;"))
            .Members.Select(Render).Should().Equal(
                "Live>Active Same/Same", "Old>- Value Kept/Dropped", "Kept>Kept Same/Same",
                "->Gone Dropped/Value Live", "->Paused Dropped/Value Live");
    }

    /// <summary>The new value of that name is another one, so it owes a fallback like any addition.</summary>
    [Fact]
    public void EnumValueReplacedUnderTheSameName_NeedsItsOwnFallback()
    {
        Rules(Enums("A, B, C", "A, B", "remove B = A; rename C to B;")).Should().BeEmpty();
        Rules(Enums("A, B, C", "A, B", "rename C to B;")).Should().Equal("VAL020");
    }

    [Theory]
    [InlineData("A, B fallback X")]
    [InlineData("A, B fallback B")]
    [InlineData("A, B fallback C, C fallback B")]
    public void BadFallback_IsVal039(string values)
    {
        Rules("enum T version 1 { " + values + " }\n").Distinct().Should().Equal("VAL039");
    }

    [Fact]
    public void RemovedValue_MustBeReplacedByAnExistingOne()
    {
        Rules(Enums("A, B", "A", "remove B = C;")).Should().Equal("VAL038");
    }

    // ------- literals -------

    [Theory]
    [InlineData("Int", "\"x\"")]
    [InlineData("Int", "99999999999")]
    [InlineData("Int", "1.5")]
    [InlineData("Int", "null")]
    [InlineData("Int", "[]")]
    [InlineData("Int[]", "1")]
    [InlineData("Map<String, Int>", "[]")]
    [InlineData("Boolean", "1")]
    [InlineData("Date", "\"2026-13-01\"")]
    [InlineData("DateTime", "\"2026-01-01\"")]
    [InlineData("UUID", "\"nope\"")]
    [InlineData("E", "C")]
    [InlineData("E", "\"A\"")]
    [InlineData("V", "{}")]
    public void DefaultOfAnotherType_IsVal038(string type, string literal)
    {
        Rules("enum E version 1 { A, B }\ntype V version 1 { a: Int; }\ntype T version 1 { x: " + type + " = " + literal + "; }\n")
            .Should().Equal("VAL038");
    }

    [Theory]
    [InlineData("Int", "-5")]
    [InlineData("Long", "99999999999")]
    [InlineData("Decimal", "1.50")]
    [InlineData("Decimal", "2")]
    [InlineData("String", "\"a \\\"quoted\\\" one\"")]
    [InlineData("Boolean", "false")]
    [InlineData("Date", "\"2026-01-31\"")]
    [InlineData("DateTime", "\"2026-01-31T10:00:00Z\"")]
    [InlineData("UUID", "\"7f2c1b1e-7a53-4d0c-9a53-0c1d2e3f4a5b\"")]
    [InlineData("E", "B")]
    [InlineData("V?", "null")]
    [InlineData("V[]", "[]")]
    [InlineData("Map<String, V>", "{}")]
    public void DefaultOfItsType_IsAccepted(string type, string literal)
    {
        Rules("enum E version 1 { A, B }\ntype V version 1 { a: Int; }\ntype T version 1 { x: " + type + " = " + literal + "; }\n")
            .Should().BeEmpty();
    }

    [Fact]
    public void MigrateValues_AreCheckedAgainstTheTypeOnTheirSide()
    {
        Rules(Types("a: Int;", "b: String;", "add b = 1; remove a = \"x\";")).Should().Equal("VAL038", "VAL038");
    }

    // ------- entities -------

    [Fact]
    public void EntityPlan_CoversEveryPart()
    {
        var plan = Plan(Entities(
            """
            relations { boss: T@1? cardinality one; }
            properties { pay: Int; }
            lifecycle { states { In, Out; } transitions { In -> Out on Left; } }
            events { Left { why: String; }; Noise { }; }
            commands { Fire(why: String) returns R with side_effect Left; }
            """,
            """
            relations { manager: T@2? cardinality one; }
            properties { salary: Int; }
            lifecycle { states { In, Gone; } transitions { In -> Gone on Departed; } }
            events { Departed { reason: String; }; }
            commands { Dismiss(why: String, now: Boolean = true) returns Q with side_effect Departed; }
            """,
            """
            rename pay to salary;
            rename relation boss to manager;
            rename state Out to Gone;
            rename event Left to Departed { rename why to reason; }
            remove event Noise;
            rename command Fire to Dismiss { change returns by hand; }
            """));

        plan.Members.Select(Render).Should().Equal("id>id Same/Same", "pay>salary Same/Same");
        plan.Relations.Select(Render).Should().Equal("boss>manager Same/Same");
        plan.States.Select(Render).Should().Equal("In>In Same/Same", "Out>Gone Same/Same");
        plan.Events.Select(e => e.From + ">" + e.To).Should().Equal("Left>Departed", "Noise>");
        plan.Events[0].Members.Select(Render).Should().Equal("why>reason Same/Same");
        plan.Commands.Should().ContainSingle();
        plan.Commands[0].Members.Select(Render).Should().Equal("why>why Same/Same", "->now Value true/Dropped");
        Render(plan.Commands[0].Answer!).Should().Be("R>Q HandWritten/HandWritten");
    }

    [Fact]
    public void ChangedIdentity_IsReportedUnlessDeclared()
    {
        const string v1 = "entity X version 1 { identity id: UUID; }\n";
        Rules(v1 + "entity X version 2 deprecates version 1 { identity code: String; }\n").Should().Equal("VAL020");
        Rules(v1 + "entity X version 2 deprecates version 1 { identity code: String; migrate { rename id to code by hand; } }\n")
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("identity id: UUID; properties { code: String; }", "identity code: String; properties { id: UUID; }", "", false)]
    [InlineData("identity id: UUID; properties { code: String; }", "identity code: String; properties { id: UUID; }", "change code by hand;", true)]
    [InlineData("identity id: UUID; properties { code: UUID; }", "identity code: UUID; properties { old: UUID; }", "rename id to old;", false)]
    [InlineData("identity id: UUID; properties { code: UUID; }", "identity code: UUID;", "remove id by hand;", true)]
    [InlineData("identity id: UUID; properties { code: UUID; }", "identity id: UUID; properties { old: UUID; }", "rename code to id; rename id to old;", true)]
    public void IdentityMovedToAnotherField_MustBeDeclared(string v1, string v2, string migrate, bool declared)
    {
        var errors = ModelDirectory.Compile("entity X version 1 { " + v1 + " }\nentity X version 2 deprecates version 1 { " + v2
            + " migrate { " + migrate + " } }\n").Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (declared)
        {
            errors.Should().BeEmpty(because: ModelDirectory.Text(errors));
            return;
        }
        var error = errors.Should().ContainSingle(because: ModelDirectory.Text(errors)).Which;
        error.RuleId.Should().Be("VAL020");
        error.Message.Should().Contain("identity 'id' became 'code'").And.Contain("change code by hand");
    }

    [Fact]
    public void StepsOfAnEventThatIsNotOnBothSides_AreVal037()
    {
        Rules(Entities("events { E { }; }", "events { E { }; F { }; }", "event F { add a = 1; }")).Should().Equal("VAL037");
    }

    [Theory]
    [InlineData("type T version 1 { a: Int; a: Int; }")]
    [InlineData("enum T version 1 { A, A }")]
    [InlineData("entity T version 1 { identity id: UUID; properties { id: Int; } }")]
    [InlineData("entity T version 1 { identity id: UUID; events { E { }; E { }; } }")]
    public void RepeatedMember_IsRes008(string source)
    {
        Rules(source + "\n").Should().Equal("RES008");
    }

    /// <summary>A broken model must give diagnostics, never an exception out of the plan.</summary>
    [Theory]
    [InlineData("type T version 1 { a: Missing; }\ntype T version 2 deprecates version 1 { a: Missing@2; }")]
    [InlineData("type T version 2 deprecates version 2 { a: Int; }")]
    [InlineData("type T version 2 deprecates version 9 { a: Int; }")]
    [InlineData("type T version 1 { a: T@2; }\ntype T version 2 deprecates version 1 { a: T@1; }")]
    [InlineData("type T version 1 { a: Int; }\nenum T version 2 deprecates version 1 { A }")]
    public void BrokenModel_GivesDiagnostics(string source)
    {
        Rules(source + "\n").Should().NotBeEmpty();
    }
}
