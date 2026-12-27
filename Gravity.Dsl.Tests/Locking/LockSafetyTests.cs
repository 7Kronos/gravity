using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Cli;
using Gravity.Dsl.Compiler.Locking;
using Gravity.Dsl.Compiler.Versioning;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests.Locking;

/// <summary>
/// The ways a shipped shape could change, or be forgotten, without anybody deciding it: a
/// merge, a lock that moved or was deleted, a version number used twice.
/// </summary>
public sealed class LockSafetyTests
{
    private static string Order(string version, string properties, string more = "") =>
        "namespace shop;\n\nentity Order version " + version + " { identity id: UUID; properties { " + properties + " } " + more + " }\n";

    private static ModelDirectory Shipped(string source) => new ModelDirectory(source).Must("create").Must("ship");

    private static async Task<string> Refused(ModelDirectory model, string rule)
    {
        var built = await model.Check();
        var accepted = model.Run("accept");
        foreach (var diagnostics in new[] { built, accepted.Diagnostics })
        {
            diagnostics.Select(d => d.RuleId).Distinct().Should().Equal(new[] { rule }, because: ModelDirectory.Text(diagnostics));
        }
        accepted.Success.Should().BeFalse();
        accepted.Notes.Should().BeEmpty();
        return ModelDirectory.Text(built);
    }

    /// <summary>What git writes when each side changed other lines: no conflict, both changes.</summary>
    private static string Merge(string origin, string ours, string theirs)
    {
        string[] o = origin.Split('\n'), a = ours.Split('\n'), b = theirs.Split('\n');
        a.Should().HaveSameCount(o);
        b.Should().HaveSameCount(o);
        return string.Join("\n", o.Select((line, i) =>
        {
            (a[i] == line || b[i] == line).Should().BeTrue(because: "line " + i + " must not conflict");
            return a[i] == line ? b[i] : a[i];
        }));
    }

    // ------- merges -------

    [Fact]
    public async Task ShipMergedWithAnEditOfTheSameContract_IsRefused()
    {
        using var model = new ModelDirectory(Order("1", "a: Int; b: Int;")).Must("create");
        string origin = model.Lock;
        string shipped = model.Must("ship").Lock;
        File.WriteAllText(model.LockPath, origin);
        model.Write(Order("1", "a: Int; b: String;"));
        string edited = model.Must("accept").Lock;

        string merged = Merge(origin, shipped, edited);
        File.WriteAllText(model.LockPath, merged);
        (await Refused(model, "LOCK002")).Should().Contain("shape of shop.Order 1.0 is not the one that shipped")
            .And.Contain("from the side that shipped it");
        model.Run("ship").Success.Should().BeFalse();
        model.Lock.Should().Be(merged);
    }

    [Fact]
    public async Task ShippedBaseOfAMinor_IsProtectedToo()
    {
        using var model = Shipped(Order("1", "a: Int; b: Int; s: S;") + "type S version 1 { x: Int; }\n");
        model.Write(Order("1.1", "a: Int; b: Int; c: Int?; s: S;") + "type S version 1 { x: Int; }\n");
        string text = model.Must("accept").Lock;

        // In the block of the shipped shape, then in a declaration both shapes share.
        int inner = text.IndexOf("shipped 1.0", StringComparison.Ordinal);
        File.WriteAllText(model.LockPath, text[..inner] + text[inner..].Replace("b: Int;", "b: Long;"));
        (await Refused(model, "LOCK002")).Should().Contain("from the side that shipped it");
        File.WriteAllText(model.LockPath, text.Replace("x: Int;", "x: Long;"));
        (await Refused(model, "LOCK002")).Should().Contain("from the side that shipped it");
    }

    [Fact]
    public async Task ShippedBase_MustBeTheMinorBefore()
    {
        using var model = Shipped(Order("1", "a: Int;"));
        model.Write(Order("1.1", "a: Int; c: Int?;"));
        string text = model.Must("accept").Lock;
        File.WriteAllText(model.LockPath, text.Replace("Order 1.1 unshipped", "Order 1.2 unshipped").Replace("version 1.1 {", "version 1.2 {"));
        (await Refused(model, "LOCK002")).Should().Contain("cannot have shipped 1.0 under 1.2");
    }

