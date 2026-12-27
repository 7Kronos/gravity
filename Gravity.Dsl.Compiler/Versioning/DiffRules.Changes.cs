using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Validation;

namespace Gravity.Dsl.Compiler.Versioning;

/// <summary>
/// ADR 0001 additions to the per-pair rules: the differences VAL020..VAL026 do not see
/// (VAL032..VAL036), and an info for each addition an older reader is not hurt by.
/// </summary>
internal static partial class DiffRules
{
    private static void Report(
        DiagnosticSink sink, TopLevelDecl next, string fqn, SourceSpan span,
        DiagnosticSeverity severity, string ruleId, string what) =>
        sink.Add(new Diagnostic(severity, ruleId, what + " in " + new DeclKey(fqn, next.Version), span), fqn, next.Version);

    /// <summary>VAL032 and VAL033 on properties, value-type fields, payloads and arguments; VAL020 and VAL033 on the identity.</summary>
    public static void ApplyFieldChanges(TopLevelDecl prev, TopLevelDecl next, string fqn, DiagnosticSink sink)
    {
        if (prev is ValueTypeDecl vp && next is ValueTypeDecl vn)
        {
            Fields("field", vp.Fields, vn.Fields);
        }
        if (prev is not EntityDecl ep || next is not EntityDecl en) return;

        var (idBefore, idAfter) = (ep.Identity, en.Identity);
        if (idBefore.FieldName != idAfter.FieldName)
        {
            Report(sink, next, fqn, idAfter.Span, DiagnosticSeverity.Error, RuleIds.Val020,
                "identity '" + idBefore.FieldName + "' became '" + idAfter.FieldName + "'");
        }
        else if (Text(idBefore.Type) != Text(idAfter.Type))
        {
            TypeChanged("identity '" + idAfter.FieldName + "'", idBefore.Type, idAfter.Type, idAfter.Span);
        }
        Fields("property",
            ep.Properties.Select(AsField).ToImmutableArray(), en.Properties.Select(AsField).ToImmutableArray());
        foreach (var e in en.Events)
        {
            var before = ep.Events.FirstOrDefault(x => x.Name == e.Name);
            if (before is not null) Fields("payload field " + e.Name, before.Payload, e.Payload);
            else Added("event '" + e.Name + "'", e.Span);
        }
        foreach (var c in en.Commands)
        {
            var before = ep.Commands.FirstOrDefault(x => x.Name == c.Name);
            if (before is not null) Fields("argument " + c.Name, before.Arguments, c.Arguments, isArguments: true);
            else Added("command '" + c.Name + "'", c.Span);
        }

        void Fields(string label, ImmutableArray<FieldDecl> before, ImmutableArray<FieldDecl> after, bool isArguments = false)
        {
            foreach (var f in after)
            {
                string name = label + " '" + f.Name + "'";
                var old = before.FirstOrDefault(x => x.Name == f.Name);
                if (old is not null)
                {
                    // Narrowings belong to VAL021 and VAL026.
                    if (Text(old.Type) != Text(f.Type) && !Narrowing.IsNarrowing(old.Type, f.Type))
                    {
                        TypeChanged(name, old.Type, f.Type, f.Span);
                    }
                }
                else if (Narrowing.Opt(f.Type) || f.Default is not null)
                {
                    Added((f.Default is null ? "optional " : "defaulted ") + name, f.Span);
                }
                else if (!isArguments) // a required argument is VAL026
                {
                    Report(sink, next, fqn, f.Span, DiagnosticSeverity.Error, RuleIds.Val032,
                        "required " + name + " added without a default");
                }
            }
        }

        void Added(string what, SourceSpan span) =>
            Report(sink, next, fqn, span, DiagnosticSeverity.Info, string.Empty, what + " added");

        void TypeChanged(string name, TypeRef from, TypeRef to, SourceSpan span) =>
            Report(sink, next, fqn, span, DiagnosticSeverity.Error, RuleIds.Val033,
                name + " changed type from " + Text(from) + " to " + Text(to));
    }

