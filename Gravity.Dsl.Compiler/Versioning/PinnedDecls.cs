using System;
using System.Collections.Immutable;
using System.Linq;
using Gravity.Dsl.Ast;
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