    [Fact]
    public async Task ConflictMarkers_SayWhichSideToKeep()
    {
        using var model = Shipped(Order("1", "a: Int;"));
        File.WriteAllText(model.LockPath, model.Lock.Replace("\ncontract", "\n<<<<<<< ours\ncontract"));
        (await Refused(model, "LOCK002")).Should().Contain("where it is shipped, or has the higher shipped minor")
            .And.Contain("every `retired` line of both sides");
    }

    // ------- what accept writes, every command reads -------

    [Theory]
    [InlineData("a: Int; kind: Kind?;", "enum Kind version 1 { A, B }")]
    [InlineData("a: Int; kind: Kind = A;", "enum Kind version 1 { A, B }")]
    [InlineData("a: Int; part: Part?;", "type Part version 1 { kind: Kind; }\nenum Kind version 1 { A, B }")]
    public async Task MinorThatBringsANewDeclaration_LeavesAReadableLock(string properties, string declarations)
    {
        using var model = Shipped(Order("1", "a: Int;"));
        model.Write(Order("1.1", properties) + declarations + "\n");
        (await model.Must("accept").Check()).Should().BeEmpty();
        string accepted = model.Lock;
        model.Must("accept").Lock.Should().Be(accepted);
        (await model.Must("ship").Check()).Should().BeEmpty();
    }

    [Fact]
    public async Task RelationMovedToAnotherMajor_LeavesAReadableLock()
    {
        const string people = "entity Person version 1 { identity id: UUID; }\n";
        const string next = "entity Person version 2 deprecates version 1 { identity id: UUID; }\n";
        using var model = Shipped(Order("1", "a: Int;", "relations { by: Person cardinality one; }") + people);
        model.Write(Order("1.1", "a: Int;", "relations { by: Person@2 cardinality one; }") + people + next);
        var found = await model.Must("accept").Check();
        found.Should().BeEmpty(because: ModelDirectory.Text(found));
        (await model.Must("ship").Check()).Should().BeEmpty();
    }

    [Fact]
    public async Task EntityKnownByItsIdentityThenReturned_LeavesAReadableLock()
    {
        const string person = "entity Person version 1 { identity id: UUID; properties { k: Kind; } lifecycle { states { In, Out; } transitions { In -> Out on Left; } } events { Left { }; } }\nenum Kind version 1 { A, B }\n";
        const string relation = "relations { by: Person cardinality one; } ";
        using var model = Shipped(Order("1", "a: Int;", relation) + person);
        model.Write(Order("1.1", "a: Int;", relation + "commands { Who() returns Person; }") + person);
        (await model.Must("accept").Check()).Should().BeEmpty();
        (await model.Must("ship").Check()).Should().BeEmpty();
    }

    [Fact]
    public void LockThatWouldNotReadBack_IsNotWritten()
    {
        using var model = Shipped(Order("1", "a: Int;"));
        var file = LockFile.Read(model.LockPath, model.Lock, new List<Diagnostic>())!;
        var key = new DeclKey("shop.Order", 1);
        var entry = file.Entries[key];
        var stray = new EnumDecl("shop.Stray", 1, ImmutableArray.Create("A"), ImmutableArray<AnnotationDecl>.Empty, entry.Accepted.Declarations[key].Span);
        var broken = entry.Accepted with { Declarations = entry.Accepted.Declarations.Add(new DeclKey("shop.Stray", 1), stray) };
        string before = model.Lock;

        var diagnostics = new List<Diagnostic>();
        LockCommands.Write(new LockLocation(model.Root, null), file with { Entries = file.Entries.SetItem(key, entry with { Accepted = broken }) }, diagnostics)
            .Should().BeFalse();
        diagnostics.Should().ContainSingle().Which.Message.Should().Contain("was not written").And.Contain("not exactly its closure");
        model.Lock.Should().Be(before);
    }

    // ------- order -------

