using System.Collections.Immutable;
using FluentAssertions;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Emitter;
using Gravity.Dsl.Emitter.PostgresDdl;
using Xunit;

namespace Gravity.Dsl.Tests.Emitter.PostgresDdl;

/// <summary>
/// AC-5.8 — per-entity-version migration ledger. V&lt;N&gt; creates the objects of
/// major N beside those of the others: no ALTER, no DROP.
/// </summary>
public sealed class MigrationTests
{
    private static (ImmutableSortedDictionary<string, string> Files, EmitResult Result) Emit(string source)
    {
        var parsed = Parser.Parse("test.gravity", source);
        parsed.Diagnostics.Should().BeEmpty(because: "test source must parse cleanly");
        var resolve = Resolver.Resolve(new[] { parsed.File! }, inputRoot: "/tmp");
        resolve.Model.Should().NotBeNull(because: "test source must resolve cleanly");
        var sink = new BufferedEmitterOutput();
        var cfg = new EmitterConfig("postgres-ddl", true, "postgres-ddl",
            ImmutableSortedDictionary<string, object>.Empty.Add("output", "out"));
        var result = new PostgresDdlEmitter().Emit(resolve.Model!, cfg, sink);
        return (sink.Snapshot(), result);
    }

    [Fact]
    public void TwoVersions_ProduceVersionSuffixedSchema_PlusVnMigrations()
    {
        var (files, result) = Emit("""
            namespace x;
            entity Doc version 1 {
              identity id: UUID;
              properties {
                title: String;
              }
              lifecycle { states { Active; } transitions { } }
              events { }
              commands { }
            }
            entity Doc version 2 {
              identity id: UUID;
              properties {
                title: String;
                summary: String?;
                published_at: DateTime;
              }
              lifecycle { states { Active, Archived; } transitions { Active -> Archived on Archive; } }
              events { Archive { at: DateTime; }; }
              commands { }
            }
            """);
        result.Diagnostics.Should().BeEmpty();

        // FR-425: multi-version → .v<N>.sql suffix everywhere.
        files.Should().ContainKey("schema/x/Doc.v1.sql");
        files.Should().ContainKey("schema/x/Doc.v2.sql");
        files.Should().NotContainKey("schema/x/Doc.sql");

        // One migration per major.
        files.Should().ContainKey("migrations/x/V1__Doc.sql");
        files.Should().ContainKey("migrations/x/V2__Doc.sql");
    }

    [Fact]
    public void V2Migration_CreatesTheObjectsOfItsOwnMajor()
    {
        var (files, result) = Emit("""
            namespace x;
            entity Doc version 1 {
              identity id: UUID;
              properties { title: String; }
              lifecycle { states { Active; } transitions { } }
              events { }
              commands { }
            }
            entity Doc version 2 {
              identity id: UUID;
              properties {
                title: String;
                summary: String?;
                published_at: DateTime;
              }
              lifecycle { states { Active, Archived; } transitions { Active -> Archived on Archive; } }
              events { Archive { at: DateTime; }; }
              commands { }
            }
            """);
        result.Diagnostics.Should().BeEmpty();

        // Majors live side by side, so V2 creates its own objects and touches none of V1's.
        var v2 = files["migrations/x/V2__Doc.sql"];
        v2.Should().Be(files["schema/x/Doc.v2.sql"]);
        v2.Should().Contain("CREATE TABLE IF NOT EXISTS public.doc_v2");
        v2.Should().NotContainAny("doc_v1", "ALTER TYPE", "ADD COLUMN", "DROP");
    }

    [Fact]
    public void V1Migration_IsTheFullBaselineDdl()
    {
        var (files, result) = Emit("""
            namespace x;
            entity Doc version 1 {
              identity id: UUID;
              properties { title: String; }
              lifecycle { states { Active; } transitions { } }
              events { }
              commands { }
            }
            entity Doc version 2 {
              identity id: UUID;
              properties { title: String; summary: String?; }
              lifecycle { states { Active; } transitions { } }
              events { }
              commands { }
            }
            """);
        result.Diagnostics.Should().BeEmpty();

        // V1 migration should contain the full CREATE TABLE.
        var v1 = files["migrations/x/V1__Doc.sql"];
        v1.Should().Contain("CREATE TABLE IF NOT EXISTS public.doc_v1");
        v1.Should().Contain("title TEXT NOT NULL");
        v1.Should().Contain("PRIMARY KEY (id)");
    }
}
