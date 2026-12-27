using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Compiler.Resolution;

/// <summary>
/// RES008: two members of one kind under one name. Versions are compared, migrated and
/// locked by member name, so a repeated one has no meaning.
/// </summary>
internal static class DuplicateNames
{
    public static void Report(DeclKey key, TopLevelDecl decl, List<Diagnostic> diagnostics)
    {
        switch (decl)
        {
            case ValueTypeDecl v:
                Fields("field", v.Fields);
                break;
            case EnumDecl n:
                Check("value", n.Variants.Select(x => (x, n.Span)));
                break;
            case EntityDecl e:
                Check("property", e.Properties.Select(p => (p.Name, p.Span)).Prepend((e.Identity.FieldName, e.Identity.Span)));
                Check("relation", e.Relations.Select(r => (r.Name, r.Span)));
                Check("state", e.Lifecycle.States.Select(s => (s, e.Lifecycle.Span)));
                Check("event", e.Events.Select(x => (x.Name, x.Span)));
                Check("command", e.Commands.Select(c => (c.Name, c.Span)));
                foreach (var x in e.Events) Fields("field of event '" + x.Name + "'", x.Payload);
                foreach (var c in e.Commands) Fields("argument of command '" + c.Name + "'", c.Arguments);
                break;
        }

        void Fields(string label, ImmutableArray<FieldDecl> fields) => Check(label, fields.Select(f => (f.Name, f.Span)));

        void Check(string label, IEnumerable<(string Name, SourceSpan Span)> names)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, span) in names)
            {
                if (seen.Add(name)) continue;
                diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, "RES008",
                    label + " '" + name + "' is declared more than once in " + key, span));
            }
        }
    }
}
