using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Validation;

namespace Gravity.Dsl.Compiler.Versioning;

/// <summary>
/// Reads a <c>migrate</c> block against the two majors it joins (ADR 0001, decision 5).
/// One pass yields both results: the complete plan emitters receive, and the older
/// shape as it looks once every declared and derived step is applied. Comparing the latter
/// with the newer shape leaves exactly the undeclared differences.
/// </summary>
internal static class MigrationPlanner
{
    private static readonly Conversion Same = new(ConversionKind.Same);
    private static readonly Conversion Derived = new(ConversionKind.Convert);
    private static readonly Conversion Dropped = new(ConversionKind.Dropped);
    private static readonly Conversion ByHand = new(ConversionKind.HandWritten);

    /// <summary>The plan of every chained declaration of the model.</summary>
    public static ImmutableSortedDictionary<DeclKey, DeclMigration> Plan(ResolvedModel model, DiagnosticSink sink)
    {
        var plans = ImmutableSortedDictionary.CreateBuilder<DeclKey, DeclMigration>(DeclKeyComparer.Instance);
        foreach (var (key, decl) in model.Declarations)
        {
            if (decl.DeprecatesClause() is not { } dep) continue;
            var from = new DeclKey(key.Fqn, dep.Version);
            if (dep.Version >= key.Version || !model.Declarations.TryGetValue(from, out var older)) continue;
            if (!VersionDiff.IsChained(older, decl, dep.Version)) continue;
            plans[key] = Build(model, from, key, sink).Plan;
        }
        return plans.ToImmutable();
    }

    /// <summary>VAL037 for a block with nothing to migrate from.</summary>
    public static void CheckOrphans(ResolvedModel model, DiagnosticSink sink)
    {
        foreach (var (key, decl) in model.Declarations)
        {
            if (decl.MigrateBlock() is { } block && decl.DeprecatesClause() is null)
            {
                sink.Add(new Diagnostic(DiagnosticSeverity.Error, RuleIds.Val037,
                    key + " has a 'migrate' block but no 'deprecates version <N>' naming the major it migrates from",
                    block.Span), key.Fqn, key.Version);
            }
        }
    }

    public static (TopLevelDecl Expected, DeclMigration Plan) Build(
        ResolvedModel model, DeclKey from, DeclKey to, DiagnosticSink sink)
    {
        var older = PinnedDecls.Pin(model, from);
        var newer = PinnedDecls.Pin(model, to);
        var block = model.Declarations[to].MigrateBlock();
        var steps = block?.Steps ?? ImmutableArray<MigrateStep>.Empty;
        return new Pass(model, from, to, sink).Run(older, newer, steps);
    }

    /// <summary>A field, a relation seen as the identity it carries, or the identity itself.</summary>
    private sealed record Member(string Name, TypeRef Type, LiteralValue? Default, SourceSpan Span, string? RelationTo = null);

    private sealed record Pass(ResolvedModel Model, DeclKey From, DeclKey To, DiagnosticSink Sink)
    {
        public (TopLevelDecl, DeclMigration) Run(TopLevelDecl older, TopLevelDecl newer, ImmutableArray<MigrateStep> steps)
        {
            switch (older, newer)
            {
                case (ValueTypeDecl o, ValueTypeDecl n):
                {
                    Allow(steps, "a type", MigrateTarget.Member);
                    var (fields, plan) = Fields(o.Fields, n.Fields, steps);
                    return (o with { Fields = fields }, new DeclMigration(From, To, plan));
                }
                case (EnumDecl o, EnumDecl n):
                {
                    Allow(steps, "an enum", MigrateTarget.Member);
                    var (values, plan) = Values(o.Variants, n.Variants, n.Fallbacks, steps, MigrateTarget.Member);
                    return (o with { Variants = values }, new DeclMigration(From, To, plan));
                }
                default:
                    return Entity((EntityDecl)older, (EntityDecl)newer, steps);
            }
        }

