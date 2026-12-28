using System.IO;
using System.IO.Compression;
using FluentAssertions;
using Gravity.Dsl.Tests.Helpers;
using Xunit;

namespace Gravity.Dsl.Tests.MsBuild;

/// <summary>
/// The template package takes the version it is packed with, and scaffolds
/// plugins that depend on that same version by default.
/// </summary>
public sealed class TemplatePackContentTests
{
    [Fact]
    public void Pack_CarriesTheRequestedVersion()
    {
        var projectDir = SamplesLoader.FindRepoSubdirectory(Path.Combine("templates", "Gravity.Dsl.Emitter.Template"));
        var tempRoot = Directory.CreateTempSubdirectory("gravity-template-pack-").FullName;
        try
        {
            PackContentTests.RunDotnetPack(Path.Combine(projectDir, "Gravity.Dsl.Emitter.Template.csproj"), tempRoot);

            var nupkg = Path.Combine(tempRoot, "Gravity.Dsl.Emitter.Template.0.1.0-test.nupkg");
            File.Exists(nupkg).Should().BeTrue(because: "-p:Version must set the package version");

            using var archive = ZipFile.OpenRead(nupkg);
            // The template engine takes the folder holding .template.config as the scaffold's root.
            archive.GetEntry("content/content/gravity-emitter/MyEmitter.cs").Should().NotBeNull();
            var entry = archive.GetEntry("content/content/gravity-emitter/.template.config/template.json");
            entry.Should().NotBeNull();
            using var reader = new StreamReader(entry!.Open());
            using var json = System.Text.Json.JsonDocument.Parse(reader.ReadToEnd());

            json.RootElement.GetProperty("symbols").GetProperty("GravityPackageVersion")
                .GetProperty("defaultValue").GetString().Should().Be("0.1.0-test");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch { /* best effort */ }
        }
    }
}
