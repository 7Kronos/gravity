using System.Collections.Immutable;
using Gravity.Dsl.Ast;

namespace Gravity.Dsl.Compiler.Versioning;

/// <summary>How one direction of a <see cref="MemberMigration"/> obtains its value.</summary>
public enum ConversionKind
{
    /// <summary>The value is carried over as it is.</summary>
    Same,

    /// <summary>
    /// Derived from the two types: a lossless widening, or the migration of the referenced
    /// type (<c>Money@1</c> to <c>Money@2</c>), applied through arrays, maps and optionals.
    /// </summary>
    Convert,

    /// <summary>The literal in <see cref="Conversion.Value"/>.</summary>
    Value,

    /// <summary>Nothing to produce on this side: the member does not exist there.</summary>
    Dropped,

    /// <summary>Declared <c>by hand</c>: the target must supply code.</summary>
    HandWritten
}

/// <summary>One direction of a migration. <see cref="Value"/> is set for <see cref="ConversionKind.Value"/> only.</summary>
public sealed record Conversion(ConversionKind Kind, LiteralValue? Value = null);

/// <summary>
/// One field, relation, enum value or lifecycle state across two adjacent majors.
/// <see cref="From"/> is its name in the older one, <c>null</c> when added;
/// <see cref="To"/> its name in the newer one, <c>null</c> when removed.
/// </summary>
public sealed record MemberMigration(string? From, string? To, Conversion Up, Conversion Down);

/// <summary>
/// One event or command across two adjacent majors, with its payload or arguments.
/// <see cref="Answer"/> is the conversion of what the command returns, <c>null</c> for an event
/// and for a command that exists on one side only.
/// </summary>
public sealed record GroupMigration(
    string? From, string? To, ImmutableArray<MemberMigration> Members, MemberMigration? Answer = null);

/// <summary>
/// The complete conversion between two adjacent majors of one declaration, both ways:
/// every member appears, declared or derived. For an entity, <see cref="Members"/> is the
/// identity and the properties; for an enum, its values.
/// </summary>
public sealed record DeclMigration(
    DeclKey From,
    DeclKey To,
    ImmutableArray<MemberMigration> Members)
{
    /// <summary>Relations of an entity.</summary>
    public ImmutableArray<MemberMigration> Relations { get; init; } = ImmutableArray<MemberMigration>.Empty;

    /// <summary>Lifecycle states of an entity.</summary>
    public ImmutableArray<MemberMigration> States { get; init; } = ImmutableArray<MemberMigration>.Empty;

    /// <summary>Events of an entity.</summary>
    public ImmutableArray<GroupMigration> Events { get; init; } = ImmutableArray<GroupMigration>.Empty;

    /// <summary>Commands of an entity.</summary>
    public ImmutableArray<GroupMigration> Commands { get; init; } = ImmutableArray<GroupMigration>.Empty;
}
