using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Emitter.CSharp;

/// <summary>
/// C# names of a model with several majors. Major 1 keeps the bare name and major N is
/// suffixed <c>VN</c>, for the type and for everything generated from it (<c>Money</c>,
/// <c>MoneyV2</c>, <c>EmployeeStateV2</c>), so a name never changes which shape it means.
/// </summary>
/// <remarks>
/// Without <c>past_majors</c>, a declaration that never had another version keeps the bare
/// name whatever its number: that is what was generated before majors could coexist. The lock
/// file remembers the versions that were retired.
/// </remarks>
internal sealed class TypeNames(ResolvedModel model, bool pastMajors, Func<DeclKey, string> namespaceOf)
{
    /// <summary>Rule id: two generated types would have one name.</summary>
    public const string CollisionRule = "CSE001";

    private string Suffix(DeclKey key) =>
        key.Version > 1 && (pastMajors || model.VersionIndex[key.Fqn].Length > 1
            || (model.KnownMajors.TryGetValue(key.Fqn, out var known) && known.Length > 1))
            ? "V" + key.Version.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

    /// <summary>Names as seen from inside <paramref name="key"/>.</summary>
    public Scope In(DeclKey key) => new(this, key);

    /// <summary>The highest major of every declaration, and whatever else they pin.</summary>
    public HashSet<DeclKey> CurrentMajors()
    {
        var found = new HashSet<DeclKey>();
        var pending = new Stack<DeclKey>(model.VersionIndex.Select(v => new DeclKey(v.Key, v.Value[^1])));
        while (pending.Count > 0)
        {
            var key = pending.Pop();
            if (!found.Add(key)) continue;
            switch (model.Declarations[key])
            {
                case ValueTypeDecl v:
                    foreach (var f in v.Fields) Follow(f.Type);
                    break;
                case EntityDecl e:
                    Follow(e.Identity.Type);
                    foreach (var p in e.Properties) Follow(p.Type);
                    foreach (var f in e.Events.SelectMany(x => x.Payload)) Follow(f.Type);
                    foreach (var c in e.Commands)
                    {
                        foreach (var a in c.Arguments) Follow(a.Type);
                        if (model.Bindings.AnswerOf(c) is { } answer) pending.Push(answer);
                    }
                    break;
            }
        }
        return found;

        void Follow(TypeRef type)
        {
            if (type is MapTypeRef m)
            {
                Follow(m.Key);
                Follow(m.Value);
            }
            else if (type is NamedTypeRef n && model.Bindings.TargetOf(n) is { } target)
            {
                pending.Push(target);
            }
        }
    }

    /// <summary>
    /// CSE001 for each generated name two declarations claim, when a version suffix is
    /// involved: a declared <c>MoneyV2</c> beside <c>Money</c> version 2.
    /// </summary>
    public ImmutableArray<Diagnostic> Collisions(IReadOnlySet<DeclKey> emitted, bool events, bool commands)
    {
        var owners = new SortedDictionary<string, List<(DeclKey Key, string Name)>>(StringComparer.Ordinal);
        foreach (var (key, decl) in model.Declarations)
        {
            if (!emitted.Contains(key)) continue;
            IEnumerable<string> generated = new[] { decl.Name };
            if (decl is EntityDecl e)
            {
                generated = generated.Append(e.Name + "State");
                if (events) generated = generated.Concat(e.Events.Select(x => x.Name));
                if (commands) generated = generated.Concat(e.Commands.Select(x => x.Name));
            }
            foreach (var name in generated)
            {
                string full = namespaceOf(key) + "." + name + Suffix(key);
                if (!owners.TryGetValue(full, out var list)) owners[full] = list = new();
                list.Add((key, name));
            }
        }
        return owners.Where(o => o.Value.Count > 1 && o.Value.Any(x => Suffix(x.Key).Length > 0))
            .Select(o => new Diagnostic(DiagnosticSeverity.Error, CollisionRule,
                "the C# name '" + o.Key + "' would be generated for " + string.Join(" and for ",
                    o.Value.Select(x => "'" + x.Name + "' of " + x.Key))
                    + "; major N of a name is generated as '<name>VN', so rename the declaration that uses that form",
                model.Declarations[o.Value[^1].Key].Span))
            .ToImmutableArray();
    }

    /// <summary>The names used while rendering one declaration.</summary>
    public sealed class Scope(TypeNames names, DeclKey self)
    {
        /// <summary>A type generated from the declaration itself: its own, its state enum, an event, a command.</summary>
        public string Own(string name) => name + names.Suffix(self);

        /// <summary>The type a reference names, at the major it pins.</summary>
        public string Of(NamedTypeRef type) => names.Reference(self, type.Name, names.Model.Bindings.TargetOf(type));

        /// <summary>The type a command returns.</summary>
        public string Answer(CommandDecl command) =>
            names.Reference(self, command.ReturnsType, names.Model.Bindings.AnswerOf(command));

        /// <summary>C# type of the identity a relation carries; <c>Guid</c> when the target is unknown.</summary>
        public string IdentityOf(RelationDecl relation) =>
            names.Model.Bindings.TargetOf(relation) is { } target && names.Model.Declarations[target] is EntityDecl e
                ? TypeMapper.Render(e.Identity.Type, Of)
                : "Guid";
    }

    private ResolvedModel Model => model;

    private string Reference(DeclKey from, string written, DeclKey? target)
    {
        if (target is not { } key) return written;
        string name = written + Suffix(key);
        // Past majors are compiled as a set of their own, so a name from another namespace is
        // written in full. The default output keeps the simple name it always had.
        return pastMajors && namespaceOf(key) != namespaceOf(from) ? "global::" + namespaceOf(key) + "." + name : name;
    }
}
