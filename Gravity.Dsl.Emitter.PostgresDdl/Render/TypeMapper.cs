using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Resolution;
using Gravity.Dsl.Compiler.Versioning;

namespace Gravity.Dsl.Emitter.PostgresDdl.Render;

/// <summary>
/// FR-430..FR-435 — closed-form DSL → PostgreSQL column-type mapping. Pure
/// deterministic helpers; no clock, no I/O.
/// </summary>
internal static class TypeMapper
{
    /// <summary>FR-430 — primitive → PG column type.</summary>
    public static string MapPrimitive(PrimitiveKind kind) => kind switch
    {
        PrimitiveKind.String   => "TEXT",
        PrimitiveKind.Int      => "INTEGER",
        PrimitiveKind.Long     => "BIGINT",
        PrimitiveKind.Decimal  => "NUMERIC",
        PrimitiveKind.Boolean  => "BOOLEAN",
        PrimitiveKind.Date     => "DATE",
        PrimitiveKind.DateTime => "TIMESTAMPTZ",
        PrimitiveKind.Uuid     => "UUID",
        _ => throw new NotSupportedException("PrimitiveKind " + kind + " is not mapped to a PostgreSQL type."),
    };

    /// <summary>
    /// FR-430..FR-432, FR-435 — full DSL type → PG column type string. Returns
    /// the column type only (no <c>NOT NULL</c> / <c>DEFAULT</c> suffix — those
    /// belong to the caller's column-rendering layer per FR-431).
    /// </summary>
    public static string MapType(
        TypeRef typeRef,
        PostgresDdlEmitterConfig cfg,
        IReadOnlySet<string> multiVersionFqns,
        IReadOnlyDictionary<string, SourceFile> declToFile,
        ModelBindings bindings)
    {
        switch (typeRef)
        {
            case PrimitiveTypeRef p:
            {
                string baseType = MapPrimitive(p.Kind);
                return p.IsArray ? baseType + "[]" : baseType;
            }
            case NamedTypeRef n:
            {
                string typeName = ResolveNamedTypeName(n, cfg, multiVersionFqns, declToFile, bindings);
                return n.IsArray ? typeName + "[]" : typeName;
            }
            case MapTypeRef m:
                // A map is stored as a single JSONB value: a JSON object whose
                // members are the key/value pairs. The '[]' modifier produces a
                // real PostgreSQL array of JSONB (JSONB[]), mirroring the
                // primitive/named branches above so Map<K,V> and Map<K,V>[] stay
                // distinguishable across emitters. Uppercased to match the
                // primitive spellings (TEXT, UUID, ...) this emitter produces.
                return m.IsArray ? "JSONB[]" : "JSONB";
            default:
                throw new NotSupportedException("Unknown TypeRef shape " + typeRef.GetType().Name);
        }
    }

    /// <summary>
    /// Resolve the schema-qualified PG type name a <see cref="NamedTypeRef"/>
    /// refers to. Multi-version coexistence appends <c>_v&lt;N&gt;</c> to the
    /// type name when the referent FQN has more than one version in scope
    /// (FR-435).
    /// </summary>
    private static string ResolveNamedTypeName(
        NamedTypeRef n,
        PostgresDdlEmitterConfig cfg,
        IReadOnlySet<string> multiVersionFqns,
        IReadOnlyDictionary<string, SourceFile> declToFile,
        ModelBindings bindings)
    {
        string snake = Identifier.ToSnakeCase(n.Name);
        if (Pinned(bindings.TargetOf(n), n.Name, multiVersionFqns) is { } pinned)
        {
            return cfg.Schema + "." + snake + VersionSuffix(pinned, multiVersionFqns);
        }
        // Try to resolve the FQN by scanning declToFile. The same simple-name
        // may be present in multiple namespaces; we walk the keys looking for
        // a match. This is O(N) per reference but N is small (declaration
        // count). A tighter resolver would index by simple name; for v1 the
        // explicit walk is fine.
        string? fqn = null;
        foreach (var kvp in declToFile)
        {
            string key = kvp.Key;
            int lastDot = key.LastIndexOf('.');
            string simple = lastDot < 0 ? key : key.Substring(lastDot + 1);
            if (string.Equals(simple, n.Name, StringComparison.Ordinal))
            {
                fqn = key;
                break;
            }
        }
        if (fqn is not null && multiVersionFqns.Contains(fqn) && n.Version.HasValue)
        {
            return cfg.Schema + "." + snake + "_v" + n.Version.Value.ToString(CultureInfo.InvariantCulture);
        }
        return cfg.Schema + "." + snake;
    }

    /// <summary>
    /// What a reference is bound to, once a declaration of that name has several versions. A
    /// model without any keeps the name lookup it always had.
    /// </summary>
    private static DeclKey? Pinned(DeclKey? bound, string name, IReadOnlySet<string> multiVersionFqns) =>
        bound is not null && multiVersionFqns.Any(f => f == name || f.EndsWith("." + name, StringComparison.Ordinal))
            ? bound : null;

    private static string VersionSuffix(DeclKey key, IReadOnlySet<string> multiVersionFqns) =>
        multiVersionFqns.Contains(key.Fqn) ? "_v" + key.Version.ToString(CultureInfo.InvariantCulture) : string.Empty;

    /// <summary>
    /// Result of mapping a <see cref="RelationDecl"/> to a PG column.
    /// </summary>
    public sealed record RelationColumn(string ColumnName, string ColumnType, bool IsArrayMany);

