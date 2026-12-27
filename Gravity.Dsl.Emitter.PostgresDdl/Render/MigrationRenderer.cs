using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Emitter.PostgresDdl.Render;

/// <summary>
/// FR-426 / FR-427 — produces the <c>migrations/</c> tree. Majors live side by
/// side in objects of their own (<c>doc_v1</c>, <c>doc_v2</c>), so V&lt;N&gt;
/// creates those of major N and leaves the others alone. Moving rows from one to the
/// other is not generated: it follows the <c>migrate</c> block, whose hand-written
/// parts only the application knows.
/// </summary>
internal static class MigrationRenderer
{
    public static void RenderAll(
        IReadOnlyList<(DeclKey Key, TopLevelDecl Decl)> versions,
        ResolvedModel model,
        PostgresDdlEmitterConfig cfg,
        string? dslNamespace,
        IReadOnlyDictionary<string, SourceFile> declToFile,
        IReadOnlySet<string> multiVersionFqns,
        IEmitterOutput sink,
        ImmutableArray<Diagnostic>.Builder diags)
    {
        if (versions.Count == 0) return;
        bool multiVersion = versions.Count > 1;
        var firstDecl = versions[0].Decl;

        // Skip migration emission for single-version value types and enums
        // (FR-427: only emit migrations when more than one version is in scope).
        if (!multiVersion && firstDecl is not EntityDecl) return;

        foreach (var (key, decl) in versions)
        {
            string? body = RenderBaseline(decl, model, key, cfg, multiVersion, declToFile, multiVersionFqns, diags);
            if (body is null) continue;
            sink.WriteFile(MigrationPath(cfg, dslNamespace, decl.Name, key.Version), body);
        }
    }

    private static string MigrationPath(PostgresDdlEmitterConfig cfg, string? ns, string declName, int version)
    {
        // Paths are RELATIVE to the emitter's own output root; the host commits
        // this buffer under <outputRoot>/<cfg.Output>, so prepending cfg.Output
        // here would double it (e.g. postgres-ddl/postgres-ddl/migrations/…).
        string dir = PostgresDdlEmitter.Combine("migrations", PostgresDdlEmitter.ComposeDirectory(ns));
        string file = cfg.MigrationPrefix + version.ToString(CultureInfo.InvariantCulture) + "__" + declName + ".sql";
        return PostgresDdlEmitter.Combine(dir, file);
    }

    private static string? RenderBaseline(
        TopLevelDecl decl,
        ResolvedModel model,
        DeclKey key,
        PostgresDdlEmitterConfig cfg,
        bool multiVersion,
        IReadOnlyDictionary<string, SourceFile> declToFile,
        IReadOnlySet<string> multiVersionFqns,
        ImmutableArray<Diagnostic>.Builder diags)
    {
        return decl switch
        {
            EntityDecl e    => EntityTableRenderer.Render(e, model, key, cfg, multiVersion, declToFile, multiVersionFqns, diags),
            ValueTypeDecl v => ValueTypeRenderer.Render(v, model, key, cfg, multiVersion, multiVersionFqns),
            EnumDecl en     => EnumRenderer.Render(en, key, cfg, multiVersion),
            _ => null,
        };
    }
}