        private (TopLevelDecl, DeclMigration) Entity(EntityDecl o, EntityDecl n, ImmutableArray<MigrateStep> steps)
        {
            Allow(steps, "an entity", MigrateTarget.Member, MigrateTarget.Relation, MigrateTarget.State,
                MigrateTarget.Event, MigrateTarget.Command);

            // The identity is matched together with the properties, so a new major may
            // promote a property to identity and say so.
            var (members, memberPlan) = Match(
                o.Properties.Select(Property).Prepend(Identity(o)).ToImmutableArray(),
                n.Properties.Select(Property).Prepend(Identity(n)).ToImmutableArray(),
                steps, MigrateTarget.Member);
            var kept = memberPlan.First(m => m.From == o.Identity.FieldName);
            if (kept.To != n.Identity.FieldName && members.Any(m => m.Name == n.Identity.FieldName) && !steps.Any(s => s switch
                {
                    RemoveStep r => r.Target == MigrateTarget.Member && r.Name == o.Identity.FieldName,
                    AddStep a => a.Target == MigrateTarget.Member && a.Name == n.Identity.FieldName,
                    RenameStep r => r.Target == MigrateTarget.Member && r.To == n.Identity.FieldName,
                    ChangeStep c => c.Target == MigrateTarget.Member && c.Name == n.Identity.FieldName,
                    _ => false
                }))
            {
                // The new identity was already a field, so comparing the shapes cannot see it.
                Report(RuleIds.Val020, "identity '" + o.Identity.FieldName + "' became '" + n.Identity.FieldName + "' in " + To
                    + "; declare it in the 'migrate' block, with 'change " + n.Identity.FieldName + " by hand;'",
                    n.Identity.Span);
            }
            var identity = members.FirstOrDefault(m => m.Name == n.Identity.FieldName)
                ?? members.FirstOrDefault(m => m.Name == o.Identity.FieldName);

            var (relations, relationPlan) = Match(
                o.Relations.Select(Relation).ToImmutableArray(),
                n.Relations.Select(Relation).ToImmutableArray(),
                steps, MigrateTarget.Relation);

            var (states, statePlan) = Values(
                o.Lifecycle.States, n.Lifecycle.States, n.Lifecycle.StateFallbacks, steps, MigrateTarget.State);

            var events = Groups(
                o.Events.Select(e => (e.Name, e.Payload)), n.Events.Select(e => (e.Name, e.Payload)),
                steps, MigrateTarget.Event);
            var commands = Groups(
                o.Commands.Select(c => (c.Name, c.Arguments)), n.Commands.Select(c => (c.Name, c.Arguments)),
                steps, MigrateTarget.Command);

            // Only a declared removal takes its transitions along; the others are still reported.
            var newStates = statePlan.Where(m => m.From is not null).ToDictionary(
                m => m.From!, m => m.To ?? (states.Contains(m.From!) ? m.From : null), StringComparer.Ordinal);
            var newEvents = events.Where(e => e.Plan.From is not null)
                .ToDictionary(e => e.Plan.From!, e => e.Name, StringComparer.Ordinal);
            var commandPlans = ImmutableArray.CreateBuilder<GroupMigration>();
            var expectedCommands = ImmutableArray.CreateBuilder<CommandDecl>();
            foreach (var (plan, name, fields, inner) in commands)
            {
                var before = o.Commands.FirstOrDefault(c => c.Name == plan.From);
                var after = n.Commands.FirstOrDefault(c => c.Name == plan.To);
                if (before is null || after is null)
                {
                    commandPlans.Add(plan);
                    if (name is not null) expectedCommands.Add((before ?? after!) with { Name = name, Arguments = fields });
                    continue;
                }
                var (command, answer) = Command(before, after, inner, newEvents);
                commandPlans.Add(plan with { Answer = answer });
                expectedCommands.Add(command with { Name = name!, Arguments = fields });
            }

            var expected = o with
            {
                Identity = identity is null
                    ? o.Identity
                    : o.Identity with { FieldName = identity.Name, Type = identity.Type },
                Properties = members.Where(m => !ReferenceEquals(m, identity))
                    .Select(m => new PropertyDecl(m.Name, m.Type, ImmutableArray<AnnotationDecl>.Empty, m.Span) { Default = m.Default })
                    .ToImmutableArray(),
                Relations = relations.Select(m => ExpectedRelation(m, o, n)).ToImmutableArray(),
                Lifecycle = o.Lifecycle with
                {
                    States = states,
                    // A transition whose state or event is gone by declaration went with it.
                    Transitions = o.Lifecycle.Transitions
                        .Select(t => (From: Now(newStates, t.From), To: Now(newStates, t.To), On: Now(newEvents, t.OnEvent), T: t))
                        .Where(t => t.From is not null && t.To is not null && t.On is not null)
                        .Select(t => t.T with { From = t.From!, To = t.To!, OnEvent = t.On! })
                        .ToImmutableArray(),
                },
                Events = events.Where(e => e.Name is not null).Select(e =>
                    (o.Events.FirstOrDefault(x => x.Name == e.Plan.From) ?? n.Events.First(x => x.Name == e.Plan.To))
                        with { Name = e.Name!, Payload = e.Fields }).ToImmutableArray(),
                Commands = expectedCommands.ToImmutable(),
            };
            return (expected, new DeclMigration(From, To, memberPlan)
            {
                Relations = relationPlan,
                States = statePlan,
                Events = events.Select(e => e.Plan).ToImmutableArray(),
                Commands = commandPlans.ToImmutable(),
            });
        }

