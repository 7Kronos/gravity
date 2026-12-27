using System;
using System.Collections.Immutable;

namespace Gravity.Dsl.Ast;

/// <summary>
/// A <c>migrate { ... }</c> block: what a new major declares about its difference from
/// the major it deprecates, in both directions (ADR 0001). Only what the compiler cannot
/// derive is written; the complete plan is on <c>ResolvedModel.Migrations</c>.
/// </summary>
public sealed record MigrateBlock(ImmutableArray<MigrateStep> Steps, SourceSpan Span);

/// <summary>What a <see cref="MigrateStep"/> names.</summary>
public enum MigrateTarget
{
    /// <summary>A field: entity identity or property, value-type field, payload field, argument; or an enum variant.</summary>
    Member,

    /// <summary>A relation of the entity.</summary>
    Relation,

    /// <summary>A lifecycle state of the entity.</summary>
    State,

    /// <summary>An event of the entity.</summary>
    Event,

    /// <summary>A command of the entity.</summary>
    Command,

    /// <summary>The answer of a command (<c>change returns</c>).</summary>
    Returns,

    /// <summary>The side effect of a command (<c>change side_effect</c>).</summary>
    SideEffect
}

/// <summary>Directions a step leaves to hand-written code.</summary>
[Flags]
public enum HandWritten
{
    /// <summary>Neither: the compiler derives the conversion or the step declares its value.</summary>
    None = 0,

    /// <summary>From the previous major to this one.</summary>
    Up = 1,

    /// <summary>From this major to the previous one.</summary>
    Down = 2,

    /// <summary>Both directions.</summary>
    Both = Up | Down
}

/// <summary>Base for one step of a <see cref="MigrateBlock"/>.</summary>
public abstract record MigrateStep(MigrateTarget Target, SourceSpan Span);

/// <summary>
/// <c>rename From to To;</c>. For an event or a command, <see cref="Steps"/> holds the
/// steps on its payload or arguments.
/// </summary>
public sealed record RenameStep(
    MigrateTarget Target,
    string From,
    string To,
    HandWritten ByHand,
    ImmutableArray<MigrateStep> Steps,
    SourceSpan Span)
    : MigrateStep(Target, Span);

/// <summary><c>add Name = value;</c>, or <c>add Name by hand;</c> when <see cref="Value"/> is <c>null</c>.</summary>
public sealed record AddStep(MigrateTarget Target, string Name, LiteralValue? Value, SourceSpan Span)
    : MigrateStep(Target, Span);

/// <summary>
/// <c>remove Name = value;</c>: the value that stands in where the member no longer
/// exists. <see cref="Value"/> is <c>null</c> for <c>by hand</c>, and for a removed event
/// or command, which has none.
/// </summary>
public sealed record RemoveStep(MigrateTarget Target, string Name, LiteralValue? Value, SourceSpan Span)
    : MigrateStep(Target, Span);

/// <summary><c>change Name by hand;</c>: same name, another type. A direction not in <see cref="ByHand"/> is derived.</summary>
public sealed record ChangeStep(MigrateTarget Target, string Name, HandWritten ByHand, SourceSpan Span)
    : MigrateStep(Target, Span);

/// <summary><c>event Name { ... }</c> or <c>command Name { ... }</c>: steps on the payload or arguments of one that kept its name.</summary>
public sealed record WithinStep(MigrateTarget Target, string Name, ImmutableArray<MigrateStep> Steps, SourceSpan Span)
    : MigrateStep(Target, Span);