    [Fact]
    public async Task ReorderedMembers_AreTheSameContract()
    {
        const string rest = "enum S version 1 { A, B }\ntype T version 1 { x: Int; y: Int; }\n";
        using var model = Shipped(Order("1", "a: Int; b: T; s: S;",
            "relations { up: Order? cardinality one; down: Order cardinality many; } events { E { p: Int; q: Int; }; F { }; } commands { C(m: Int, n: Int) returns T; D() returns T; }") + rest);
        string once = model.Lock;
        model.Write(Order("1", "s: S; b: T; a: Int;",
            "relations { down: Order cardinality many; up: Order? cardinality one; } events { F { }; E { q: Int; p: Int; }; } commands { D() returns T; C(n: Int, m: Int) returns T; }")
            + rest.Replace("x: Int; y: Int;", "y: Int; x: Int;"));
        (await model.Check()).Should().BeEmpty();
        model.Must("accept").Lock.Should().Be(once);

        // Targets may number these.
        model.Write(Order("1.1", "a: Int; b: T; s: S;",
            "relations { up: Order? cardinality one; down: Order cardinality many; } events { E { p: Int; q: Int; }; F { }; } commands { C(m: Int, n: Int) returns T; D() returns T; }")
            + rest.Replace("A, B", "B, A"));
        await Refused(model, "LOCK005");
    }

    // ------- migration steps -------

    private const string FirstMajor = "namespace shop;\nentity Order version 1 { identity id: UUID; properties { a: Int; b: Int; m: Money@1; } }\n"
        + "type Money version 1 { v: Int; w: Int; }\n";

    private static string SecondMajor(string steps = "rename a to c; rename b to d; add n = 1;", string money = "rename v to x; rename w to y;") =>
        "entity Order version 2 deprecates version 1 { identity id: UUID; properties { c: Int; d: Int; n: Int; m: Money@2; } migrate { " + steps + " } }\n"
        + "type Money version 2 deprecates version 1 { x: Int; y: Int; migrate { " + money + " } }\n";

    [Theory]
    [InlineData("rename a to d; rename b to c; add n = 1;", "rename v to x; rename w to y;", "shop.Order@2")]
    [InlineData("rename a to c; rename b to d; add n = 99;", "rename v to x; rename w to y;", "shop.Order@2")]
    [InlineData("rename a to c; rename b to d; add n = 1;", "rename v to y; rename w to x;", "shop.Money@2")]
    public async Task ChangedMigrationOfAShippedMajor_WaitsForAccept(string steps, string money, string named)
    {
        using var model = Shipped(FirstMajor + SecondMajor());
        string before = model.Lock;
        model.Write(FirstMajor + SecondMajor(steps, money));
        var error = (await model.Check()).Should().ContainSingle().Which;
        error.RuleId.Should().Be("LOCK004");
        error.Message.Should().Contain("migration of " + named);
        model.Run("ship").Success.Should().BeFalse();
        (await model.Must("accept").Check()).Should().BeEmpty();
        model.Lock.Should().NotBe(before).And.Contain("contract shop.Order 2.0 shipped").And.NotContain("unshipped");
    }

    [Fact]
    public async Task StepsInAnotherOrder_AreTheSameMigration()
    {
        using var model = Shipped(FirstMajor + SecondMajor());
        model.Write(FirstMajor + SecondMajor("add n = 1; rename b to d; rename a to c;"));
        (await model.Check()).Should().BeEmpty();
    }

    // ------- retired versions -------

    private const string Retiring = "namespace shop;\nentity Order version 1 { identity id: UUID; properties { m: Money@1; } }\n";
    private const string Kept = "entity Order version 2 { identity id: UUID; properties { m: Money@2; } }\n";
    private const string OldMoney = "type Money version 1 { v: Int; }\n";
    private const string NewMoney = "type Money version 2 { w: Int; }\n";

    private static string Chained(string text, string migrate) =>
        text.Replace(" version 2 {", " version 2 deprecates version 1 {").Replace("} }\n", "} " + migrate + " }\n");