        private static string? Now(IReadOnlyDictionary<string, string?> names, string old) =>
            names.TryGetValue(old, out var now) ? now : old;

        private static Member Identity(EntityDecl e) => new(e.Identity.FieldName, e.Identity.Type, null, e.Identity.Span);

        private static Member Property(PropertyDecl p) => new(p.Name, p.Type, p.Default, p.Span);

        private Member Relation(RelationDecl r)
        {
            var target = DiffRules.Target(r);
            bool many = r.Cardinality == Cardinality.Many;
            TypeRef type = Model.IdentityOf(target) switch
            {
                PrimitiveTypeRef p => p with { IsOptional = r.IsOptional, IsArray = many },
                NamedTypeRef n => n with { IsOptional = r.IsOptional, IsArray = many },
                _ => new PrimitiveTypeRef(PrimitiveKind.Uuid, r.IsOptional, many, r.Span)
            };
            return new Member(r.Name, type, null, r.Span, target.Fqn);
        }

        /// <summary>
        /// The older relation under its expected name. A converted or added one takes the
        /// newer declaration, so nothing is left to report; an undeclared change keeps the older.
        /// </summary>
        private RelationDecl ExpectedRelation(Member m, EntityDecl o, EntityDecl n)
        {
            var after = n.Relations.FirstOrDefault(r => r.Name == m.Name);
            if (after is not null && SameType(Relation(after), m)) return after;
            return o.Relations.First(r => SameType(Relation(r), m) || r.Name == m.Name) with { Name = m.Name };
        }

        private static bool SameType(Member a, Member b) => a.RelationTo == b.RelationTo && Text(a.Type) == Text(b.Type);

        private (CommandDecl Expected, MemberMigration Answer) Command(
            CommandDecl before, CommandDecl after, ImmutableArray<MigrateStep> steps, IReadOnlyDictionary<string, string?> newEvents)
        {
            var change = steps.OfType<ChangeStep>().FirstOrDefault(s => s.Target == MigrateTarget.Returns);
            var from = new NamedTypeRef(before.ReturnsType, false, false, before.Span, before.ReturnsVersion);
            var to = new NamedTypeRef(after.ReturnsType, false, false, after.Span, after.ReturnsVersion);
            var (up, down, settled) = Convert(from, to, change, "the answer of command '" + after.Name + "'");
            var expected = before;
            if (settled)
            {
                expected = expected with { ReturnsType = after.ReturnsType, ReturnsVersion = after.ReturnsVersion };
            }

            string? sideEffect = before.SideEffectEvent is { } e && newEvents.TryGetValue(e, out var renamed)
                ? renamed ?? e : before.SideEffectEvent;
            var declared = steps.OfType<ChangeStep>().FirstOrDefault(s => s.Target == MigrateTarget.SideEffect);
            if (declared is not null)
            {
                if (sideEffect == after.SideEffectEvent)
                {
                    Wrong(declared.Span, "the side effect of command '" + after.Name + "' did not change");
                }
                sideEffect = after.SideEffectEvent;
            }
            return (expected with { SideEffectEvent = sideEffect },
                new MemberMigration(before.ReturnsType, after.ReturnsType, up, down));
        }