    /// <summary>
    /// FR-433 / FR-434 — relation → column name + type + cardinality flag. The
    /// <paramref name="elementType"/> is the TARGET entity's identity column type
    /// (a relation is an FK to that identity, so the FK column type MUST equal the
    /// referenced PK type — resolve it via <see cref="ResolveFkElementType"/>).
    /// Cardinality-one returns <c>(rel_name + "_id", elementType, false)</c>;
    /// cardinality-many returns <c>(rel_name + "_ids", elementType + "[]", true)</c>.
    /// </summary>
    public static RelationColumn MapRelation(RelationDecl relation, string elementType)
    {
        string baseName = Identifier.ToSnakeCase(relation.Name);
        if (relation.Cardinality == Cardinality.Many)
        {
            return new RelationColumn(baseName + "_ids", elementType + "[]", IsArrayMany: true);
        }
        return new RelationColumn(baseName + "_id", elementType, IsArrayMany: false);
    }

    /// <summary>
    /// FR-433 / FR-434 — resolve the PostgreSQL element type of a relation's
    /// foreign-key column: the TARGET entity's identity column type, mapped
    /// through the SAME <see cref="MapType"/> the target uses for its PK column
    /// (UUID→UUID, String→TEXT, Int→INTEGER, …). A <c>uuid</c> FK column over a
    /// <c>text</c> PK produces invalid DDL, so the FK type must follow the
    /// referent identity. Mirrors <see cref="ResolveFkTargetTable"/>'s FQN
    /// resolution so the column type and the REFERENCES target stay in lock-step.
    /// Falls back to <c>UUID</c> when the target entity cannot be resolved so
    /// emission never crashes.
    /// </summary>
    public static string ResolveFkElementType(
        RelationDecl relation,
        DeclKey referrerKey,
        IReadOnlyDictionary<string, SourceFile> declToFile,
        IReadOnlySet<string> multiVersionFqns,
        PostgresDdlEmitterConfig cfg,
        ResolvedModel model)
    {
        if (Pinned(model.Bindings.TargetOf(relation), relation.TargetEntity, multiVersionFqns) is { } pinned
            && model.Declarations[pinned] is EntityDecl pinnedEntity)
        {
            return MapType(pinnedEntity.Identity.Type, cfg, multiVersionFqns, declToFile, model.Bindings);
        }
        string? fqn = ResolveTargetFqn(relation.TargetEntity, referrerKey.Fqn, declToFile);
        if (fqn is not null)
        {
            // Single version: the only match.
            foreach (var kv in model.Declarations)
            {
                if (kv.Value is EntityDecl target
                    && string.Equals(kv.Key.Fqn, fqn, StringComparison.Ordinal))
                {
                    return MapType(target.Identity.Type, cfg, multiVersionFqns, declToFile, model.Bindings);
                }
            }
        }
        return "UUID";
    }

    /// <summary>Returns true when <paramref name="typeRef"/> carries the DSL <c>?</c> optional modifier.</summary>
    public static bool IsOptional(TypeRef typeRef) => typeRef switch
    {
        PrimitiveTypeRef p => p.IsOptional,
        NamedTypeRef n     => n.IsOptional,
        MapTypeRef m       => m.IsOptional,
        _ => false,
    };

    /// <summary>
    /// Resolve a foreign-key target table name for a cardinality-one relation.
    /// When the target FQN is multi-version (FR-425), the FK targets the table of
    /// the major the relation pins. Single-version FQNs keep the unqualified
    /// table name.
    /// </summary>
    public static string ResolveFkTargetTable(
        RelationDecl relation,
        IReadOnlySet<string> multiVersionFqns,
        ResolvedModel model)
    {
        string baseSnake = Identifier.ToSnakeCase(relation.TargetEntity);
        return Pinned(model.Bindings.TargetOf(relation), relation.TargetEntity, multiVersionFqns) is { } pinned
            ? baseSnake + VersionSuffix(pinned, multiVersionFqns)
            : baseSnake;
    }

    /// <summary>
    /// Best-effort simple-name → FQN resolution. Prefers a target in the same
    /// namespace as the referrer; otherwise returns the lexicographically-first
    /// FQN with the matching simple name. The DSL grammar's import / resolver
    /// stage upstream already gates references — this helper is exclusively for
    /// the emitter's table-naming layer, which receives <see cref="RelationDecl"/>
    /// targets as bare identifiers.
    /// </summary>
    private static string? ResolveTargetFqn(
        string simpleName,
        string referrerFqn,
        IReadOnlyDictionary<string, SourceFile> declToFile)
    {
        string? referrerNs = null;
        int dot = referrerFqn.LastIndexOf('.');
        if (dot > 0) referrerNs = referrerFqn.Substring(0, dot);

        string? sameNsMatch = null;
        string? anyMatch = null;
        foreach (var kvp in declToFile)
        {
            string key = kvp.Key;
            int lastDot = key.LastIndexOf('.');
            string simple = lastDot < 0 ? key : key.Substring(lastDot + 1);
            if (!string.Equals(simple, simpleName, StringComparison.Ordinal)) continue;
            string ns = lastDot < 0 ? string.Empty : key.Substring(0, lastDot);
            if (referrerNs != null && string.Equals(ns, referrerNs, StringComparison.Ordinal))
            {
                sameNsMatch = key;
                break;
            }
            if (anyMatch == null || string.CompareOrdinal(key, anyMatch) < 0)
            {
                anyMatch = key;
            }
        }
        return sameNsMatch ?? anyMatch;
    }
}
