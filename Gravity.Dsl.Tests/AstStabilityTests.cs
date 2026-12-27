using System;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests;

/// <summary>
/// What a plugin compiled against an earlier AST relies on: the version its range is
/// compared with, and every public signature it was compiled against.
/// </summary>
public sealed class AstStabilityTests
{
    [Fact]
    public void AstVersion_IsLockedAt_1_3_0()
    {
        AstVersion.Value.Should().Be("1.3.0");
    }

    /// <summary>
    /// <c>tests/golden/api</c> lists the public members of the three assemblies an emitter plugin
    /// references, as they were when the AST was 1.2.0. None may go while plugins declare
    /// <c>&gt;=1.0.0 &lt;2.0.0</c>: a missing one is a <see cref="MissingMethodException"/> at run time.
    /// </summary>
    [Theory]
    [InlineData("Gravity.Dsl.Ast")]
    [InlineData("Gravity.Dsl.Compiler")]
    [InlineData("Gravity.Dsl.Emitter")]
    public void EveryPublicMemberOf_1_2_0_IsStillThere(string assembly)
    {
        string golden = Path.Combine(SamplesLoader.RegistrySamplesDir(), "..", "..", "tests", "golden", "api", assembly + ".1.2.0.txt");
        var before = File.ReadAllLines(golden).Where(l => l.Length > 0);

        before.Except(PublicApi.Of(Assembly.Load(assembly)), StringComparer.Ordinal).Should().BeEmpty();
    }
}
