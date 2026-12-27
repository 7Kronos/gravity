using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Emitter.CSharp;

/// <summary>
/// Reference C# emitter for the Gravity DSL. Produces idiomatic C# 12 record
/// declarations for value types, enums, entities (record + state enum + events
/// file + commands file). Output is deterministic: declarations are walked in
/// FQN-ordinal order, files are written through <see cref="IEmitterOutput.WriteFile"/>
/// and ultimately serialised in path-sorted order by <see cref="BufferedEmitterOutput"/>.
/// </summary>
public sealed class CSharpEmitter : IEmitter
{
    /// <summary>Configuration key for the optional namespace prefix.</summary>
    public const string ConfigKeyNamespace = "namespace";

    /// <summary>Configuration key for the file-scoped-namespaces toggle.</summary>
    public const string ConfigKeyFileScopedNamespaces = "file_scoped_namespaces";

    /// <summary>Configuration key for the events-file emission toggle.</summary>
    public const string ConfigKeyEmitEvents = "emit_events";

    /// <summary>Configuration key for the commands-file emission toggle.</summary>
    public const string ConfigKeyEmitCommands = "emit_commands";

    /// <summary>Configuration key for the generation of every major under permanent names.</summary>
    public const string ConfigKeyPastMajors = "past_majors";

    /// <inheritdoc/>
    public string TargetName => "csharp";

    /// <inheritdoc/>
    public string AnnotationNamespace => "csharp";

    /// <inheritdoc/>
    public SemanticVersionRange SupportedAstVersions { get; } =
        SemanticVersionRange.Parse(">=1.0.0 <2.0.0");

    /// <inheritdoc/>
    public EmitterConfigSchema ConfigurationSchema { get; } = new(ImmutableArray.Create(
        new ConfigKey(ConfigKeyNamespace, ConfigValueKind.String, Required: false, Default: null),
        new ConfigKey(ConfigKeyFileScopedNamespaces, ConfigValueKind.Bool, Required: false, Default: true),
        new ConfigKey(ConfigKeyEmitEvents, ConfigValueKind.Bool, Required: false, Default: true),
        new ConfigKey(ConfigKeyEmitCommands, ConfigValueKind.Bool, Required: false, Default: true),
        new ConfigKey(ConfigKeyPastMajors, ConfigValueKind.Bool, Required: false, Default: false)
    ));

