using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Locking;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Cli;

public static partial class CompilerPipeline
{
    /// <summary>
    /// Compares the model with its lock and returns it with its contracts, or <c>null</c>.
    /// A model that already has errors is not compared: the differences would describe a
    /// shape nobody meant.
    /// </summary>
    private static ResolvedModel? ApplyLock(
        ResolvedModel model,
        LockLocation location,
        (List<SourceFile> Files, List<Diagnostic> Diags)? wholeModel,
        ImmutableArray<Diagnostic>.Builder diags)
    {
        // An input without a single source and without a lock is no model at all.
        if (model.Files.Count == 0 && !System.IO.File.Exists(location.File)) return model;

        var found = new List<Diagnostic>();
        var file = location.Read((wholeModel?.Files ?? model.Files).Select(f => f.Path), found);
        if (file is not null && !HasFatalError(diags))
        {
            var declared = Declared(wholeModel?.Files ?? model.Files);
            // Another group that does not parse reports it itself; its entities are not gone.
            if (wholeModel is { } whole && HasFatalError(whole.Diags)) declared.UnionWith(file.Entries.Keys);
            new LockJudge(location.File, location.Command).Check(model, file, declared, found);
            if (found.Count == 0) return LockJudge.Attach(model, file, declared);
        }
        diags.AddRange(found);
        return null;
    }

    /// <summary>Entity majors written in <paramref name="files"/>.</summary>
    private static HashSet<DeclKey> Declared(IEnumerable<SourceFile> files) =>
        files.SelectMany(f => f.Declarations.OfType<EntityDecl>().Select(e =>
            new DeclKey(f.Namespace is { } ns ? ns.Name + "." + e.Name : e.Name, e.Version))).ToHashSet();
}