    private static ModelDirectory Retired()
    {
        var model = Shipped(Retiring + Chained(Kept, "") + OldMoney
            + "type Money version 2 deprecates version 1 { w: Int; migrate { rename v to w; } }\n");
        model.Write("namespace shop;\n" + Kept + NewMoney);
        return model.Must("retire", "shop.Order@1");
    }

    [Fact]
    public async Task RetiredVersion_LeavesATrace()
    {
        using var model = Retired();
        (await model.Check()).Should().BeEmpty();
        model.Lock.Should().Contain("retired shop.Order version 1.0;").And.Contain("retired shop.Money version 1 \"")
            .And.NotContain("migrate").And.NotContain("deprecates");
        string once = model.Lock;
        model.Must("accept").Must("ship").Must("retire", "shop.Order@1").Lock.Should().Be(once);
    }

    [Theory]
    [InlineData("entity Order version 1 { identity id: UUID; }\n", "migrate { add m by hand; }", "", "", "shop.Order@1")]
    [InlineData("", "", "type Money version 1 { v: String; }\n", "migrate { remove v by hand; add w by hand; }", "shop.Money@1")]
    public async Task RetiredVersion_IsNotDeclaredAgain(string order, string orderSteps, string money, string moneySteps, string named)
    {
        using var model = Retired();
        model.Write("namespace shop;\n" + order + (order.Length > 0 ? Chained(Kept, orderSteps) : Kept)
            + money + (money.Length > 0 ? "type Money version 2 deprecates version 1 { w: Int; " + moneySteps + " }\n" : NewMoney));
        var found = (await model.Check()).Where(d => d.RuleId != "LOCK004").ToList();
        found.Should().ContainSingle(because: ModelDirectory.Text(found)).Which.RuleId.Should().Be("LOCK005");
        found[0].Message.Should().Contain(named).And.Contain("retired").And.Contain("version 3");
        model.Run("accept").Success.Should().BeFalse();
    }

    /// <summary>A type may outlive the contracts that carried it, and be carried again.</summary>
    [Fact]
    public async Task RetiredType_KeepsItsShape_UntilAContractShipsItAgain()
    {
        const string kind = "enum Kind version 1 { A, B }\n";
        const string next = "entity Next version 1 { identity id: UUID; properties { k: Kind; } }\n";
        using var model = Shipped("entity Old version 1 { identity id: UUID; properties { k: Kind; } }\n" + kind);
        model.Write(kind);
        (await model.Must("retire", "Old@1").Check()).Should().BeEmpty();
        model.Lock.Should().Contain("retired Kind version 1 \"");
        model.Write(kind.Replace("A, B", "A, B, C fallback A"));
        (await Refused(model, "LOCK005")).Should().Contain("Kind@1").And.Contain("version 2").And.NotContain("lock ship");

        model.Write(next + kind);
        model.Must("accept").Lock.Should().Contain("retired Kind version 1");
        model.Write(next + kind.Replace("A, B", "A, B, C fallback A"));
        model.Run("accept").Diagnostics.Should().ContainSingle(d => d.RuleId == "LOCK005").Which.Message
            .Should().Contain("Kind@1").And.Contain("Next@1").And.Contain("lock ship").And.Contain("version 2");
        model.Write(next + kind);
        model.Must("ship").Lock.Should().NotContain("retired Kind");
        model.Write(next.Replace("version 1", "version 1.1") + kind.Replace("A, B", "A, B, C fallback A"));
        (await model.Must("accept").Check()).Should().BeEmpty();
    }

    /// <summary>A minor that was accepted and never shipped leaves no trace in what is retired.</summary>
    [Fact]
    public async Task RetiredType_KeepsTheShapeThatShipped_NotTheAcceptedOne()
    {
        const string shipped = "type M version 1 { x: Int; }\n";
        const string accepted = "type M version 1 { x: Int; y: Int?; }\n";
        const string p = "entity P version 1 { identity id: UUID; properties { m: M; } }\n";
        using var model = Shipped(p + shipped);
        model.Write(p.Replace("version 1", "version 1.1") + accepted);
        model.Must("accept");

        model.Write(shipped);
        (await model.Must("retire", "P@1").Check()).Should().BeEmpty();
        model.Write(accepted);
        (await Refused(model, "LOCK005")).Should().Contain("M@1");
    }