        // ------- events and commands -------

        /// <summary>
        /// Name is <c>null</c> when nothing is expected in the newer major: the group was
        /// removed by declaration, or is new (additions need no declaration).
        /// </summary>
        private List<(GroupMigration Plan, string? Name, ImmutableArray<FieldDecl> Fields, ImmutableArray<MigrateStep> Inner)> Groups(
            IEnumerable<(string Name, ImmutableArray<FieldDecl> Fields)> older,
            IEnumerable<(string Name, ImmutableArray<FieldDecl> Fields)> newer,
            ImmutableArray<MigrateStep> steps, MigrateTarget target)
        {
            string label = target == MigrateTarget.Event ? "event" : "command";
            var before = older.ToDictionary(g => g.Name, g => g.Fields, StringComparer.Ordinal);
            var after = newer.ToDictionary(g => g.Name, g => g.Fields, StringComparer.Ordinal);
            var match = Pair(label, before.Keys.ToList(), after.Keys.ToList(), steps, target);
            var result = new List<(GroupMigration, string?, ImmutableArray<FieldDecl>, ImmutableArray<MigrateStep>)>();
            foreach (var step in steps.OfType<WithinStep>().Where(s => s.Target == target))
            {
                if (!match.TryGetValue(step.Name, out var to) || to.Name != step.Name)
                {
                    Wrong(step.Span, label + " '" + step.Name + "' does not exist in both " + From + " and " + To);
                }
            }
            foreach (var name in before.Keys)
            {
                var found = match[name];
                if (found.Name is null)
                {
                    // Kept under its old name when undeclared, so VAL023 or VAL024 reports it.
                    result.Add((new GroupMigration(name, null, ImmutableArray<MemberMigration>.Empty),
                        found.Declared || after.ContainsKey(name) ? null : name, before[name], ImmutableArray<MigrateStep>.Empty));
                    continue;
                }
                var inner = found.Step is RenameStep r
                    ? r.Steps
                    : steps.OfType<WithinStep>().Where(s => s.Target == target && s.Name == name)
                        .SelectMany(s => s.Steps).ToImmutableArray();
                if (target == MigrateTarget.Event) Allow(inner, "an event", MigrateTarget.Member);
                else Allow(inner, "a command", MigrateTarget.Member, MigrateTarget.Returns, MigrateTarget.SideEffect);
                var (fields, plan) = Fields(before[name], after[found.Name], inner);
                result.Add((new GroupMigration(name, found.Name, plan), found.Name, fields, inner));
            }
            var taken = match.Values.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var name in after.Keys.Where(k => !taken.Contains(k)))
            {
                result.Add((new GroupMigration(null, name, ImmutableArray<MemberMigration>.Empty),
                    null, after[name], ImmutableArray<MigrateStep>.Empty));
            }
            return result;
        }

        // ------- fields -------

        private (ImmutableArray<FieldDecl>, ImmutableArray<MemberMigration>) Fields(
            ImmutableArray<FieldDecl> older, ImmutableArray<FieldDecl> newer, ImmutableArray<MigrateStep> steps)
        {
            static Member AsMember(FieldDecl f) => new(f.Name, f.Type, f.Default, f.Span);
            var (members, plan) = Match(
                older.Select(AsMember).ToImmutableArray(), newer.Select(AsMember).ToImmutableArray(),
                steps, MigrateTarget.Member);
            return (members.Select(m => new FieldDecl(m.Name, m.Type, m.Span) { Default = m.Default }).ToImmutableArray(), plan);
        }