    /// <inheritdoc/>
    public EmitResult Emit(ResolvedModel model, EmitterConfig config, IEmitterOutput sink)
    {
        if (model is null) throw new ArgumentNullException(nameof(model));
        if (config is null) throw new ArgumentNullException(nameof(config));
        if (sink is null) throw new ArgumentNullException(nameof(sink));

        string? configPrefix = TryGetString(config, ConfigKeyNamespace);
        bool fileScoped = TryGetBool(config, ConfigKeyFileScopedNamespaces, defaultValue: true);
        bool emitEvents = TryGetBool(config, ConfigKeyEmitEvents, defaultValue: true);
        bool emitCommands = TryGetBool(config, ConfigKeyEmitCommands, defaultValue: true);

        bool pastMajors = TryGetBool(config, ConfigKeyPastMajors, defaultValue: false);

        var declToFile = BuildDeclToFile(model);
        string NamespaceOf(DeclKey key) =>
            NamespaceMapper.Compose(declToFile[key].Namespace?.Name, configPrefix);
        var typeNames = new TypeNames(model, pastMajors, NamespaceOf);
        var emitted = pastMajors ? model.Declarations.Keys.ToHashSet() : typeNames.CurrentMajors();
        var collisions = typeNames.Collisions(emitted, emitEvents, emitCommands);
        if (collisions.Length > 0) return new EmitResult(collisions);

        // Walk Declarations in (FQN ordinal, Version asc) order (FR-161, enforced by
        // ImmutableSortedDictionary<DeclKey, TopLevelDecl> with DeclKeyComparer).
        foreach (var kv in model.Declarations)
        {
            if (!emitted.Contains(kv.Key)) continue;
            var decl = kv.Value;
            var sourceFile = declToFile[kv.Key];
            var names = typeNames.In(kv.Key);
            string? dslNs = sourceFile.Namespace?.Name;
            string csharpNs = NamespaceMapper.Compose(dslNs, configPrefix);
            string dir = NamespaceMapper.ComposeDirectory(dslNs);
            string sourceRel = GravityRelativePath(sourceFile.Path, model);

            switch (decl)
            {
                case ValueTypeDecl vt:
                    EmitOne(sink, Path.Combine(dir, names.Own(vt.Name) + ".cs"), sourceRel,
                        Renderers.RenderValueType(vt, names, csharpNs, fileScoped));
                    break;
                case EnumDecl en:
                    EmitOne(sink, Path.Combine(dir, names.Own(en.Name) + ".cs"), sourceRel,
                        Renderers.RenderEnum(en, names, csharpNs, fileScoped));
                    break;
                case EntityDecl entity:
                    EmitOne(sink, Path.Combine(dir, names.Own(entity.Name) + ".cs"), sourceRel,
                        Renderers.RenderEntityRecord(entity, names, csharpNs, fileScoped));
                    EmitOne(sink, Path.Combine(dir, names.Own(entity.Name + "State") + ".cs"), sourceRel,
                        Renderers.RenderStateEnum(entity, names, csharpNs, fileScoped));
                    if (emitEvents && entity.Events.Length > 0)
                    {
                        EmitOne(sink, Path.Combine(dir, names.Own(entity.Name + "Events") + ".cs"), sourceRel,
                            Renderers.RenderEvents(entity, names, csharpNs, fileScoped));
                    }
                    if (emitCommands && entity.Commands.Length > 0)
                    {
                        EmitOne(sink, Path.Combine(dir, names.Own(entity.Name + "Commands") + ".cs"), sourceRel,
                            Renderers.RenderCommands(entity, names, csharpNs, fileScoped));
                    }
                    break;
            }
        }

        return new EmitResult(ImmutableArray<Diagnostic>.Empty);
    }

    private static void EmitOne(IEmitterOutput sink, string relPath, string sourceGravityRelPath, string body)
    {
        var formatted = CSharpFileFormatter.Format(body, sourceGravityRelPath);
        // Normalise path separators for cross-platform stability inside the buffer.
        sink.WriteFile(relPath.Replace('\\', '/'), formatted);
    }

    private static Dictionary<DeclKey, SourceFile> BuildDeclToFile(ResolvedModel model)
    {
        var map = new Dictionary<DeclKey, SourceFile>();
        foreach (var file in model.Files)
        {
            string ns = file.Namespace?.Name ?? string.Empty;
            foreach (var decl in file.Declarations)
            {
                string fqn = ns.Length == 0 ? decl.Name : ns + "." + decl.Name;
                // First-seen wins; duplicates would already be caught by the resolver.
                map.TryAdd(new DeclKey(fqn, decl.Version), file);
            }
        }
        return map;
    }

    /// <summary>
    /// Compute a stable relative path for the header. Uses the file's name without
    /// any leading directory tree so the header survives in golden files regardless
    /// of where the input root was rooted at run time.
    /// </summary>
    private static string GravityRelativePath(string fullPath, ResolvedModel model)
    {
        _ = model;
        try
        {
            return Path.GetFileName(fullPath);
        }
        catch
        {
            return fullPath;
        }
    }

    private static string? TryGetString(EmitterConfig config, string key)
    {
        if (!config.Values.TryGetValue(key, out var raw)) return null;
        return raw as string;
    }

    private static bool TryGetBool(EmitterConfig config, string key, bool defaultValue)
    {
        if (!config.Values.TryGetValue(key, out var raw)) return defaultValue;
        return raw is bool b ? b : defaultValue;
    }
}
