using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Compiler.Resolution;

/// <summary>
/// Resolves a set of parsed <see cref="SourceFile"/>s into a <see cref="ResolvedModel"/>:
/// merges per-file declarations into a single <see cref="DeclKey"/>-keyed map, validates
/// the import graph (cycles, missing files, ambiguous simple names), and admits
/// multi-version coexistence only through an explicit <c>deprecates</c> chain
/// (Phase 8, FR-120..FR-127). Rules emitted: <c>RES001..RES008</c>.
/// </summary>
public static class Resolver
{
    /// <summary>
    /// Resolve every file in <paramref name="files"/> against the canonicalized
    /// <paramref name="inputRoot"/>. Imports must be relative paths that, after
    /// canonicalization, resolve at or beneath <paramref name="inputRoot"/>;
    /// anything else is rejected with <c>RES006</c>.
    /// </summary>
    public static ResolveResult Resolve(IReadOnlyList<SourceFile> files, string inputRoot)
    {
        if (files is null) throw new ArgumentNullException(nameof(files));
        if (inputRoot is null) throw new ArgumentNullException(nameof(inputRoot));

        var diagnostics = new List<Diagnostic>();
        var bindings = new Dictionary<object, DeclKey>(ReferenceEqualityComparer.Instance);
        string canonicalInputRoot = Path.GetFullPath(inputRoot);

        // Sort input files by path for determinism (plan.md §4).
        var sortedFiles = new List<SourceFile>(files);
        sortedFiles.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));

        // Index files by absolute and normalized path so import resolution is deterministic.
        var byPath = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
        foreach (var f in sortedFiles)
        {
            byPath[NormalizePath(f.Path)] = f;
        }

        // FQN → list of (DeclKey, decl) pairs, collected before chain admission so we
        // can apply the multi-version rules of FR-121..FR-123 in a single pass.
        var declMap = ImmutableSortedDictionary.CreateBuilder<DeclKey, TopLevelDecl>(DeclKeyComparer.Instance);
        var sameVersionDuplicate = new HashSet<DeclKey>();
        foreach (var f in sortedFiles)
        {
            string ns = f.Namespace?.Name ?? string.Empty;
            foreach (var decl in f.Declarations)
            {
                string fqn = ns.Length == 0 ? decl.Name : ns + "." + decl.Name;
                var key = new DeclKey(fqn, decl.Version);
                if (declMap.ContainsKey(key))
                {
                    // FR-121: same (FQN, Version) — unchanged Phase 0–3 duplicate-version error.
                    if (sameVersionDuplicate.Add(key))
                    {
                        diagnostics.Add(new Diagnostic(
                            DiagnosticSeverity.Error,
                            "RES004",
                            Kind(decl) + " '" + fqn + "' is declared more than once; multi-version coexistence requires a deprecates chain",
                            decl.Span));
                    }
                    continue;
                }
                declMap[key] = decl;
            }
        }

        // FR-122 / FR-123: walk FQN groups with multiple versions and require a deprecates
        // chain between every adjacent pair. Build the version index from the same data so
        // it is consistent with what survives in declMap.
        var versionIndex = BuildVersionIndex(declMap);
        foreach (var kv in versionIndex)
        {
            var fqn = kv.Key;
            var versions = kv.Value;
            if (versions.Length <= 1) continue;
            for (int i = 1; i < versions.Length; i++)
            {
                int prev = versions[i - 1];
                int next = versions[i];
                var nextDecl = declMap[new DeclKey(fqn, next)];
                bool chained = nextDecl.GetType() == declMap[new DeclKey(fqn, prev)].GetType()
                    && nextDecl.DeprecatesClause() is { } dep
                    && dep.Version == prev;
                if (!chained)
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        "RES004",
                        Kind(nextDecl) + " '" + fqn + "' is declared more than once; multi-version coexistence requires a deprecates chain",
                        nextDecl.Span));
                }
            }
        }

        foreach (var (key, decl) in declMap) DuplicateNames.Report(key, decl, diagnostics);

        // Validate import graph: missing imports, cycles.
        var fileImports = new Dictionary<string, ImmutableSortedDictionary<string, TopLevelDecl>>(StringComparer.Ordinal);

        // Build adjacency for cycle detection (file -> imported files).
        var importsResolved = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var f in sortedFiles)
        {
            var resolvedPaths = new List<string>();
            foreach (var imp in f.Imports)
            {
                // RES006a: rooted import paths are rejected outright; the resolver only
                // accepts relative paths that resolve inside the input root.
                if (Path.IsPathRooted(imp.RelativePath))
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        "RES006",
                        "import '" + imp.RelativePath + "' must be a relative path within the input root",
                        imp.Span));
                    continue;
                }
                string resolved = NormalizePath(
                    Path.Combine(Path.GetDirectoryName(f.Path) ?? string.Empty, imp.RelativePath));
                // RES006b: canonicalized import must remain at or under the input root.
                if (!IsWithinRoot(resolved, canonicalInputRoot))
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        "RES006",
                        "import '" + imp.RelativePath + "' resolves outside the input root '" + canonicalInputRoot + "'",
                        imp.Span));
                    continue;
                }
                if (!byPath.ContainsKey(resolved))
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        "RES002",
                        "import '" + imp.RelativePath + "' could not be resolved (file not found at " + resolved + ")",
                        imp.Span));
                    continue;
                }
                resolvedPaths.Add(resolved);
            }
            importsResolved[NormalizePath(f.Path)] = resolvedPaths;
        }

        // Cycle detection via DFS.
        var cycleReported = new HashSet<string>(StringComparer.Ordinal);
        var color = new Dictionary<string, int>(StringComparer.Ordinal); // 0=white, 1=gray, 2=black
        foreach (var f in sortedFiles)
        {
            DetectCycles(NormalizePath(f.Path), importsResolved, color, new Stack<string>(),
                cycleReported, diagnostics, byPath);
        }

        // Per-file import scope: simple-name -> canonical decl (max-version preferred).
        // Ambiguity caught at first use (RES005) but we precompute the conflicting simple
        // names and emit RES005 once per file/name.
        foreach (var f in sortedFiles)
        {
            string fpath = NormalizePath(f.Path);
            var simpleScope = ImmutableSortedDictionary.CreateBuilder<string, TopLevelDecl>(StringComparer.Ordinal);

            // Helper: pick the max-version decl for a given simple name out of (ns + name).
            void Bind(string simpleName, string fqn)
            {
                if (!versionIndex.TryGetValue(fqn, out var vs) || vs.Length == 0) return;
                int maxVersion = vs[vs.Length - 1];
                if (declMap.TryGetValue(new DeclKey(fqn, maxVersion), out var canonical))
                {
                    simpleScope[simpleName] = canonical;
                }
            }

            // Add own declarations first (own simple names always win over imports for this file).
            string ns = f.Namespace?.Name ?? string.Empty;
            foreach (var decl in f.Declarations)
            {
                string fqn = ns.Length == 0 ? decl.Name : ns + "." + decl.Name;
                Bind(decl.Name, fqn);
            }

            // Track which imported file each simple name came from for ambiguity reporting.
            var importedFrom = new Dictionary<string, string>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);

            if (importsResolved.TryGetValue(fpath, out var imps))
            {
                foreach (var impPath in imps)
                {
                    if (!byPath.TryGetValue(impPath, out var imported)) continue;
                    string impNs = imported.Namespace?.Name ?? string.Empty;
                    foreach (var decl in imported.Declarations)
                    {
                        string fqn = impNs.Length == 0 ? decl.Name : impNs + "." + decl.Name;
                        if (!versionIndex.TryGetValue(fqn, out var vs) || vs.Length == 0) continue;
                        int maxVersion = vs[vs.Length - 1];
                        if (!declMap.TryGetValue(new DeclKey(fqn, maxVersion), out var canonical)) continue;
                        // Own decls override imports without conflict; only imports vs imports conflict.
                        if (simpleScope.TryGetValue(decl.Name, out var existing))
                        {
                            // If the existing entry is the same canonical declaration (e.g. same file imported via
                            // different paths) skip; otherwise mark ambiguous.
                            if (!ReferenceEquals(existing, canonical))
                            {
                                if (importedFrom.ContainsKey(decl.Name))
                                {
                                    // Both came from imports — ambiguous.
                                    if (!ambiguous.Contains(decl.Name))
                                    {
                                        ambiguous.Add(decl.Name);
                                        diagnostics.Add(new Diagnostic(
                                            DiagnosticSeverity.Error,
                                            "RES005",
                                            "name '" + decl.Name + "' is ambiguous; imported from "
                                                + importedFrom[decl.Name] + " and " + impPath,
                                            f.Imports.Length > 0 ? f.Imports[0].Span : decl.Span));
                                    }
                                }
                            }
                            continue;
                        }
                        simpleScope[decl.Name] = canonical;
                        importedFrom[decl.Name] = impPath;
                    }
                }
            }

            fileImports[fpath] = simpleScope.ToImmutable();
        }

        // Build a per-file map: simple-name -> FQN, for version-aware lookups in CheckTypeRef.
        var fileSimpleToFqn = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var f in sortedFiles)
        {
            string fpath = NormalizePath(f.Path);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            string ns = f.Namespace?.Name ?? string.Empty;
            // Own decls
            foreach (var decl in f.Declarations)
            {
                string fqn = ns.Length == 0 ? decl.Name : ns + "." + decl.Name;
                map[decl.Name] = fqn;
            }
            // Imports
            if (importsResolved.TryGetValue(fpath, out var imps))
            {
                foreach (var impPath in imps)
                {
                    if (!byPath.TryGetValue(impPath, out var imported)) continue;
                    string impNs = imported.Namespace?.Name ?? string.Empty;
                    foreach (var decl in imported.Declarations)
                    {
                        string fqn = impNs.Length == 0 ? decl.Name : impNs + "." + decl.Name;
                        if (!map.ContainsKey(decl.Name))
                        {
                            map[decl.Name] = fqn;
                        }
                    }
                }
            }
            fileSimpleToFqn[fpath] = map;
        }

        // RES003 / RES007: every reference must name a declaration in scope, and must name
        // its version once that declaration has more than one (ADR 0001).
        foreach (var f in sortedFiles)
        {
            string fpath = NormalizePath(f.Path);
            var references = new ReferenceBinder(fileSimpleToFqn[fpath], versionIndex, bindings, diagnostics);
            foreach (var decl in f.Declarations)
            {
                if (decl is EntityDecl entity)
                {
                    references.Bind(entity.Identity.Type);
                    foreach (var rel in entity.Relations)
                    {
                        references.Bind(rel.TargetEntity, rel.TargetVersion, rel.Span, rel);
                    }
                    foreach (var prop in entity.Properties) references.Bind(prop.Type);
                    foreach (var evt in entity.Events)
                    {
                        foreach (var fld in evt.Payload) references.Bind(fld.Type);
                    }
                    foreach (var cmd in entity.Commands)
                    {
                        foreach (var arg in cmd.Arguments) references.Bind(arg.Type);
                        references.Bind(cmd.ReturnsType, cmd.ReturnsVersion, cmd.Span, cmd);
                    }
                }
                else if (decl is ValueTypeDecl vt)
                {
                    foreach (var fld in vt.Fields) references.Bind(fld.Type);
                }
            }
        }

        // Phase 8 (P8c): RES004 (multi-version coexistence without a deprecates chain)
        // no longer voids the model so the validator's breaking-change pass can still
        // run (and the per-decl rules VAL027/VAL028/VAL029/VAL030 can fire on the
        // surviving declarations). The pipeline still reports failure because the
        // RES004 diagnostic remains an Error; codegen will not run while any Error
        // is present, so user-facing semantics are unchanged.
        bool hasFatal = false;
        foreach (var d in diagnostics)
        {
            if (d.Severity == DiagnosticSeverity.Error &&
                (d.RuleId == "RES001" || d.RuleId == "RES002" || d.RuleId == "RES003"
                    || d.RuleId == "RES005" || d.RuleId == "RES006" || d.RuleId == "RES008"))
            {
                hasFatal = true;
                break;
            }
        }

        if (hasFatal) return new ResolveResult(null, diagnostics);
        var model = new ResolvedModel(declMap.ToImmutable(), sortedFiles, fileImports)
        {
            VersionIndex = versionIndex,
            Bindings = new ModelBindings(bindings),
        };
        return new ResolveResult(model with { Migrations = MigrationPlanner.Plan(model, new DiagnosticSink()) }, diagnostics);
    }

    private static string Kind(TopLevelDecl decl) => decl switch
    {
        ValueTypeDecl => "type",
        EnumDecl => "enum",
        _ => "entity"
    };

    /// <summary>
    /// Build the FQN → versions-ascending index (FR-122). Consumed by the
    /// multi-version admission and by the rule that a reference names its version.
    /// </summary>
    private static ImmutableSortedDictionary<string, ImmutableArray<int>> BuildVersionIndex(
        ImmutableSortedDictionary<DeclKey, TopLevelDecl>.Builder declMap)
    {
        var grouped = new SortedDictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var kv in declMap)
        {
            if (!grouped.TryGetValue(kv.Key.Fqn, out var list))
            {
                list = new List<int>();
                grouped[kv.Key.Fqn] = list;
            }
            list.Add(kv.Key.Version);
        }
        var builder = ImmutableSortedDictionary.CreateBuilder<string, ImmutableArray<int>>(StringComparer.Ordinal);
        foreach (var kv in grouped)
        {
            kv.Value.Sort();
            builder[kv.Key] = kv.Value.ToImmutableArray();
        }
        return builder.ToImmutable();
    }

    /// <summary>Binds the references of one file, reporting <c>RES003</c> and <c>RES007</c>.</summary>
    private sealed record ReferenceBinder(
        IReadOnlyDictionary<string, string> SimpleToFqn,
        ImmutableSortedDictionary<string, ImmutableArray<int>> VersionIndex,
        Dictionary<object, DeclKey> Bindings,
        List<Diagnostic> Diagnostics)
    {
        public void Bind(TypeRef type)
        {
            // The key of a map is constrained to a scalar primitive (VAL031), but
            // recursing is harmless and keeps named-type values resolvable.
            if (type is MapTypeRef map)
            {
                Bind(map.Key);
                Bind(map.Value);
            }
            else if (type is NamedTypeRef named)
            {
                Bind(named.Name, named.Version, named.Span, named);
            }
        }

        public void Bind(string name, int? version, SourceSpan span, object node)
        {
            if (!SimpleToFqn.TryGetValue(name, out var fqn) || !VersionIndex.TryGetValue(fqn, out var versions))
            {
                Error("RES003", "name '" + name + "' is not defined or imported in this scope", span);
                return;
            }
            if (version is { } requested)
            {
                if (versions.Contains(requested))
                {
                    Bindings[node] = new DeclKey(fqn, requested);
                    return;
                }
                Error("RES003",
                    "type '" + name + "@" + requested.ToString(CultureInfo.InvariantCulture)
                        + "' is not declared; '" + name + "' exists with versions " + FormatVersionList(versions),
                    span);
                return;
            }
            // Bound to the highest so later passes can run; the error still fails the build.
            Bindings[node] = new DeclKey(fqn, versions[^1]);
            if (versions.Length > 1)
            {
                Error("RES007",
                    "reference to '" + name + "' must name its version: '" + name + "' has versions "
                        + FormatVersionList(versions) + "; write '" + name + "@"
                        + versions[^2].ToString(CultureInfo.InvariantCulture) + "' to keep what it meant before version "
                        + versions[^1].ToString(CultureInfo.InvariantCulture) + ", or '" + name + "@"
                        + versions[^1].ToString(CultureInfo.InvariantCulture) + "' to move to it",
                    span);
            }
        }

        private void Error(string ruleId, string message, SourceSpan span) =>
            Diagnostics.Add(new Diagnostic(DiagnosticSeverity.Error, ruleId, message, span));
    }

    private static string FormatVersionList(ImmutableArray<int> versions)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < versions.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(versions[i].ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static void DetectCycles(
        string node,
        Dictionary<string, List<string>> graph,
        Dictionary<string, int> color,
        Stack<string> stack,
        HashSet<string> cycleReported,
        List<Diagnostic> diagnostics,
        Dictionary<string, SourceFile> byPath)
    {
        if (color.TryGetValue(node, out var c) && c != 0)
        {
            return;
        }
        color[node] = 1;
        stack.Push(node);
        if (graph.TryGetValue(node, out var children))
        {
            foreach (var child in children)
            {
                if (!color.TryGetValue(child, out var cc) || cc == 0)
                {
                    DetectCycles(child, graph, color, stack, cycleReported, diagnostics, byPath);
                }
                else if (cc == 1)
                {
                    // Cycle detected; collect path.
                    var pathArr = stack.ToArray();
                    Array.Reverse(pathArr);
                    int idx = Array.IndexOf(pathArr, child);
                    var cycle = idx >= 0 ? new List<string>() : new List<string>();
                    if (idx >= 0)
                    {
                        for (int i = idx; i < pathArr.Length; i++) cycle.Add(pathArr[i]);
                        cycle.Add(child);
                    }
                    var key = string.Join("->", cycle);
                    if (!cycleReported.Contains(key))
                    {
                        cycleReported.Add(key);
                        var span = byPath.TryGetValue(node, out var sf) && sf.Imports.Length > 0
                            ? sf.Imports[0].Span
                            : new SourceSpan(node, 1, 1, 0);
                        diagnostics.Add(new Diagnostic(
                            DiagnosticSeverity.Error,
                            "RES001",
                            "import cycle detected: " + string.Join(" -> ", cycle),
                            span));
                    }
                }
            }
        }
        color[node] = 2;
        stack.Pop();
    }

    private static string NormalizePath(string path)
    {
        // Use Path.GetFullPath to canonicalize; this is deterministic per cwd.
        // For cross-platform resolution we collapse separators.
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static bool IsWithinRoot(string canonicalCandidate, string canonicalRoot)
    {
        if (string.Equals(canonicalCandidate, canonicalRoot, StringComparison.Ordinal)) return true;
        string prefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
        return canonicalCandidate.StartsWith(prefix, StringComparison.Ordinal);
    }
}
