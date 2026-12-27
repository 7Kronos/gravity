using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Cli;
using Gravity.Dsl.Compiler.Locking;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests.Locking;

/// <summary>ADR 0001, decisions 7 to 9: what the lock records, accepts and refuses.</summary>
public sealed class LockTests
{
    private static string Order(string version = "1", string properties = "status: Status;", string more = "") =>
        "namespace shop;\n\nentity Order version " + version + " { identity id: UUID; properties { " + properties + " } " + more + " }\n";

    private static string Status(string values = "Open, Closed") => "enum Status version 1 { " + values + " }\n";

    private static ModelDirectory Shipped(string source) => new ModelDirectory(source).Must("create").Must("ship");

    private static async Task Refused(ModelDirectory model, string rule, string saying = "shop.")
    {
        // Whatever else waits for accept is not the refusal.
        var built = (await model.Check()).Where(d => d.RuleId != "LOCK004").ToArray();
        var accepted = model.Run("accept");
        foreach (var diagnostics in new[] { built, accepted.Diagnostics.ToArray() })
        {
            diagnostics.Select(d => d.RuleId).Distinct().Should().Equal(new[] { rule }, because: ModelDirectory.Text(diagnostics));
            ModelDirectory.Text(diagnostics).Should().Contain(saying);
        }
        accepted.Success.Should().BeFalse();
    }

    // ------- presence and format -------

