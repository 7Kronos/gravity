using System.Collections.Generic;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Compiler.Resolution;

/// <summary>
/// The declaration and major each reference is bound to. Keyed by AST node identity: ask
/// with the node taken from the model, not with a copy of it.
/// </summary>
public sealed class ModelBindings
{
    private readonly IReadOnlyDictionary<object, DeclKey> _targets;

    internal ModelBindings(IReadOnlyDictionary<object, DeclKey> targets) => _targets = targets;

    /// <summary>No binding at all; the value on a model built by hand.</summary>
    public static ModelBindings Empty { get; } = new(new Dictionary<object, DeclKey>());

    /// <summary>The declaration <paramref name="type"/> names, or <c>null</c> when unknown.</summary>
    public DeclKey? TargetOf(NamedTypeRef type) => Find(type);

    /// <summary>The entity major <paramref name="relation"/> points at, or <c>null</c> when unknown.</summary>
    public DeclKey? TargetOf(RelationDecl relation) => Find(relation);

    /// <summary>The declaration <paramref name="command"/> returns, or <c>null</c> when unknown.</summary>
    public DeclKey? AnswerOf(CommandDecl command) => Find(command);

    private DeclKey? Find(object node) => _targets.TryGetValue(node, out var key) ? key : null;
}
