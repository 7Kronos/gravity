using System.Globalization;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests.Parsing;

/// <summary>Grammar of ADR 0001: minors, defaults, fallbacks, pins and migrate blocks.</summary>
public sealed class VersioningSyntaxTests
{
    private const string Everything = """
        namespace hr;

        type Money version 2 deprecates version 1 {
            amount: Decimal;
            currency: String = "EUR";
            rate: Decimal = -1.50;
            tags: String[] = [];
            labels: Map<String, String> = {};

            migrate {
                add currency = "EUR";
                rename value to amount down by hand;
            }
        }

        enum Status version 2 deprecates version 1 {
            Active,
            Gone fallback Active

            migrate {
                rename Live to Active;
                remove Old = Active;
            }
        }

        entity Employee version 2.10 deprecates version 1 until "2099-01-01" {
            identity id: UUID;

            relations {
                manager: Employee@2? cardinality one;
            }

            properties {
                salary: Money@2;
                nickname: String? = null;
                level: Int = 3;
                active: Boolean = true;
                status: Status@2 = Active;
            }

            lifecycle {
                states { Hired, Left fallback Hired; }
                transitions { Hired -> Left on Departed; }
            }

            events {
                Departed { reason: String = "none"; };
            }

            commands {
                Raise(by: Decimal = 0) returns Money@2 with side_effect Departed;
            }

            migrate {
                rename pay to salary by hand;
                add level = 3;
                add active by hand;
                remove address = null;
                remove phone by hand;
                change status by hand;
                rename relation boss to manager;
                remove relation team by hand;
                rename state Quit to Left;
                remove state Paused = Hired;
                rename event Quitted to Departed {
                    add reason = "none";
                }
                remove event Paused;
                command Raise {
                    rename amount to by up by hand;
                    change returns by hand;
                    change side_effect;
                }
                rename command Fire to Dismiss;
                remove command Pause;
            }
        }
        """;

    private static SourceFile Parse(string source)
    {
        var result = Parser.Parse("test.gravity", source);
        result.Diagnostics.Should().BeEmpty(because: ModelDirectory.Text(result.Diagnostics));
        return result.File!;
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void EveryConstruct_SurvivesARoundTrip(string newline)
    {
        var first = Parse(Everything.Replace("\r\n", "\n").Replace("\n", newline));
        string written = SourceWriter.Write(first);
        var second = Parse(written);

        SpanIgnoringEquality.Dump(second.Declarations).Should().Be(SpanIgnoringEquality.Dump(first.Declarations));
        SourceWriter.Write(second).Should().Be(written);
        written.Should().NotContain("\r");
    }

    [Fact]
    public void Writing_DoesNotDependOnTheCulture()
    {
        string expected = SourceWriter.Write(Parse(Everything));
        var before = Thread.CurrentThread.CurrentCulture;
        try
        {
            foreach (var name in new[] { "tr-TR", "fr-FR", "ar-SA" })
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo(name);
                SourceWriter.Write(Parse(Everything)).Should().Be(expected);
            }
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("2", 2, 0, "2")]
    [InlineData("2.0", 2, 0, "2")]
    [InlineData("1.1", 1, 1, "1.1")]
    [InlineData("1.10", 1, 10, "1.10")]
    public void EntityVersion_IsMajorDotMinor(string written, int major, int minor, string canonical)
    {
        var file = Parse("entity E version " + written + " { identity id: UUID; }\n");
        var entity = (EntityDecl)file.Declarations.Single();
        (entity.Version, entity.Minor).Should().Be((major, minor));
        SourceWriter.Write(file).Should().Contain("entity E version " + canonical + " {");
    }

    [Theory]
    [InlineData("entity E version 1.01 { identity id: UUID; }")]
    [InlineData("entity E version 0.1 { identity id: UUID; }")]
    [InlineData("entity E version 1.99999999999 { identity id: UUID; }")]
    [InlineData("type T version 1.1 { a: Int; }")]
    [InlineData("enum T version 1.1 { A }")]
    [InlineData("entity E version 2 deprecates version 1.1 { identity id: UUID; }")]
    [InlineData("type T version 1 { a: Money@1.1; }")]
    public void BadVersion_IsParse020(string source)
    {
        Parser.Parse("t.gravity", source + "\n").Diagnostics.Should().Contain(d => d.RuleId == "PARSE020");
    }

    [Theory]
    [InlineData("rename a b;")]
    [InlineData("rename a to b sideways by hand;")]
    [InlineData("add a;")]
    [InlineData("remove a;")]
    [InlineData("forget a;")]
    [InlineData("add a = ;")]
    public void MalformedMigrateStep_IsAnError(string step)
    {
        Parser.Parse("t.gravity", "type T version 2 deprecates version 1 { a: Int; migrate { " + step + " } }\n")
            .Diagnostics.Should().NotBeEmpty();
    }

    /// <summary>The new words are only words where the grammar expects them.</summary>
    [Fact]
    public void NewKeywords_StayUsableAsNames()
    {
        var file = Parse("""
            type T version 1 { migrate: Int; fallback: Int; rename: Int; add: Int; remove: Int; change: Int; to: Int; by: Int; hand: Int; since: Int; lock: Int; up: Int; down: Int; }
            enum E version 1 { fallback, migrate, since, add }
            entity X version 1 {
                identity id: UUID;
                properties { migrate: Int; without: Int; contract: Int; shipped: Int; }
                lifecycle { states { fallback, migrate; } }
            }
            """);
        ((EnumDecl)file.Declarations[1]).Variants.Should().Equal("fallback", "migrate", "since", "add");
        ((EntityDecl)file.Declarations[2]).Lifecycle.States.Should().Equal("fallback", "migrate");
        SpanIgnoringEquality.Equal(file, Parse(SourceWriter.Write(file))).Should().BeTrue();
    }

    /// <summary>A model without versioning is written exactly as before.</summary>
    [Fact]
    public void SingleVersionModel_WritesNoVersionOnReferences()
    {
        SourceWriter.Write(Parse("""
            type Money version 1 { amount: Decimal; }
            entity E version 1 {
                identity id: UUID;
                relations { other: E cardinality one; }
                properties { price: Money; }
                events { Done { }; }
                commands { Do() returns Money with side_effect Done; }
            }
            """)).Should().NotContainAny("@", "=", "migrate", "1.0");
    }
}
