using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Parsing;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Compiler.Locking;

/// <summary>How much of an entity a contract carries. Types and enums are always whole.</summary>
internal enum ClosureRole
{
    /// <summary>Target of a relation: only its identity travels.</summary>
    Identity,

    /// <summary>Returned by a command or used as a field type: its record travels, not its events and commands.</summary>
    Record,

    /// <summary>The entity the contract is about.</summary>
    Whole
}

/// <summary>
/// The closure of one entity major at one minor: pinned declarations, and the minor at
/// which each enum value and state appeared (the empty value stands for the declaration).
/// </summary>
internal sealed record Shape(
    int Minor,
    ImmutableSortedDictionary<DeclKey, TopLevelDecl> Declarations,
    ImmutableDictionary<(string Name, int Version, string Value), int> Since)
{
    /// <summary>
    /// Every declaration reachable from <paramref name="root"/> with the part of it that
    /// travels. Terminates on cycles: a declaration is walked again only when its role grows.
    /// </summary>
    public static SortedDictionary<DeclKey, ClosureRole> Walk(DeclKey root, Func<DeclKey, TopLevelDecl?> find)
    {
        var roles = new SortedDictionary<DeclKey, ClosureRole>(DeclKeyComparer.Instance);
        var pending = new Stack<(DeclKey Key, ClosureRole Role)>();
        pending.Push((root, ClosureRole.Whole));
        while (pending.Count > 0)
        {
            var (key, role) = pending.Pop();
            if (roles.TryGetValue(key, out var known) && known >= role) continue;
            roles[key] = role;
            switch (find(key))
            {
                case ValueTypeDecl v:
                    foreach (var f in v.Fields) Reach(f.Type);
                    break;
                case EntityDecl entity:
                    var e = (EntityDecl)Part(entity, role);
                    Reach(e.Identity.Type);
                    foreach (var p in e.Properties) Reach(p.Type);
                    foreach (var r in e.Relations) pending.Push((DiffRules.Target(r), ClosureRole.Identity));
                    foreach (var f in e.Events.SelectMany(x => x.Payload)) Reach(f.Type);
                    foreach (var c in e.Commands)
                    {
                        foreach (var a in c.Arguments) Reach(a.Type);
                        pending.Push((new DeclKey(c.ReturnsType, c.ReturnsVersion ?? 1), ClosureRole.Record));
                    }
                    break;
            }
        }
        return roles;

        void Reach(TypeRef type)
        {
            if (type is MapTypeRef m)
            {
                Reach(m.Key);
                Reach(m.Value);
            }
            else if (type is NamedTypeRef n)
            {
                pending.Push((new DeclKey(n.Name, n.Version ?? 1), ClosureRole.Record));
            }
        }
    }

    /// <summary>The part of a pinned declaration that travels in <paramref name="role"/>.</summary>
    public static TopLevelDecl Part(TopLevelDecl decl, ClosureRole role)
    {
        if (decl is not EntityDecl e || role == ClosureRole.Whole) return decl;
        bool record = role == ClosureRole.Record;
        return e with
        {
            Minor = 0,
            Relations = record ? e.Relations : ImmutableArray<RelationDecl>.Empty,
            Properties = record ? e.Properties : ImmutableArray<PropertyDecl>.Empty,
            Lifecycle = record
                ? e.Lifecycle with { Transitions = ImmutableArray<TransitionDecl>.Empty }
                : new LifecycleDecl(ImmutableArray<string>.Empty, ImmutableArray<TransitionDecl>.Empty, e.Lifecycle.Span),
            Events = ImmutableArray<EventDecl>.Empty,
            Commands = ImmutableArray<CommandDecl>.Empty,
        };
    }

    /// <summary>The shape the source declares today. History is added by <see cref="WithHistory"/>.</summary>
    public static Shape FromSource(ResolvedModel model, DeclKey key)
    {
        var pinned = new Dictionary<DeclKey, TopLevelDecl>();
        TopLevelDecl? Find(DeclKey k)
        {
            if (!model.Declarations.ContainsKey(k)) return null;
            if (!pinned.TryGetValue(k, out var d)) pinned[k] = d = PinnedDecls.Pin(model, k);
            return d;
        }
        var declarations = ImmutableSortedDictionary.CreateBuilder<DeclKey, TopLevelDecl>(DeclKeyComparer.Instance);
        foreach (var (k, role) in Walk(key, Find))
        {
            var part = Part(Find(k)!, role).Sorted();
            // The steps of another entity are in its own contract.
            if (part is not EntityDecl || k == key)
            {
                var source = model.Declarations[k];
                part = part.WithMigration(source.DeprecatesClause(), source.MigrateBlock());
            }
            declarations[k] = part;
        }
        return new Shape(((EntityDecl)declarations[key]).Minor, declarations.ToImmutable(),
            ImmutableDictionary<(string, int, string), int>.Empty);
    }

    /// <summary>
    /// Dates every enum value and state. What <paramref name="before"/> already had keeps its
    /// minor; the rest appeared at this one.
    /// </summary>
    public Shape WithHistory(Shape? before)
    {
        var since = ImmutableDictionary.CreateBuilder<(string, int, string), int>();
        foreach (var (key, decl) in Declarations)
        {
            foreach (var value in ValuesOf(decl).Prepend(string.Empty))
            {
                var id = (key.Fqn, key.Version, value);
                since[id] = before is not null && before.Since.TryGetValue(id, out int then) ? Math.Min(then, Minor) : Minor;
            }
        }
        return this with { Since = since.ToImmutable() };
    }

    /// <summary>Values that appeared after their declaration did, and name nothing for a reader that does not know them.</summary>
    public IEnumerable<string> MissingFallbacks() =>
        from d in Declarations
        from value in ValuesOf(d.Value)
        where Since[(d.Key.Fqn, d.Key.Version, value)] > Since[(d.Key.Fqn, d.Key.Version, string.Empty)]
            && !FallbacksOf(d.Value).ContainsKey(value)
        select "'" + value + "' of " + d.Key;

    /// <summary>Same minor, same declarations, same migrations.</summary>
    public bool SameAs(Shape other) =>
        Minor == other.Minor
        && Declarations.Keys.SequenceEqual(other.Declarations.Keys)
        && Declarations.All(d => ShapeDiff.Same(d.Value, other.Declarations[d.Key]))
        && !ChangedMigrations(other).Any();

    /// <summary>
    /// Declarations both shapes have, with another migration. It is recorded but not part of
    /// the shape: a later minor on either side may need another step.
    /// </summary>
    public IEnumerable<DeclKey> ChangedMigrations(Shape other) =>
        Declarations.Where(d => other.Declarations.TryGetValue(d.Key, out var o) && !ShapeDiff.SameMigration(d.Value, o))
            .Select(d => d.Key);

    /// <summary>The same shape without the migrations of the declarations that match.</summary>
    public Shape WithoutMigrations(Func<TopLevelDecl, bool> which) => this with
    {
        Declarations = Declarations.SetItems(Declarations.Where(d => which(d.Value))
            .Select(d => KeyValuePair.Create(d.Key, d.Value.WithMigration(null, null)))),
    };

    /// <summary>
    /// Digest of all that is frozen once shipped: the declarations and the history of their
    /// values, without the migrations.
    /// </summary>
    public string Digest(DeclKey key)
    {
        var sb = new StringBuilder(key + "." + Minor.ToString(CultureInfo.InvariantCulture) + "\n");
        var marks = Marks(key.Version);
        foreach (var d in Declarations.Values) SourceWriter.WriteLockDeclaration(sb, d.WithMigration(null, null), marks, string.Empty);
        return ShapeDiff.Digest(sb.ToString());
    }

    /// <summary>
    /// Every difference of <paramref name="next"/> from this shape, classified by
    /// <see cref="ShapeDiff"/>: an error is major, anything else minor.
    /// </summary>
    public IReadOnlyList<Diagnostic> DifferencesTo(Shape next, DeclKey root)
    {
        var sink = new DiagnosticSink();
        var theirs = Walk(root, next.Find);
        // A declaration that stopped being reachable was let go by a change of one that still
        // is: only a relation may do that without a major difference, and it carries an identity.
        foreach (var (key, role) in Walk(root, Find))
        {
            if (!theirs.TryGetValue(key, out var nextRole)) continue;
            var shared = (ClosureRole)Math.Min((int)role, (int)nextRole);
            ShapeDiff.CompareInPlace(
                Part(Declarations[key], shared), Part(next.Declarations[key], shared), key.Fqn,
                IdentityOf, next.IdentityOf, sink);
        }
        return sink.Flush();
    }

    private TopLevelDecl? Find(DeclKey key) => Declarations.GetValueOrDefault(key);

    private TypeRef? IdentityOf(DeclKey key) => (Find(key) as EntityDecl)?.Identity.Type;

    public static ImmutableArray<string> ValuesOf(TopLevelDecl decl) => decl switch
    {
        EnumDecl n => n.Variants,
        EntityDecl e => e.Lifecycle.States,
        _ => ImmutableArray<string>.Empty
    };

    public static ImmutableSortedDictionary<string, string> FallbacksOf(TopLevelDecl decl) => decl switch
    {
        EnumDecl n => n.Fallbacks,
        EntityDecl e => e.Lifecycle.StateFallbacks,
        _ => ImmutableSortedDictionary<string, string>.Empty
    };

    /// <summary>The marks worth writing: a declaration that came after x.0, a value that came after its declaration.</summary>
    public SourceWriter.SinceMarks Marks(int major) => new(major, Since
        .Where(s => s.Value > (s.Key.Value.Length == 0 ? 0 : Since[(s.Key.Name, s.Key.Version, string.Empty)]))
        .ToDictionary(s => s.Key, s => s.Value));
}
