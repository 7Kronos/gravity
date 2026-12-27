using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Gravity.Dsl.Cli;
using Microsoft.Build.Framework;
using Task = Microsoft.Build.Utilities.Task;

namespace Gravity.Dsl.MsBuild;

/// <summary>
/// Gives <c>GravityDslGenerate</c> the two inputs a timestamp on the sources does not cover:
/// where the lock file is and what it says, and which files the model is made of.
/// </summary>
public sealed class GravityDslInputsTask : Task
{
    /// <summary>The <c>@(GravityDsl)</c> items.</summary>
    [Required]
    public ITaskItem[] Sources { get; set; } = Array.Empty<ITaskItem>();

    /// <summary><c>$(GravityDslLockFile)</c>; empty looks the lock file up.</summary>
    public string LockFile { get; set; } = string.Empty;

    /// <summary>Absolute path to <c>$(MSBuildProjectDirectory)</c>.</summary>
    public string ProjectDirectory { get; set; } = string.Empty;

    /// <summary>File that records the source list and the lock; rewritten only when one of them changes.</summary>
    [Required]
    public string SourceListFile { get; set; } = string.Empty;

    /// <summary>Path of the lock file, whether it exists or not.</summary>
    [Output]
    public string ResolvedLockFile { get; set; } = string.Empty;

    /// <inheritdoc />
    public override bool Execute()
    {
        var sources = Sources.Select(i => i.GetMetadata("FullPath")).Distinct(StringComparer.Ordinal).ToList();
        sources.Sort(StringComparer.Ordinal);
        ResolvedLockFile = ResolveLock(LockFile, sources, ProjectDirectory);

        string list = LockLocation.Inputs(sources, ResolvedLockFile);
        string file = Path.GetFullPath(Path.Combine(ProjectDirectory, SourceListFile));
        if (!File.Exists(file) || File.ReadAllText(file) != list)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, list);
        }
        return true;
    }

    internal static string ResolveLock(string explicitFile, IReadOnlyList<string> sources, string projectDirectory)
    {
        string project = Path.GetFullPath(string.IsNullOrEmpty(projectDirectory) ? "." : projectDirectory);
        return string.IsNullOrEmpty(explicitFile)
            ? LockLocation.Find(sources, project)
            : Path.GetFullPath(Path.Combine(project, explicitFile));
    }
}