    /// <summary>
    /// A relation carries the identity of its target. Moving it to another major of the
    /// same entity changes nothing a reader receives as long as the identity type is the same.
    /// </summary>
    public static void ApplyRelationChanges(
        TopLevelDecl prev, TopLevelDecl next, string fqn,
        Func<DeclKey, TypeRef?> prevIdentity, Func<DeclKey, TypeRef?> nextIdentity, DiagnosticSink sink)
    {
        if (prev is not EntityDecl ep || next is not EntityDecl en) return;
        foreach (var r in ep.Relations)
        {
            if (en.Relations.Any(x => x.Name == r.Name)) continue;
            Report(sink, next, fqn, en.Span, DiagnosticSeverity.Error, RuleIds.Val020, "relation '" + r.Name + "' removed");
        }
        foreach (var r in en.Relations)
        {
            string name = "relation '" + r.Name + "'";
            var old = ep.Relations.FirstOrDefault(x => x.Name == r.Name);
            if (old is null)
            {
                bool absentIsLegal = r.IsOptional || r.Cardinality == Cardinality.Many;
                Report(sink, next, fqn, r.Span,
                    absentIsLegal ? DiagnosticSeverity.Info : DiagnosticSeverity.Error,
                    absentIsLegal ? string.Empty : RuleIds.Val032,
                    absentIsLegal ? name + " added" : "required " + name + " added; it cannot have a default");
                continue;
            }
            var (from, to) = (Target(old), Target(r));
            string idBefore = Identity(prevIdentity(from)), idAfter = Identity(nextIdentity(to));
            if (from.Fqn != to.Fqn || old.IsOptional != r.IsOptional || old.Cardinality != r.Cardinality || idBefore != idAfter)
            {
                Report(sink, next, fqn, r.Span, DiagnosticSeverity.Error, RuleIds.Val033,
                    name + " changed from " + Describe(old, idBefore) + " to " + Describe(r, idAfter));
            }
            else if (from.Version != to.Version)
            {
                Report(sink, next, fqn, r.Span, DiagnosticSeverity.Info, string.Empty, name + " moved to " + to);
            }
        }

        static string Identity(TypeRef? type) => type is null ? "unknown" : Text(type);
        static string Describe(RelationDecl r, string identity) =>
            Target(r) + (r.IsOptional ? "?" : string.Empty) + " " + r.Cardinality.ToString().ToLowerInvariant()
                + " (identity " + identity + ")";
    }

    /// <summary>VAL034 and VAL035: enum values, and lifecycle states, which every target emits as an enum.</summary>
    public static void ApplyValueChanges(TopLevelDecl prev, TopLevelDecl next, string fqn, DiagnosticSink sink)
    {
        if (prev is EnumDecl np && next is EnumDecl nn)
        {
            foreach (var v in np.Variants)
            {
                if (nn.Variants.Contains(v)) continue;
                Report(sink, next, fqn, nn.Span, DiagnosticSeverity.Error, RuleIds.Val034, "enum value '" + v + "' removed");
            }
            Added("enum value", np.Variants, nn.Variants, nn.Fallbacks, nn.Span);
        }
        else if (prev is EntityDecl ep && next is EntityDecl en)
        {
            Added("lifecycle state", ep.Lifecycle.States, en.Lifecycle.States, en.Lifecycle.StateFallbacks, en.Lifecycle.Span);
        }

        void Added(
            string label, ImmutableArray<string> before, ImmutableArray<string> after,
            ImmutableSortedDictionary<string, string> fallbacks, SourceSpan span)
        {
            foreach (var v in after)
            {
                if (before.Contains(v)) continue;
                bool declared = fallbacks.ContainsKey(v);
                Report(sink, next, fqn, span,
                    declared ? DiagnosticSeverity.Info : DiagnosticSeverity.Error,
                    declared ? string.Empty : RuleIds.Val035,
                    label + " '" + v + "' added" + (declared ? string.Empty : " without a fallback; write '" + v + " fallback <existing value>'"));
            }
        }
    }

    /// <summary>VAL036: the answer or the side effect of a surviving command (ADR 0002, decision 2).</summary>
    public static void ApplyCommandChanges(TopLevelDecl prev, TopLevelDecl next, string fqn, DiagnosticSink sink)
    {
        if (prev is not EntityDecl ep || next is not EntityDecl en) return;
        foreach (var c in en.Commands)
        {
            var old = ep.Commands.FirstOrDefault(x => x.Name == c.Name);
            if (old is null) continue;
            if (old.ReturnsType != c.ReturnsType || old.ReturnsVersion != c.ReturnsVersion)
            {
                Report(sink, next, fqn, c.Span, DiagnosticSeverity.Error, RuleIds.Val036,
                    "command '" + c.Name + "' answers " + Answer(c) + " instead of " + Answer(old));
            }
            if (old.SideEffectEvent != c.SideEffectEvent)
            {
                Report(sink, next, fqn, c.Span, DiagnosticSeverity.Error, RuleIds.Val036,
                    "command '" + c.Name + "' changed its side effect from " + (old.SideEffectEvent ?? "none")
                        + " to " + (c.SideEffectEvent ?? "none"));
            }
        }

        static string Answer(CommandDecl c) => new DeclKey(c.ReturnsType, c.ReturnsVersion ?? 1).ToString();
    }

    internal static DeclKey Target(RelationDecl r) => new(r.TargetEntity, r.TargetVersion ?? 1);

    internal static FieldDecl AsField(PropertyDecl p) => new(p.Name, p.Type, p.Span) { Default = p.Default };

    private static string Text(TypeRef type) => TypeRefRenderer.Render(type);
}