    [Fact]
    public async Task NewMajor_IsAboveEveryShippedOne()
    {
        using var model = Shipped("namespace shop;\nentity Order version 3 { identity id: UUID; }\n");
        model.Write("namespace shop;\nentity Order version 2 { identity id: UUID; }\nentity Order version 3 deprecates version 2 { identity id: UUID; }\n");
        (await model.Check()).Where(d => d.RuleId == "LOCK005").Should().ContainSingle()
            .Which.Message.Should().Contain("shop.Order@2").And.Contain("version 4");
    }

    // ------- relations of a past major -------

    [Fact]
    public async Task PastMajor_MayMoveARelationSoItsTargetCanRetire()
    {
        const string client = "entity Client version 1 { identity id: UUID; }\n";
        const string nextClient = "entity Client version 2 deprecates version 1 { identity id: UUID; }\n";
        const string latest = "entity Order version 2 deprecates version 1 { identity id: UUID; properties { a: Int; } relations { by: Client@2 cardinality one; } }\n";
        string First(string version, string pin, string type = "Int") =>
            Order(version, "a: " + type + ";", "relations { by: Client@" + pin + " cardinality one; }");
        using var model = Shipped(First("1", "1") + latest + client + nextClient);

        model.Write(First("1", "2") + latest + client + nextClient);
        (await Refused(model, "LOCK006")).Should().Contain("version 1.1");
        model.Write(First("1.1", "2") + latest + client + nextClient);
        (await model.Must("accept").Must("ship").Check()).Should().BeEmpty();

        model.Write(First("1.1", "2") + latest + "entity Client version 2 { identity id: UUID; }\n");
        (await model.Must("retire", "shop.Client@1").Check()).Should().BeEmpty();

        // Its own fields stay history.
        model.Write(First("1.2", "2").Replace("a: Int;", "a: Int; z: Int?;") + latest.Replace("cardinality one; } }", "cardinality one; } migrate { remove z = null; } }")
            + "entity Client version 2 { identity id: UUID; }\n");
        (await model.Check()).Where(d => d.RuleId == "LOCK005").Should().ContainSingle().Which.Message.Should().Contain("past major");
    }

    // ------- kinds -------

    [Fact]
    public async Task TypeTurnedIntoAnEnum_IsNamedForWhatItIs()
    {
        using var model = Shipped(Order("1", "s: S;") + "type S version 1 { a: Int; }\n");
        model.Write(Order("1.1", "s: S;") + "enum S version 1 { A }\n");
        (await Refused(model, "LOCK005")).Should().Contain("no longer the same kind of declaration");
    }

    // ------- accept -------

