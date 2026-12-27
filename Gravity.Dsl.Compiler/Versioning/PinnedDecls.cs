using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Compiler.Resolution;

namespace Gravity.Dsl.Compiler.Versioning;

/// <summary>
/// Pinned form of a declaration: every reference carries the fully-qualified name and the
/// major it is bound to. Two pinned declarations can be compared without knowing which
/// file they came from, and it is the form the lock file stores.
/// </summary>
internal static class PinnedDecls
{
    public static DeprecatesClause? DeprecatesClause(this TopLevelDecl decl) => decl switch
    {
        EntityDecl e => e.Deprecates,
        ValueTypeDecl v => v.Deprecates,
        EnumDecl n => n.Deprecates,
        _ => null
    };

    public static MigrateBlock? MigrateBlock(this TopLevelDecl decl) => decl switch
    {
        EntityDecl e => e.Migrate,
        ValueTypeDecl v => v.Migrate,
        EnumDecl n => n.Migrate,
        _ => null
    };

    /// <summary><paramref name="decl"/> with another migration: the major it comes from and its steps. The window is left out.</summary>
    public static TopLevelDecl WithMigration(this TopLevelDecl decl, DeprecatesClause? source, MigrateBlock? block)
    {
        source = source is null ? null : source with { UntilIso8601 = null };
        block = block is null ? null : block with { Steps = Sorted(block.Steps) };
        return decl switch
        {
            EntityDecl e => e with { Deprecates = source, Migrate = block },
            ValueTypeDecl v => v with { Deprecates = source, Migrate = block },
            EnumDecl n => n with { Deprecates = source, Migrate = block },
            _ => decl
        };
    }

    /// <summary>
    /// Members by name. Readers find them by name, so their order is no part of a contract;
    /// that of enum values and states is, because targets may number them.
    /// </summary>
    public static TopLevelDecl Sorted(this TopLevelDecl decl) => decl switch
    {
        ValueTypeDecl v => v with { Fields = By(v.Fields, f => f.Name) },
        EntityDecl e => e with
        {
            Relations = By(e.Relations, r => r.Name),
            Properties = By(e.Properties, p => p.Name),
            Lifecycle = e.Lifecycle with { Transitions = By(e.Lifecycle.Transitions, t => t.From + " " + t.To + " " + t.OnEvent) },
            Events = By(e.Events.Select(v => v with { Payload = By(v.Payload, f => f.Name) }), v => v.Name),
            Commands = By(e.Commands.Select(c => c with { Arguments = By(c.Arguments, a => a.Name) }), c => c.Name),
        },
        _ => decl
    };

    private static ImmutableArray<MigrateStep> Sorted(ImmutableArray<MigrateStep> steps) => By(
        steps.Select(s => s switch
        {
            RenameStep r => r with { Steps = Sorted(r.Steps) },
            WithinStep w => w with { Steps = Sorted(w.Steps) },
            _ => s
        }), SourceWriter.Step);

    private static ImmutableArray<T> By<T>(IEnumerable<T> items, Func<T, string> name) =>
        items.OrderBy(name, StringComparer.Ordinal).ToImmutableArray();

    /// <summary>The identity type of an entity major, pinned; <c>null</c> when it is not an entity of the model.</summary>
    public static TypeRef? IdentityOf(this ResolvedModel model, DeclKey key) =>
        model.Declarations.TryGetValue(key, out var d) && d is EntityDecl e ? Pin(e.Identity.Type, model.Bindings) : null;

    /// <summary>
    /// Pins the declaration under <paramref name="key"/>. Annotations, the
    /// <c>deprecates</c> clause and the <c>migrate</c> block are dropped: none of them is
    /// part of the shape a reader sees.
    /// </summary>
    public static TopLevelDecl Pin(ResolvedModel model, DeclKey key)
    {
        var bindings = model.Bindings;
        FieldDecl Field(FieldDecl f) => f with { Type = Pin(f.Type, bindings) };
        return model.Declarations[key] switch
        {
            ValueTypeDecl v => v with
            {
                Name = key.Fqn,
                Fields = v.Fields.Select(Field).ToImmutableArray(),
                Annotations = ImmutableArray<AnnotationDecl>.Empty,
                Deprecates = null,
                Migrate = null,
            },
            EnumDecl n => n with
            {
                Name = key.Fqn,
                Annotations = ImmutableArray<AnnotationDecl>.Empty,
                Deprecates = null,
                Migrate = null,
            },
            EntityDecl e => e with
            {
                Name = key.Fqn,
                Deprecates = null,
                Migrate = null,
                Annotations = ImmutableArray<AnnotationDecl>.Empty,
                Identity = e.Identity with { Type = Pin(e.Identity.Type, bindings) },
                Relations = e.Relations.Select(r =>
                {
                    var target = bindings.TargetOf(r);
                    return r with
                    {
                        TargetEntity = target?.Fqn ?? r.TargetEntity,
                        TargetVersion = target?.Version ?? r.TargetVersion,
                        Annotations = ImmutableArray<AnnotationDecl>.Empty,
                    };
                }).ToImmutableArray(),
                Properties = e.Properties.Select(p => p with
                {
                    Type = Pin(p.Type, bindings),
                    Annotations = ImmutableArray<AnnotationDecl>.Empty,
                }).ToImmutableArray(),
                Events = e.Events.Select(v => v with { Payload = v.Payload.Select(Field).ToImmutableArray() })
                    .ToImmutableArray(),
                Commands = e.Commands.Select(c =>
                {
                    var answer = bindings.AnswerOf(c);
                    return c with
                    {
                        Arguments = c.Arguments.Select(Field).ToImmutableArray(),
                        ReturnsType = answer?.Fqn ?? c.ReturnsType,
                        ReturnsVersion = answer?.Version ?? c.ReturnsVersion,
                    };
                }).ToImmutableArray(),
            },
            var other => throw new InvalidOperationException("unsupported declaration " + other.GetType().Name)
        };
    }

    private static TypeRef Pin(TypeRef type, ModelBindings bindings) => type switch
    {
        MapTypeRef m => m with { Key = Pin(m.Key, bindings), Value = Pin(m.Value, bindings) },
        NamedTypeRef n when bindings.TargetOf(n) is { } target => n with { Name = target.Fqn, Version = target.Version },
        _ => type
    };
}
