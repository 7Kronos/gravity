using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Compiler.Validation;

/// <summary>ADR 0001: VAL038 on field defaults and VAL039 on fallbacks, wherever they are written.</summary>
internal static class ValueRules
{
    public static void Validate(ResolvedModel model, List<Diagnostic> diagnostics)
    {
        foreach (var (key, source) in model.Declarations)
        {
            switch (PinnedDecls.Pin(model, key))
            {
                case ValueTypeDecl v:
                    Defaults(v.Fields);
                    break;
                case EnumDecl n:
                    Fallbacks("enum value", n.Variants, n.Fallbacks, source.Span);
                    break;
                case EntityDecl e:
                    Defaults(e.Properties.Select(DiffRules.AsField));
                    foreach (var x in e.Events) Defaults(x.Payload);
                    foreach (var c in e.Commands) Defaults(c.Arguments);
                    Fallbacks("lifecycle state", e.Lifecycle.States, e.Lifecycle.StateFallbacks, e.Lifecycle.Span);
                    break;
            }
        }

        void Defaults(IEnumerable<FieldDecl> fields)
        {
            foreach (var f in fields)
            {
                if (f.Default is null || Literals.WhyNot(f.Default, f.Type, model) is not { } why) continue;
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, RuleIds.Val038,
                    "default of '" + f.Name + "': " + why, f.Span));
            }
        }

        void Fallbacks(
            string label, ImmutableArray<string> values,
            ImmutableSortedDictionary<string, string> fallbacks, SourceSpan span)
        {
            foreach (var (value, fallback) in fallbacks)
            {
                if (!values.Contains(fallback))
                {
                    Report("fallback '" + fallback + "' of " + label + " '" + value + "' is not declared beside it");
                    continue;
                }
                string? at = value;
                for (int hops = 0; at is not null && hops <= fallbacks.Count; hops++) at = fallbacks.GetValueOrDefault(at);
                if (at is not null) Report("the fallbacks of " + label + " '" + value + "' go round in a circle");
            }

            void Report(string message) =>
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, RuleIds.Val039, message, span));
        }
    }
}