    [Fact]
    public async Task NoLock_IsAnErrorNamingTheCommand()
    {
        using var model = new ModelDirectory(Order() + Status());
        var error = (await model.Check()).Should().ContainSingle().Which;
        error.RuleId.Should().Be("LOCK001");
        error.Message.Should().Contain("gravc lock create --input " + model.Root);
        model.Run("accept").Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("LOCK001");
        model.Run("ship").Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("LOCK001");

        model.Must("create");
        (await model.Check()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("", "LOCK002")]
    [InlineData("garbage", "LOCK002")]
    [InlineData("lock format 2;\nanything { at all", "LOCK003")]
    [InlineData("lock format 1;\n<<<<<<< HEAD\n", "LOCK002")]
    [InlineData("lock format 1;\ncontract shop.Order 1.0 shipped {\n", "LOCK002")]
    [InlineData("lock format 1;\ncontract shop.Order 1.0 shipped { }\n", "LOCK002")]
    [InlineData("lock format 1;\ncontract shop.Order 1.0 shipped { entity shop.Order version 1.1 { identity id: UUID; } }\n", "LOCK002")]
    [InlineData("lock format 1;\ncontract shop.Order 1.0 shipped { entity shop.Order version 1 { identity id: UUID; properties { s: shop.S@1; } } }\n", "LOCK002")]
    [InlineData("lock format 1;\ncontract shop.Order 1.0 shipped { entity shop.Order version 1 { identity id: UUID; } type shop.S version 1 { a: Int; } }\n", "LOCK002")]
    public async Task UnreadableLock_IsAnErrorEverywhere(string text, string rule)
    {
        using var model = new ModelDirectory(Order() + Status());
        File.WriteAllText(model.LockPath, text);
        (await model.Check()).Select(d => d.RuleId).Distinct().Should().Equal(rule);
        foreach (var verb in new[] { "create", "accept", "ship" })
        {
            model.Run(verb).Success.Should().BeFalse();
        }
        model.Lock.Should().Be(text);
    }

    [Fact]
    public async Task DuplicateEntry_IsMalformed()
    {
        using var model = new ModelDirectory(Order() + Status()).Must("create");
        string entry = model.Lock[model.Lock.IndexOf("contract", StringComparison.Ordinal)..];
        File.AppendAllText(model.LockPath, "\n" + entry);
        (await model.Check()).Should().ContainSingle().Which.RuleId.Should().Be("LOCK002");
    }

    // ------- determinism -------

    [Fact]
    public async Task SameModel_GivesTheSameBytes_WhateverTheFilesAndNewlines()
    {
        using var one = new ModelDirectory(Order(properties: "status: Status; at: Address;") + Status() + "type Address version 1 { city: String; }\n");
        using var split = new ModelDirectory();
        split.Write("namespace shop;\r\nimport \"b.gravity\";\r\nentity Order version 1 {\r\n  identity id: UUID;\r\n  properties { status: Status; at: Address; }\r\n}\r\n", "z.gravity");
        split.Write("namespace shop;\n" + Status() + "type Address version 1 { city: String; }\n", "b.gravity");
        one.Must("create").Must("ship");
        split.Must("create").Must("ship");

        split.Lock.Should().Be(one.Lock);
        one.Lock.Should().NotContain("\r");
        File.ReadAllBytes(one.LockPath)[0].Should().Be((byte)'/');

        // A checkout that rewrites newlines changes nothing.
        File.WriteAllText(one.LockPath, one.Lock.Replace("\n", "\r\n"));
        (await one.Check()).Should().BeEmpty();
        one.Must("accept").Must("ship").Lock.Should().Contain("\r\n");
    }

    [Fact]
    public void WhatIsWritten_ReadsBackToTheSameText()
    {
        using var model = Shipped(Order(more: "lifecycle { states { New, Sent; } transitions { New -> Sent on Went; } } events { Went { to: Address?; }; } commands { Send(to: Address = null) returns Order with side_effect Went; }")
            .Replace("to: Address = null", "to: Address?") + Status() + "type Address version 1 { city: String = \"Paris\"; lines: Map<String, String> = {}; }\n");
        model.Write(Order("1.1", "status: Status; note: String?;") .Replace("note: String?; }", "note: String?; } lifecycle { states { New, Sent, Lost fallback New; } transitions { New -> Sent on Went; } } events { Went { to: Address?; }; } commands { Send(to: Address?) returns Order with side_effect Went; }")
            + Status("Open, Closed, Held fallback Open") + "type Address version 1 { city: String = \"Paris\"; lines: Map<String, String> = {}; zip: Zip?; }\ntype Zip version 1 { code: String; }\n");
        model.Must("accept");
        model.Lock.Should().Contain("contract shop.Order 1.1 unshipped {")
            .And.Contain("Held fallback Open since 1.1").And.Contain("Lost fallback New since 1.1")
            .And.Contain("shipped 1.0 \"").And.Contain("without shop.Zip version 1;");

        var diagnostics = new System.Collections.Generic.List<Diagnostic>();
        LockFile.Read(model.LockPath, model.Lock, diagnostics)!.Write().Should().Be(model.Lock);
        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void EveryVerb_IsIdempotent()
    {
        using var model = new ModelDirectory(Order() + Status());
        foreach (var verb in new[] { "create", "accept", "ship", "accept", "ship", "create" })
        {
            model.Must(verb);
            string once = model.Lock;
            var stamp = File.GetLastWriteTimeUtc(model.LockPath);
            model.Must(verb).Lock.Should().Be(once);
            File.GetLastWriteTimeUtc(model.LockPath).Should().Be(stamp);
        }
        Directory.GetFiles(model.Root).Should().HaveCount(2);
    }

    // ------- before the first release -------

    [Fact]
    public async Task UnshippedVersion_ChangesFreely_ButOnlyThroughAccept()
    {
        using var model = new ModelDirectory(Order() + Status()).Must("create");
        model.Write(Order(properties: "status: String;"));
        var error = (await model.Check()).Should().ContainSingle().Which;
        error.RuleId.Should().Be("LOCK004");
        error.Message.Should().Contain("gravc lock accept").And.Contain("status");
        model.Run("create").Success.Should().BeFalse();
        model.Run("ship").Success.Should().BeFalse();
        (await model.Must("accept").Check()).Should().BeEmpty();
    }

    [Fact]
    public async Task NewEntity_MustBeAccepted()
    {
        using var model = Shipped(Order() + Status());
        model.Write("namespace shop;\nentity Cart version 1 { identity id: UUID; }\n", "cart.gravity");
        (await model.Check()).Should().ContainSingle().Which.RuleId.Should().Be("LOCK004");
        model.Must("accept").Lock.Should().Contain("contract shop.Cart 1.0 unshipped");
        model.Lock.Should().Contain("contract shop.Order 1.0 shipped");
    }

    // ------- after it -------

    [Fact]
    public async Task MinorChange_NeedsTheNextMinor()
    {
        using var model = Shipped(Order() + Status());
        model.Write(Order(properties: "status: Status; note: String?;") + Status());
        await Refused(model, "LOCK006", "write 'version 1.1' on entity shop.Order");
        model.Write(Order("1.2", "status: Status; note: String?;") + Status());
        await Refused(model, "LOCK006", "version 1.1");
        model.Write(Order("1.1", "status: Status; note: String?;") + Status());
        (await model.Check()).Should().ContainSingle().Which.RuleId.Should().Be("LOCK004");
        (await model.Must("accept").Check()).Should().BeEmpty();
        (await model.Must("ship").Check()).Should().BeEmpty();
        model.Lock.Should().Contain("contract shop.Order 1.1 shipped").And.NotContain("shipped 1.0");
    }

    [Fact]
    public async Task MinorRaisedForNothing_IsRefused()
    {
        using var model = Shipped(Order() + Status());
        model.Write(Order("1.1") + Status());
        await Refused(model, "LOCK006", "nothing differs");
    }

    [Theory]
    [InlineData("properties", "")]
    [InlineData("properties", "status: Status; n: Int;")]
    [InlineData("properties", "status: Status?;")]
    [InlineData("properties", "state: Status;")]
    [InlineData("status", "Open")]
    [InlineData("status", "Closed, Open")]
    [InlineData("status", "Open, Closed, Held")]
    [InlineData("status", "Open, Held fallback Open, Closed")]
    public async Task MajorChangeOfAShippedVersion_IsRefused(string part, string now)
    {
        using var model = Shipped(Order() + Status());
        model.Write((part == "properties" ? Order("1.1", now) : Order("1.1")) + (part == "status" ? Status(now) : Status()));
        await Refused(model, "LOCK005", "shop.Order version 2 deprecates version 1");
    }

    /// <summary>Two steps must not get through what one step would not (fixed point 4).</summary>
    [Fact]
    public async Task UnshippedMinor_IsJudgedAgainstTheShippedShape()
    {
        using var model = Shipped(Order() + Status());
        model.Write(Order("1.1", "status: Status; note: String?;") + Status());
        model.Must("accept");

        // The note never shipped, so it may still change or go.
        model.Write(Order("1.1", "status: Status; note: Int?;") + Status());
        (await model.Must("accept").Check()).Should().BeEmpty();
        // The status did.
        model.Write(Order("1.1", "note: Int?;") + Status());
        await Refused(model, "LOCK005");
        model.Write(Order("1.1", "status: Status; note: Int;") + Status());
        await Refused(model, "LOCK005");
        // Back to what shipped is back to 1.0.
        model.Write(Order() + Status());
        model.Must("accept").Lock.Should().Contain("contract shop.Order 1.0 shipped").And.NotContain("note");
    }

    // ------- the closure -------

    [Fact]
    public async Task ChangeOfASharedType_ReachesEveryEntityThatCarriesIt()
    {
        const string address = "type Address version 1 { city: String; }\n";
        const string uses = "entity Shop version 1 { identity id: UUID; events { Moved { to: Map<String, Address[]>; }; } }\n"
            + "entity Alone version 1 { identity id: UUID; relations { near: Shop cardinality one; } }\n";
        using var model = Shipped(Order(properties: "at: Address?;") + address + uses);
        model.Write(Order(properties: "at: Address?;") + address.Replace("; }", "; zip: String?; }") + uses);
        var found = await model.Check();
        found.Select(d => d.RuleId).Should().Equal("LOCK006", "LOCK006");
        ModelDirectory.Text(found).Should().Contain("shop.Order").And.Contain("shop.Shop").And.NotContain("shop.Alone");
    }

    [Fact]
    public async Task TypesThatContainEachOther_EndTheWalk()
    {
        const string types = "type A version 1 { b: B?; }\ntype B version 1 { a: A[]; self: Map<String, B>; }\n";
        using var model = Shipped(Order(properties: "a: A;") + types);
        (await model.Check()).Should().BeEmpty();
        model.Write(Order("1.1", "a: A;") + types.Replace("b: B?;", "b: B?; n: Int?;"));
        (await model.Must("accept").Check()).Should().BeEmpty();
    }

    [Fact]
    public async Task NewMajorOfASharedType_LeavesTheEntitiesThatPinTheOldOne()
    {
        const string first = "type Money version 1 { value: Decimal; }\n";
        using var model = Shipped(Order(properties: "price: Money;") + first);
        model.Write(Order(properties: "price: Money@1;") + first
            + "type Money version 2 deprecates version 1 { amount: Decimal; migrate { rename value to amount; } }\n");
        (await model.Check()).Should().BeEmpty();

        // Moving the pin inside a shipped major is a type change.
        model.Write(File.ReadAllText(Path.Combine(model.Root, "model.gravity")).Replace("Money@1", "Money@2").Replace("version 1 { identity", "version 1.1 { identity"));
        await Refused(model, "LOCK005");
    }

    [Theory]
    [InlineData("UUID", "LOCK004")]
    [InlineData("String", "LOCK005")]
    public async Task RelationMovedToAnotherMajor_IsMinorWhileTheIdentityKeepsItsType(string identity, string rule)
    {
        string Site(string pin, string version = "1") => "entity Site version " + version
            + " { identity id: UUID; relations { owner: Person" + pin + " cardinality one; } }\n";
        const string person = "entity Person version 1 { identity id: UUID; }\n";
        string next = "entity Person version 2 deprecates version 1 { identity id: " + identity + "; "
            + (identity == "UUID" ? "" : "migrate { change id by hand; } ") + "}\n";
        using var model = Shipped(Site("") + person);
        model.Write(Site("@1") + person + next);
        model.Must("accept").Lock.Should().Contain("contract Site 1.0 shipped");
        model.Write(Site("@2", "1.1") + person + next);
        (await model.Check()).Where(d => d.Severity == DiagnosticSeverity.Error).Should().ContainSingle().Which.RuleId.Should().Be(rule);
        model.Run("accept").Success.Should().Be(rule == "LOCK004");
    }

    [Fact]
    public async Task ChangeOfAReturnedEntity_ReachesTheOneThatReturnsIt()
    {
        const string desk = "entity Desk version 1 { identity id: UUID; commands { Open() returns Order; } }\n";
        using var model = Shipped(Order() + Status() + desk);
        model.Write(Order("1.1", "status: Status; note: String?;") + Status() + desk);
        var found = (await model.Check()).Where(d => d.RuleId == "LOCK006");
        found.Should().ContainSingle().Which.Message.Should().Contain("entity shop.Desk");
        // Its events are its own business.
        model.Write(Order("1.1", more: "events { Seen { }; }") + Status() + desk);
        (await model.Must("accept").Check()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("commands { Go() returns Order with side_effect Went; }", "LOCK005")]
    [InlineData("commands { Go(why: String) returns Order; }", "LOCK005")]
    [InlineData("commands { Go(why: String?) returns Order; }", "LOCK004")]
    [InlineData("commands { Go() returns Order; Stop() returns Order; }", "LOCK004")]
    public async Task ChangeOfACommand_IsClassified(string commands, string rule)
    {
        const string events = "events { Went { }; } ";
        using var model = Shipped(Order(more: events + "commands { Go() returns Order; }") + Status());
        model.Write(Order("1.1", more: events + commands) + Status());
        (await model.Check()).Select(d => d.RuleId).Should().Equal(rule);
    }

    [Fact]
    public async Task AnnotationsAndComments_AreNotPartOfTheContract()
    {
        using var model = Shipped(Order() + Status());
        model.Write("// a comment\n" + Order(properties: "status: Status @csharp(deprecated: true);") + Status());
        (await model.Check()).Should().BeEmpty();
    }

    // ------- enum value history -------

    [Fact]
    public async Task MinorOfAnEnumValue_BelongsToEachEntity()
    {
        const string invoice = "entity Invoice version 1 { identity id: UUID; properties { status: Status?; } }\n";
        using var model = Shipped(Order() + Status() + invoice);
        // Order takes a minor of its own first.
        model.Write(Order("1.1", "status: Status; note: String?;") + Status() + invoice);
        model.Must("accept").Must("ship");
        // Then both gain the value.
        model.Write(Order("1.2", "status: Status; note: String?;") + Status("Open, Closed, Held fallback Open")
            + invoice.Replace("version 1 ", "version 1.1 "));
        model.Must("accept").Must("ship");

        model.Lock.Should().Contain("Held fallback Open since 1.2").And.Contain("Held fallback Open since 1.1");
        (await model.Check()).Should().BeEmpty();

        var contracts = Contracts(model);
        var status = new Compiler.Versioning.DeclKey("shop.Status", 1);
        contracts["shop.Order@1"].Values[status].Select(v => (v.Value, v.SinceMinor, v.Fallback))
            .Should().Equal(("Open", 0, null), ("Closed", 0, null), ("Held", 2, "Open"));
        contracts["shop.Invoice@1"].Values[status][2].SinceMinor.Should().Be(1);
        contracts["shop.Order@1"].Should().Match<Compiler.Versioning.EntityContract>(c => c.Minor == 2 && c.IsShipped && c.IsLatest);
    }

    private static System.Collections.Generic.Dictionary<string, Compiler.Versioning.EntityContract> Contracts(ModelDirectory model)
    {
        var (files, _) = CompilerPipeline.ParseAll(model.Root);
        var resolved = Compiler.Resolution.Resolver.Resolve(files, model.Root).Model!;
        var diagnostics = new System.Collections.Generic.List<Diagnostic>();
        var file = LockFile.Read(model.LockPath, model.Lock, diagnostics)!;
        return LockJudge.Attach(resolved, file, resolved.Declarations.Keys.ToHashSet()).Contracts
            .ToDictionary(c => c.Key.ToString(), c => c.Value);
    }

    [Fact]
    public void ValueOfAnEnumThatArrivesWithAMinor_IsNotNewerThanTheEnum()
    {
        using var model = Shipped(Order(properties: "n: Int;"));
        model.Write(Order("1.1", "n: Int; status: Status?;") + Status());
        model.Must("accept").Lock.Should().Contain("enum shop.Status version 1 since 1.1 {");
    }

    [Fact]
    public async Task ValueRemovedAndAddedAgain_IsNotTheSameHistory()
    {
        using var model = Shipped(Order() + Status());
        model.Write(Order("1.1") + Status("Open, Closed, Held fallback Open"));
        model.Must("accept");
        // Dropped before it shipped: free.
        model.Write(Order() + Status());
        model.Must("accept").Lock.Should().NotContain("Held");
        model.Write(Order("1.1") + Status("Open, Closed, Held fallback Closed"));
        model.Must("accept").Must("ship").Lock.Should().Contain("Held fallback Closed since 1.1");
        // Dropped after: refused, and so is moving its fallback.
        model.Write(Order("1.2") + Status());
        await Refused(model, "LOCK005");
        model.Write(Order("1.2") + Status("Open, Closed, Held fallback Open"));
        await Refused(model, "LOCK005");
    }

    [Fact]
    public void ValueAddedAtAMinorNobodyShipped_StillOwesItsFallback()
    {
        using var model = new ModelDirectory(Order() + Status()).Must("create");
        model.Write(Order("1.1") + Status("Open, Closed, Held"));
        model.Run("accept").Diagnostics.Should().ContainSingle().Which.Message.Should().Contain("VAL035").And.Contain("Held");
        model.Write(Order() + Status("Open, Closed, Held"));
        model.Must("accept").Lock.Should().Contain("Held").And.NotContain("since");
    }

    // ------- majors -------

    private static string TwoMajors(string first = "status: Status;", string firstVersion = "1", string values = "Open, Closed") =>
        Order(firstVersion, first) + "entity Order version 2 deprecates version 1 { identity id: UUID; properties { state: Status; } migrate { rename status to state; "
        + (first.Contains("note", StringComparison.Ordinal) ? "remove note = null; " : "") + "} }\n" + Status(values);

    [Fact]
    public async Task ShippedPastMajor_IsFrozen()
    {
        using var model = Shipped(Order() + Status());
        model.Write(TwoMajors());
        model.Must("accept").Must("ship");
        (await model.Check()).Should().BeEmpty();

        model.Write(TwoMajors("status: Status; note: String?;", "1.1"));
        await Refused(model, "LOCK005", "past major");
        model.Write(TwoMajors("status: String;"));
        (await model.Check()).Should().NotBeEmpty();
    }

    /// <summary>A shared enum that grows changes what old readers may receive, so the past major says so too.</summary>
    [Fact]
    public async Task PastMajor_TakesTheMinorOfASharedEnum()
    {
        using var model = Shipped(TwoMajors());
        string grown = TwoMajors(firstVersion: "1.1", values: "Open, Closed, Held fallback Open");
        model.Write(grown);
        var refused = model.Run("accept").Diagnostics.Should().ContainSingle().Which;
        refused.RuleId.Should().Be("LOCK006");
        refused.Message.Should().Contain("version 2.1");
        model.Write(grown.Replace("Order version 2 ", "Order version 2.1 "));
        (await model.Must("accept").Must("ship").Check()).Should().BeEmpty();
    }

    // ------- removal -------

    [Fact]
    public async Task ShippedVersionGoneFromTheSource_TakesAnExplicitRetire()
    {
        using var model = Shipped(TwoMajors());
        model.Run("retire", "shop.Order@1").Success.Should().BeFalse();
        model.Write(Order("2", "state: Status;") + Status());
        await Refused(model, "LOCK007", "gravc lock retire --input " + model.Root + " --entity shop.Order@1");
        model.Run("ship").Success.Should().BeFalse();

        (await model.Must("retire", "shop.Order@1").Check()).Should().BeEmpty();
        model.Lock.Should().NotContain("shop.Order 1.0");
        string once = model.Lock;
        model.Must("retire", "shop.Order@1").Lock.Should().Be(once);
    }

    [Theory]
    [InlineData("shop.Order")]
    [InlineData("shop.Order@x")]
    [InlineData("@1")]
    public void RetireOfSomethingUnnamed_IsRefused(string entity)
    {
        using var model = Shipped(Order() + Status());
        model.Run("retire", entity).Success.Should().BeFalse();
    }

    [Fact]
    public async Task UnshippedVersionGoneFromTheSource_IsDroppedByAccept()
    {
        using var model = new ModelDirectory(Order() + Status()).Must("create");
        model.Write("namespace shop;\nentity Cart version 1 { identity id: UUID; }\n");
        (await model.Check()).Select(d => d.RuleId).Should().BeEquivalentTo("LOCK004", "LOCK007");
        model.Must("accept").Lock.Should().NotContain("shop.Order");
    }

    [Fact]
    public async Task EmptiedModel_DoesNotPassSilently()
    {
        using var model = Shipped(Order() + Status());
        File.Delete(Path.Combine(model.Root, "model.gravity"));
        (await model.Check()).Should().ContainSingle().Which.RuleId.Should().Be("LOCK007");
    }

    [Fact]
    public void InvalidModel_IsNeverRecorded()
    {
        using var model = new ModelDirectory(Order(properties: "status: Nowhere;"));
        model.Run("create").Success.Should().BeFalse();
        File.Exists(model.LockPath).Should().BeFalse();
    }

    // ------- one model compiled in groups, and the CLI -------

    [Fact]
    public async Task PartOfAModel_IsCheckedAgainstTheWholeLock()
    {
        using var model = new ModelDirectory(Order() + Status(), "a/order.gravity");
        model.Write("namespace stock;\nentity Item version 1 { identity id: UUID; }\n", "b/item.gravity");
        model.Must("create");
        string order = Path.Combine(model.Root, "a", "order.gravity"), item = Path.Combine(model.Root, "b", "item.gravity");
        string output = Path.Combine(model.Root, "out");

        Task<CompilerPipeline.PipelineResult> Gen(params string[] all) => CompilerPipeline.Gen(
            new[] { order }, output, new DateOnly(2026, 1, 1), null, null, null, model.LockPath, all);

        (await Gen(order, item)).Diagnostics.Should().BeEmpty();
        (await Gen(order)).Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("LOCK007");
    }

    [Fact]
    public void FindingTheLock_StopsAtTheBoundary()
    {
        using var model = new ModelDirectory(Order() + Status(), "project/models/deep/a.gravity");
        string source = Path.Combine(model.Root, "project", "models", "deep", "a.gravity");
        string project = Path.Combine(model.Root, "project");
        File.WriteAllText(model.LockPath, "outside");
        LockLocation.Find(new[] { source }, project).Should().Be(Path.Combine(project, "gravity.lock"));
        File.WriteAllText(Path.Combine(project, "models", "gravity.lock"), "inside");
        LockLocation.Find(new[] { source }, project).Should().Be(Path.Combine(project, "models", "gravity.lock"));
        File.WriteAllText(Path.Combine(project, "gravity.lock"), "inside");
        LockLocation.Find(new[] { source }, project).Should().Be(Path.Combine(project, "gravity.lock"));
    }

    [Theory]
    [InlineData(0, "lock", "create", "--input", "{root}")]
    [InlineData(0, "lock", "create", "--input", "{root}", "--lock", "{root}/other.lock")]
    [InlineData(1, "lock", "accept", "--input", "{root}")]
    [InlineData(1, "lock")]
    [InlineData(1, "lock", "forget", "--input", "{root}")]
    [InlineData(1, "lock", "create")]
    [InlineData(1, "lock", "create", "--input", "{root}", "--entity", "shop.Order@1")]
    [InlineData(1, "lock", "retire", "--input", "{root}")]
    [InlineData(1, "check", "--input", "{root}")]
    public async Task ExitCodes(int expected, params string[] args)
    {
        using var model = new ModelDirectory(Order() + Status());
        (await Program.Main(args.Select(a => a.Replace("{root}", model.Root)).ToArray())).Should().Be(expected);
    }
}