        private (ImmutableArray<Member> Expected, ImmutableArray<MemberMigration> Plan) Match(
            ImmutableArray<Member> older, ImmutableArray<Member> newer,
            ImmutableArray<MigrateStep> steps, MigrateTarget target)
        {
            string label = target == MigrateTarget.Relation ? "relation" : "field";
            var after = newer.ToDictionary(m => m.Name, StringComparer.Ordinal);
            var match = Pair(label, older.Select(m => m.Name).ToList(), after.Keys.ToList(), steps, target);
            var expected = ImmutableArray.CreateBuilder<Member>();
            var plan = ImmutableArray.CreateBuilder<MemberMigration>();
            var changes = steps.OfType<ChangeStep>().Where(s => s.Target == target).ToList();
            foreach (var c in changes)
            {
                if (!match.TryGetValue(c.Name, out var to) || to.Name != c.Name)
                {
                    Wrong(c.Span, label + " '" + c.Name + "' does not keep its name between " + From + " and " + To);
                }
            }

            foreach (var o in older)
            {
                var found = match[o.Name];
                if (found.Name is null)
                {
                    var value = (found.Step as RemoveStep)?.Value;
                    if (value is not null) CheckValue(value, o, found.Step!.Span);
                    plan.Add(new MemberMigration(o.Name, null, Dropped, value is null ? ByHand : Constant(value)));
                    // Kept under its old name when undeclared, so VAL020 reports it.
                    if (!found.Declared && !after.ContainsKey(o.Name)) expected.Add(o);
                    continue;
                }
                var n = after[found.Name];
                var step = found.Step ?? changes.FirstOrDefault(c => c.Name == o.Name);
                var (up, down, settled) = o.RelationTo == n.RelationTo
                    ? Convert(o.Type, n.Type, step, label + " '" + n.Name + "'")
                    : Convert(o.Type, new NamedTypeRef("other", false, false, n.Span), step, label + " '" + n.Name + "'");
                plan.Add(new MemberMigration(o.Name, n.Name, up, down));
                expected.Add(settled ? n : o with { Name = n.Name });
            }

            var taken = match.Values.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var n in newer.Where(m => !taken.Contains(m.Name)))
            {
                var add = steps.OfType<AddStep>().FirstOrDefault(s => s.Target == target && s.Name == n.Name);
                if (add is not null)
                {
                    if (add.Value is not null) CheckValue(add.Value, n, add.Span);
                    plan.Add(new MemberMigration(null, n.Name, add.Value is null ? ByHand : Constant(add.Value), Dropped));
                    expected.Add(n);
                    continue;
                }
                LiteralValue? derived = n.Default
                    ?? (Narrowing.Opt(n.Type) ? new NullLiteral()
                        : n.RelationTo is not null && Narrowing.Arr(n.Type) ? new EmptyListLiteral() : null);
                plan.Add(new MemberMigration(null, n.Name, derived is null ? ByHand : Constant(derived), Dropped));
            }
            return (expected.ToImmutable(), plan.ToImmutable());
        }

        private void CheckValue(LiteralValue value, Member member, SourceSpan span)
        {
            if (member.RelationTo is not null && value is ScalarLiteral)
            {
                Report(RuleIds.Val038, "a relation has no literal value; write 'by hand'", span);
            }
            else if (Literals.WhyNot(value, member.Type, Model) is { } why)
            {
                Report(RuleIds.Val038, "value of '" + member.Name + "': " + why, span);
            }
        }

        // ------- enum values and states -------

        private (ImmutableArray<string>, ImmutableArray<MemberMigration>) Values(
            ImmutableArray<string> older, ImmutableArray<string> newer,
            ImmutableSortedDictionary<string, string> fallbacks, ImmutableArray<MigrateStep> steps, MigrateTarget target)
        {
            string label = target == MigrateTarget.State ? "state" : "value";
            foreach (var step in steps.Where(s => s.Target == target))
            {
                if (step is AddStep a) Wrong(a.Span, "an added " + label + " declares its fallback where it is listed: '" + a.Name + " fallback <existing>'");
                if (step is ChangeStep c) Wrong(c.Span, "a " + label + " has no type to change");
                if (step is RenameStep { ByHand: not HandWritten.None } r) Wrong(r.Span, "renaming a " + label + " needs no hand-written step");
            }
            var match = Pair(label, older.ToList(), newer.ToList(), steps, target);
            var expected = ImmutableArray.CreateBuilder<string>();
            var plan = ImmutableArray.CreateBuilder<MemberMigration>();
            var olderName = match.Where(m => m.Value.Name is not null)
                .ToDictionary(m => m.Value.Name!, m => m.Key, StringComparer.Ordinal);
            foreach (var v in older)
            {
                var found = match[v];
                if (found.Name is not null)
                {
                    plan.Add(new MemberMigration(v, found.Name, Same, Same));
                    expected.Add(found.Name);
                    continue;
                }
                var value = (found.Step as RemoveStep)?.Value;
                if (value is not null && !(value is ScalarLiteral { Value: AnnotationIdentValue id } && newer.Contains(id.Value)))
                {
                    Report(RuleIds.Val038, "'" + v + "' must be replaced by a " + label + " of " + To, found.Step!.Span);
                }
                plan.Add(new MemberMigration(v, null, value is null ? ByHand : Constant(value), Dropped));
                if (!found.Declared) expected.Add(v);
            }
            foreach (var v in newer.Where(v => !olderName.ContainsKey(v)))
            {
                // Follow fallbacks until one the older major knows, and hand out its older name.
                string? known = v;
                for (int hops = 0; known is not null && !olderName.ContainsKey(known); hops++)
                {
                    known = hops <= newer.Length && fallbacks.TryGetValue(known, out var next) ? next : null;
                }
                if (known is null && fallbacks.ContainsKey(v))
                {
                    Report(RuleIds.Val039, "the fallback of " + label + " '" + v + "' leads to nothing " + From + " knows",
                        Model.Declarations[To].Span);
                }
                plan.Add(new MemberMigration(null, v, Dropped,
                    known is null ? ByHand : Constant(new ScalarLiteral(new AnnotationIdentValue(olderName[known])))));
            }
            return (expected.ToImmutable(), plan.ToImmutable());
        }

        // ------- shared -------

        private readonly record struct Pairing(string? Name, bool Declared, MigrateStep? Step);

        /// <summary>
        /// Maps every older name to its newer one, or to nothing. Same name means same member
        /// unless a step says the old one was renamed or removed, or the new one is an addition.
        /// </summary>
        private Dictionary<string, Pairing> Pair(
            string label, List<string> older, List<string> newer, ImmutableArray<MigrateStep> steps, MigrateTarget target)
        {
            var result = new Dictionary<string, Pairing>(StringComparer.Ordinal);
            var targets = new HashSet<string>(StringComparer.Ordinal);
            var removals = steps.OfType<RemoveStep>().Where(s => s.Target == target).ToList();
            foreach (var r in steps.OfType<RenameStep>().Where(s => s.Target == target))
            {
                if (Named(older, r.From, From, r.Span) & Named(newer, r.To, To, r.Span))
                {
                    if (!targets.Add(r.To) || !result.TryAdd(r.From, new Pairing(r.To, true, r))) Twice(r.From, r.Span);
                }
            }
            foreach (var r in removals)
            {
                if (Named(older, r.Name, From, r.Span) && !result.TryAdd(r.Name, new Pairing(null, true, r))) Twice(r.Name, r.Span);
            }
            foreach (var a in steps.OfType<AddStep>().Where(s => s.Target == target))
            {
                if (!Named(newer, a.Name, To, a.Span)) continue;
                if (!targets.Add(a.Name)) Twice(a.Name, a.Span);
                else if (older.Contains(a.Name) && !result.ContainsKey(a.Name))
                {
                    Wrong(a.Span, label + " '" + a.Name + "' already exists in " + From + "; say what became of it with 'rename' or 'remove'");
                }
            }
            foreach (var r in removals.Where(r => newer.Contains(r.Name) && !targets.Contains(r.Name) && older.Contains(r.Name)))
            {
                Wrong(r.Span, label + " '" + r.Name + "' still exists in " + To);
            }
            foreach (var name in older.Where(n => !result.ContainsKey(n)))
            {
                bool replaced = targets.Contains(name);
                if (replaced)
                {
                    // Another member took the name, so comparing the shapes cannot see this one is gone.
                    Report(RuleIds.Val020, label + " '" + name + "' of " + From
                        + " is replaced by another of the same name; declare 'remove' or 'rename' for the old one",
                        Model.Declarations[To].Span);
                }
                result[name] = new Pairing(newer.Contains(name) && !replaced ? name : null, false, null);
            }
            return result;

            bool Named(List<string> names, string name, DeclKey where, SourceSpan span)
            {
                if (names.Contains(name)) return true;
                Wrong(span, label + " '" + name + "' does not exist in " + where);
                return false;
            }
            void Twice(string name, SourceSpan span) => Wrong(span, label + " '" + name + "' is named by more than one step");
        }

        /// <summary>Settled is false when a direction is neither derived nor declared by hand.</summary>
        private (Conversion Up, Conversion Down, bool Settled) Convert(TypeRef from, TypeRef to, MigrateStep? step, string what)
        {
            var hand = step switch
            {
                ChangeStep c => c.ByHand,
                RenameStep r => r.ByHand,
                _ => HandWritten.None
            };
            bool same = Text(from) == Text(to);
            if (same && hand == HandWritten.None)
            {
                if (step is ChangeStep) Wrong(step.Span, what + " did not change type; a change of meaning is declared 'by hand'");
                return (Same, Same, true);
            }
            var up = Direction(HandWritten.Up, from, to);
            var down = Direction(HandWritten.Down, to, from);
            return (up ?? ByHand, down ?? ByHand, up is not null && down is not null);

            Conversion? Direction(HandWritten flag, TypeRef source, TypeRef result)
            {
                if (hand.HasFlag(flag)) return ByHand;
                if (same) return Same;
                return Forward(from, to) && Derivable(source, result) ? Derived : null;
            }
        }

        /// <summary>A pin that goes back to an earlier major is never derived: VAL021 reports it.</summary>
        private static bool Forward(TypeRef from, TypeRef to) => (from, to) switch
        {
            (NamedTypeRef a, NamedTypeRef b) => (a.Version ?? 1) <= (b.Version ?? 1),
            (MapTypeRef a, MapTypeRef b) => Forward(a.Value, b.Value),
            _ => true
        };

        /// <summary>
        /// Whether every value of <paramref name="from"/> has one obvious value of
        /// <paramref name="to"/>. Two majors of one declaration convert by their own
        /// migration, which the resolver guarantees exists (RES004).
        /// </summary>
        private static bool Derivable(TypeRef from, TypeRef to)
        {
            if (Narrowing.Opt(from) && !Narrowing.Opt(to)) return false;
            if (Narrowing.Arr(from) != Narrowing.Arr(to)) return false;
            return (from, to) switch
            {
                (PrimitiveTypeRef a, PrimitiveTypeRef b) => a.Kind == b.Kind || (a.Kind, b.Kind) is
                    (PrimitiveKind.Int, PrimitiveKind.Long)
                    or (PrimitiveKind.Int, PrimitiveKind.Decimal)
                    or (PrimitiveKind.Long, PrimitiveKind.Decimal),
                (NamedTypeRef a, NamedTypeRef b) => a.Name == b.Name,
                (MapTypeRef a, MapTypeRef b) => Text(a.Key) == Text(b.Key) && Derivable(a.Value, b.Value),
                _ => false
            };
        }

        private void Allow(ImmutableArray<MigrateStep> steps, string where, params MigrateTarget[] targets)
        {
            foreach (var step in steps)
            {
                if (!targets.Contains(step.Target))
                {
                    Wrong(step.Span, "a step on a " + step.Target.ToString().ToLowerInvariant() + " has no meaning in " + where);
                }
                else if (step is AddStep { Target: MigrateTarget.Event or MigrateTarget.Command } a)
                {
                    Wrong(a.Span, "an added event or command needs no step");
                }
            }
        }

        private static Conversion Constant(LiteralValue value) => new(ConversionKind.Value, value);

        private static string Text(TypeRef type) => TypeRefRenderer.Render(type);

        private void Wrong(SourceSpan span, string message) => Report(RuleIds.Val037, "migrate: " + message, span);

        private void Report(string ruleId, string message, SourceSpan span) =>
            Sink.Add(new Diagnostic(DiagnosticSeverity.Error, ruleId, message, span), To.Fqn, To.Version);
    }
}