    [Fact]
    public void RefusedAccept_ClaimsNothing()
    {
        using var model = Shipped(Order("1", "a: Int;"));
        model.Write(Order("1", "a: String;") + "entity Cart version 1 { identity id: UUID; }\n");
        var result = model.Run("accept");
        result.Success.Should().BeFalse();
        result.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task CheckBeforeARelease_CanRefuseWhatNeverShipped()
    {
        using var model = new ModelDirectory(Order("1", "a: Int;")).Must("create");
        string[] check = { "check", "--input", model.Root };
        (await Program.Main(check)).Should().Be(0);
        (await Program.Main(check.Append("--shipped").ToArray())).Should().Be(1);
        var error = LockCommands.Unshipped(model.Root).Should().ContainSingle().Which;
        error.RuleId.Should().Be("LOCK008");
        error.Message.Should().Contain("shop.Order@1.0").And.Contain("gravc lock ship");
        model.Must("ship");
        (await Program.Main(check.Append("--shipped").ToArray())).Should().Be(0);
        (await Program.Main(new[] { "gen", "--input", model.Root, "--output", model.Root, "--shipped" })).Should().Be(1);
    }

    // ------- where the lock is -------

    /// <summary>What the incremental build compares: a date is not evidence of an unchanged lock.</summary>
    [Fact]
    public void BuildInputs_ChangeWithTheLockAndItsPlace()
    {
        using var model = new ModelDirectory(Order("1", "a: Int;")).Must("create");
        string[] sources = { Path.Combine(model.Root, "model.gravity") };
        string other = Path.Combine(model.Root, "other.lock");
        File.Copy(model.LockPath, other);
        var stamp = File.GetLastWriteTimeUtc(model.LockPath);
        string before = LockLocation.Inputs(sources, model.LockPath);
        LockLocation.Inputs(sources, model.LockPath).Should().Be(before);
        LockLocation.Inputs(sources, other).Should().NotBe(before);

        model.Must("ship");
        File.SetLastWriteTimeUtc(model.LockPath, stamp);
        string shipped = LockLocation.Inputs(sources, model.LockPath);
        shipped.Should().NotBe(before);
        File.Delete(model.LockPath);
        LockLocation.Inputs(sources, model.LockPath).Should().NotBe(before).And.NotBe(shipped);
    }

    [Fact]
    public async Task MissingLock_FirstAsksForTheOldOne()
    {
        using var model = Shipped(Order("1", "a: Int;"));
        File.Delete(model.LockPath);
        string message = (await model.Check()).Should().ContainSingle().Which.Message;
        message.IndexOf("restore it from version control", StringComparison.Ordinal).Should().BePositive()
            .And.BeLessThan(message.IndexOf("gravc lock create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingLockOfABuild_AlsoNamesThePlaceTheCliReads()
    {
        using var model = new ModelDirectory(Order("1", "a: Int;"), "design/order.gravity");
        string design = Path.Combine(model.Root, "design");
        string[] sources = { Path.Combine(design, "order.gravity") };
        Task<CompilerPipeline.PipelineResult> Build() => CompilerPipeline.Gen(sources, Path.Combine(model.Root, "out"), new DateOnly(2026, 1, 1),
            null, null, null, LockLocation.Find(sources, model.Root), sources);

        (await Build()).Diagnostics.Should().ContainSingle().Which.Message.Should().Contain("such as " + design + ",");
        (await model.Check()).Should().ContainSingle().Which.Message.Should().NotContain("such as");

        LockCommands.Run("create", design).Success.Should().BeTrue();
        (await Build()).Success.Should().BeTrue();
    }

    [Fact]
    public async Task LockLeftBelowTheModel_IsNamedInsteadOfReplaced()
    {
        using var model = new ModelDirectory(Order("1", "a: Int;"), "design/x/order.gravity");
        string old = Path.Combine(model.Root, "design", "x", "gravity.lock");
        LockCommands.Run("create", Path.GetDirectoryName(old)!).Success.Should().BeTrue();
        model.Write("namespace stock;\nentity Item version 1 { identity id: UUID; }\n", "design/y/item.gravity");

        var error = (await model.Check()).Should().ContainSingle().Which;
        error.RuleId.Should().Be("LOCK001");
        error.Message.Should().Contain(old).And.Contain("if it is the lock of this model").And.NotContain("lock create");
        model.Run("create").Diagnostics.Should().ContainSingle().Which.Message.Should().Contain(old);
        File.Exists(model.LockPath).Should().BeFalse();
    }

    [Fact]
    public async Task TwoLocksOverOneModel_AreRefused()
    {
        using var model = new ModelDirectory(Order("1", "a: Int;"), "design/order.gravity");
        model.Must("create");
        string nearer = Path.Combine(model.Root, "design", "gravity.lock");
        LockCommands.Run("create", Path.GetDirectoryName(nearer)!).Success.Should().BeTrue();

        string source = Path.Combine(model.Root, "design", "order.gravity");
        var built = await CompilerPipeline.Gen(new[] { source }, Path.Combine(model.Root, "out"), new DateOnly(2026, 1, 1),
            null, null, null, LockLocation.Find(new[] { source }, model.Root), new[] { source });
        foreach (var found in new[] { built.Diagnostics, await model.Check(), model.Run("accept").Diagnostics })
        {
            found.Should().ContainSingle().Which.Message.Should().Contain(nearer).And.Contain(model.LockPath);
        }
    }
}
