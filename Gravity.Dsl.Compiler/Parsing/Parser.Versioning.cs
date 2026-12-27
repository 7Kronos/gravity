using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using Gravity.Dsl.Ast;
using Gravity.Dsl.Compiler.Lexing;

namespace Gravity.Dsl.Compiler.Parsing;

/// <summary>
/// Versioning productions (ADR 0001): <c>major.minor</c>, the optional <c>until</c>, field
/// defaults, enum and state fallbacks, and <c>migrate</c> blocks. The words
/// <c>fallback</c>, <c>migrate</c>, <c>rename</c>, <c>add</c>, <c>remove</c>,
/// <c>change</c>, <c>by hand</c> and <c>null</c> are contextual: they stay usable as names.
/// </summary>
public static partial class Parser
{
    private static readonly ImmutableSortedDictionary<string, string> EmptyFallbacks =
        ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// Parses a lock file: <c>contract</c> entries around the same declaration grammar,
    /// with fully-qualified names and <c>since</c> marks. The caller has already checked the
    /// format number, which decides whether this parser may read the rest.
    /// </summary>
    internal static LockFileSyntax ParseLock(string path, string source)
    {
        var lex = Lexer.Tokenize(source, path);
        var diagnostics = new List<Diagnostic>(lex.Diagnostics);
        var state = new ParserState(lex.Tokens, path, diagnostics) { IsLock = true };
        var entries = ImmutableArray.CreateBuilder<LockEntrySyntax>();
        var retired = ImmutableArray.CreateBuilder<LockRetiredSyntax>();
        try
        {
            state.ExpectWord("lock");
            state.ExpectWord("format");
            state.Expect(TokenKind.IntegerLiteral);
            state.Expect(TokenKind.Semicolon);
            while (state.TakeWord("retired"))
            {
                var name = state.ExpectName();
                state.Expect(TokenKind.Version);
                var (major, minor) = ParseVersion(state);
                string? digest = state.Peek().Kind == TokenKind.StringLiteral ? state.Consume().Lexeme : null;
                state.Expect(TokenKind.Semicolon);
                retired.Add(new LockRetiredSyntax(name.Lexeme, major, minor, digest, name.Span));
            }
            while (state.Peek().Kind != TokenKind.EndOfFile)
            {
                entries.Add(ParseLockEntry(state));
            }
        }
        catch (ParseException ex)
        {
            diagnostics.Add(ex.Diagnostic);
        }
        return new LockFileSyntax(retired.ToImmutable(), entries.ToImmutable(), diagnostics);
    }

    private static LockEntrySyntax ParseLockEntry(ParserState s)
    {
        var start = s.ExpectWord("contract");
        string name = s.ExpectName().Lexeme;
        var (major, minor) = ParseVersion(s);
        s.ContractMajor = major;
        bool shipped = s.TakeWord("shipped");
        string? digest = null;
        if (shipped) digest = s.Expect(TokenKind.StringLiteral).Lexeme;
        else s.ExpectWord("unshipped");
        s.Expect(TokenKind.LBrace);
        s.Since.Clear();
        var accepted = ParseLockDeclarations(s);
        var since = s.Since.ToImmutableDictionary();

        (int Major, int Minor)? baseVersion = null;
        var baseDecls = ImmutableArray<TopLevelDecl>.Empty;
        var without = ImmutableArray.CreateBuilder<(string Name, int Version)>();
        s.Since.Clear();
        if (!shipped && s.TakeWord("shipped"))
        {
            baseVersion = ParseVersion(s);
            digest = s.Expect(TokenKind.StringLiteral).Lexeme;
            s.Expect(TokenKind.LBrace);
            baseDecls = ParseLockDeclarations(s);
            while (s.TakeWord("without"))
            {
                string removed = s.ExpectName().Lexeme;
                s.Expect(TokenKind.Version);
                without.Add((removed, ParseMajor(s, "declarations")));
                s.Expect(TokenKind.Semicolon);
            }
            s.Expect(TokenKind.RBrace);
        }
        var baseSince = s.Since.ToImmutableDictionary();
        s.Expect(TokenKind.RBrace);
        return new LockEntrySyntax(name, major, minor, shipped, digest, accepted, since,
            baseVersion, baseDecls, baseSince, without.ToImmutable(), start.Span);
    }

    private static ImmutableArray<TopLevelDecl> ParseLockDeclarations(ParserState s)
    {
        var b = ImmutableArray.CreateBuilder<TopLevelDecl>();
        while (true)
        {
            switch (s.Peek().Kind)
            {
                case TokenKind.Entity:
                    b.Add(ParseEntity(s, ImmutableArray<AnnotationDecl>.Empty));
                    break;
                case TokenKind.Type:
                    b.Add(ParseValueType(s, ImmutableArray<AnnotationDecl>.Empty));
                    break;
                case TokenKind.Enum:
                    b.Add(ParseEnum(s, ImmutableArray<AnnotationDecl>.Empty));
                    break;
                default:
                    return b.ToImmutable();
            }
        }
    }

    /// <summary><c>2</c> or <c>2.1</c>. The literal is split as text: <c>1.10</c> is minor ten.</summary>
    private static (int Major, int Minor) ParseVersion(ParserState s)
    {
        var tok = s.Peek();
        if (tok.Kind == TokenKind.IntegerLiteral) return (ParseMajor(s, string.Empty), 0);
        if (tok.Kind != TokenKind.DecimalLiteral)
        {
            throw s.ErrorHere("PARSE000",
                "expected a version ('2' or '2.1') but got '" + tok.Lexeme + "' (" + tok.Kind + ")");
        }
        s.Consume();
        int dot = tok.Lexeme.IndexOf('.', StringComparison.Ordinal);
        string minorText = tok.Lexeme.Substring(dot + 1);
        if (!TryPositive(tok.Lexeme.Substring(0, dot), out int major)
            || !int.TryParse(minorText, NumberStyles.None, CultureInfo.InvariantCulture, out int minor)
            || (minorText.Length > 1 && minorText[0] == '0'))
        {
            s.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                RuleIds.Parse020,
                "version '" + tok.Lexeme + "' must be major.minor: a major from 1, a minor from 0, no leading zero",
                tok.Span));
            return (1, 0);
        }
        return (major, minor);
    }

    /// <summary>
    /// A bare major. An out-of-range literal emits PARSE020 and recovers with 1 so a single
    /// bad number does not cascade.
    /// </summary>
    private static int ParseMajor(ParserState s, string kind)
    {
        if (s.Peek().Kind == TokenKind.DecimalLiteral)
        {
            var dec = s.Consume();
            s.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                RuleIds.Parse020,
                kind + " version by major only; write '" + dec.Lexeme.Split('.')[0] + "', not '" + dec.Lexeme + "'",
                dec.Span));
            return 1;
        }
        var tok = s.Expect(TokenKind.IntegerLiteral);
        if (!TryPositive(tok.Lexeme, out var n))
        {
            s.Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                RuleIds.Parse020,
                "version number must be a positive integer in 1..2147483647 range",
                tok.Span));
            return 1;
        }
        return n;
    }

    private static bool TryPositive(string text, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;

    private static DeprecatesClause? ParseDeprecates(ParserState s)
    {
        if (s.Peek().Kind != TokenKind.Deprecates) return null;
        var depTok = s.Consume();
        s.Expect(TokenKind.Version);
        int version = ParseMajor(s, "'deprecates' clauses");
        string? until = null;
        if (s.Peek().Kind == TokenKind.Until)
        {
            s.Consume();
            until = s.Expect(TokenKind.StringLiteral).Lexeme;
        }
        return new DeprecatesClause(version, until, depTok.Span);
    }

    /// <summary>Comma-separated enum variants or lifecycle states, each with an optional <c>fallback Existing</c>.</summary>
    private static (ImmutableArray<string> Values, ImmutableSortedDictionary<string, string> Fallbacks) ParseValues(
        ParserState s, string owner, int ownerVersion)
    {
        var values = ImmutableArray.CreateBuilder<string>();
        var fallbacks = EmptyFallbacks.ToBuilder();
        while (s.Peek().Kind == TokenKind.Identifier && !s.AtMigrate())
        {
            var value = s.Consume();
            values.Add(value.Lexeme);
            if (s.TakeWord("fallback"))
            {
                fallbacks[value.Lexeme] = s.Expect(TokenKind.Identifier).Lexeme;
            }
            s.ReadSince(owner, ownerVersion, value.Lexeme);
            if (s.Peek().Kind != TokenKind.Comma) break;
            s.Consume();
        }
        return (values.ToImmutable(), fallbacks.ToImmutable());
    }

    private static LiteralValue? ParseDefault(ParserState s)
    {
        if (s.Peek().Kind != TokenKind.Equals) return null;
        s.Consume();
        return ParseLiteral(s);
    }

    private static LiteralValue ParseLiteral(ParserState s)
    {
        switch (s.Peek().Kind)
        {
            case TokenKind.LBracket:
                s.Consume();
                s.Expect(TokenKind.RBracket);
                return new EmptyListLiteral();
            case TokenKind.LBrace:
                s.Consume();
                s.Expect(TokenKind.RBrace);
                return new EmptyMapLiteral();
            case TokenKind.Identifier when s.Peek().Lexeme == "null":
                s.Consume();
                return new NullLiteral();
            default:
                return new ScalarLiteral(ParseAnnotationValue(s));
        }
    }

    // ------- migrate -------

    private static MigrateBlock ParseMigrate(ParserState s, MigrateBlock? existing, string owner)
    {
        if (existing is not null)
        {
            throw s.ErrorHere("PARSE002", "duplicate 'migrate' block in '" + owner + "'");
        }
        var tok = s.Consume();
        return new MigrateBlock(ParseSteps(s), tok.Span);
    }

    private static ImmutableArray<MigrateStep> ParseSteps(ParserState s)
    {
        s.EnterDepth();
        try
        {
            s.Expect(TokenKind.LBrace);
            var steps = ImmutableArray.CreateBuilder<MigrateStep>();
            while (s.Peek().Kind != TokenKind.RBrace)
            {
                steps.Add(ParseStep(s));
            }
            s.Consume();
            return steps.ToImmutable();
        }
        finally
        {
            s.ExitDepth();
        }
    }

    private static MigrateStep ParseStep(ParserState s)
    {
        var verb = s.Peek();
        switch (verb.Lexeme)
        {
            case "rename":
            {
                s.Consume();
                var target = ParseTarget(s, isRename: true);
                string from = s.Expect(TokenKind.Identifier).Lexeme;
                s.ExpectWord("to");
                string to = s.Expect(TokenKind.Identifier).Lexeme;
                var steps = ImmutableArray<MigrateStep>.Empty;
                var hand = HandWritten.None;
                if (target is MigrateTarget.Event or MigrateTarget.Command && s.Peek().Kind == TokenKind.LBrace)
                {
                    steps = ParseSteps(s);
                    s.TakeSemicolon();
                }
                else
                {
                    hand = ParseByHand(s);
                    s.Expect(TokenKind.Semicolon);
                }
                return new RenameStep(target, from, to, hand, steps, verb.Span);
            }
            case "add":
            case "remove":
            {
                s.Consume();
                var target = ParseTarget(s, isRename: false);
                string name = s.Expect(TokenKind.Identifier).Lexeme;
                LiteralValue? value = ParseDefault(s);
                bool whole = verb.Lexeme == "remove" && target is MigrateTarget.Event or MigrateTarget.Command;
                if (value is null && !whole)
                {
                    if (s.Peek().Lexeme != "by")
                    {
                        throw s.ErrorHere(RuleIds.Parse022,
                            "'" + verb.Lexeme + " " + name + "' must state a value ('= ...') or 'by hand'");
                    }
                    ExpectByHand(s);
                }
                s.Expect(TokenKind.Semicolon);
                return verb.Lexeme == "add"
                    ? new AddStep(target, name, value, verb.Span)
                    : new RemoveStep(target, name, value, verb.Span);
            }
            case "change":
            {
                s.Consume();
                var special = s.Peek();
                if (special.Kind is TokenKind.Returns or TokenKind.SideEffect)
                {
                    s.Consume();
                    var what = special.Kind == TokenKind.Returns ? MigrateTarget.Returns : MigrateTarget.SideEffect;
                    var by = ParseByHand(s);
                    s.Expect(TokenKind.Semicolon);
                    return new ChangeStep(what, special.Lexeme, by, verb.Span);
                }
                var target = ParseTarget(s, isRename: false);
                string name = s.Expect(TokenKind.Identifier).Lexeme;
                var hand = ParseByHand(s);
                s.Expect(TokenKind.Semicolon);
                return new ChangeStep(target, name, hand, verb.Span);
            }
            case "event":
            case "command":
            {
                s.Consume();
                string name = s.Expect(TokenKind.Identifier).Lexeme;
                var steps = ParseSteps(s);
                s.TakeSemicolon();
                return new WithinStep(
                    verb.Lexeme == "event" ? MigrateTarget.Event : MigrateTarget.Command, name, steps, verb.Span);
            }
            default:
                throw s.ErrorHere(RuleIds.Parse022,
                    "expected a migration step ('rename', 'add', 'remove', 'change', 'event Name { }' or 'command Name { }'), got '"
                        + verb.Lexeme + "'");
        }
    }

    /// <summary>
    /// Reads an optional <c>relation</c>, <c>state</c>, <c>event</c> or <c>command</c>
    /// before the name. These words are also legal member names, so the word is a kind only
    /// when another name follows it: <c>rename event to kind;</c> renames a field.
    /// </summary>
    private static MigrateTarget ParseTarget(ParserState s, bool isRename)
    {
        MigrateTarget? kind = s.Peek().Lexeme switch
        {
            "relation" => MigrateTarget.Relation,
            "state" => MigrateTarget.State,
            "event" => MigrateTarget.Event,
            "command" => MigrateTarget.Command,
            _ => null
        };
        if (kind is null || s.PeekAt(1).Kind != TokenKind.Identifier) return MigrateTarget.Member;
        string second = s.PeekAt(1).Lexeme;
        string third = s.PeekAt(2).Lexeme;
        bool secondIsSyntax = isRename
            ? second == "to" && !(third == "to" && s.PeekAt(3).Kind == TokenKind.Identifier && s.PeekAt(3).Lexeme != "by")
            : (second == "by" && third == "hand") || (second is "up" or "down" && third == "by");
        if (secondIsSyntax) return MigrateTarget.Member;
        s.Consume();
        return kind.Value;
    }

    /// <summary><c>by hand</c> (both), <c>up by hand</c>, <c>down by hand</c>, or nothing.</summary>
    private static HandWritten ParseByHand(ParserState s)
    {
        if (s.Peek().Lexeme == "by")
        {
            ExpectByHand(s);
            return HandWritten.Both;
        }
        var hand = HandWritten.None;
        while (s.Peek().Kind == TokenKind.Identifier && s.Peek().Lexeme is "up" or "down")
        {
            hand |= s.Consume().Lexeme == "up" ? HandWritten.Up : HandWritten.Down;
            ExpectByHand(s);
        }
        return hand;
    }

    private static void ExpectByHand(ParserState s)
    {
        s.ExpectWord("by");
        s.ExpectWord("hand");
    }

    private sealed partial class ParserState
    {
        /// <summary>True while reading a lock file: names are fully qualified and values may carry <c>since</c>.</summary>
        public bool IsLock { get; init; }

        /// <summary>Major of the lock entry being read.</summary>
        public int ContractMajor { get; set; }

        /// <summary>(declaration, major, value) to the minor written after <c>since</c>. The empty value is the declaration itself.</summary>
        public Dictionary<(string Name, int Version, string Value), int> Since { get; } = new();

        /// <summary>A declared or referenced name: an identifier, or in a lock file a dotted one.</summary>
        public Token ExpectName()
        {
            var first = Expect(TokenKind.Identifier);
            if (!IsLock) return first;
            string name = first.Lexeme;
            while (Peek().Kind == TokenKind.Dot)
            {
                Consume();
                name = name + "." + Expect(TokenKind.Identifier).Lexeme;
            }
            return first with { Lexeme = name };
        }

        public void ReadSince(string name, int version, string value)
        {
            if (!IsLock || !TakeWord("since")) return;
            var at = Peek();
            var (major, minor) = ParseVersion(this);
            if (major != ContractMajor)
            {
                throw new ParseException(new Diagnostic(DiagnosticSeverity.Error, "PARSE000",
                    "'since " + at.Lexeme + "' is outside the major of its contract", at.Span));
            }
            Since[(name, version, value)] = minor;
        }

        public bool AtMigrate() =>
            Peek().Kind == TokenKind.Identifier && Peek().Lexeme == "migrate" && PeekAt(1).Kind == TokenKind.LBrace;

        public bool TakeWord(string word)
        {
            if (Peek().Kind != TokenKind.Identifier || Peek().Lexeme != word) return false;
            Consume();
            return true;
        }

        public Token ExpectWord(string word)
        {
            var tok = Peek();
            if (!TakeWord(word)) throw ErrorHere("PARSE000", "expected '" + word + "' but got '" + tok.Lexeme + "'");
            return tok;
        }

        public void TakeSemicolon()
        {
            if (Peek().Kind == TokenKind.Semicolon) Consume();
        }
    }
}

/// <summary>Lock file as parsed, before its entries are checked for consistency.</summary>
internal sealed record LockFileSyntax(
    ImmutableArray<LockRetiredSyntax> Retired,
    ImmutableArray<LockEntrySyntax> Entries,
    IReadOnlyList<Diagnostic> Diagnostics);

/// <summary>One <c>retired</c> line as parsed.</summary>
internal sealed record LockRetiredSyntax(string Name, int Major, int Minor, string? Digest, SourceSpan Span);

/// <summary>One <c>contract</c> block as parsed.</summary>
internal sealed record LockEntrySyntax(
    string Name,
    int Major,
    int Minor,
    bool Shipped,
    string? Digest,
    ImmutableArray<TopLevelDecl> Declarations,
    ImmutableDictionary<(string Name, int Version, string Value), int> Since,
    (int Major, int Minor)? BaseVersion,
    ImmutableArray<TopLevelDecl> BaseDeclarations,
    ImmutableDictionary<(string Name, int Version, string Value), int> BaseSince,
    ImmutableArray<(string Name, int Version)> Without,
    SourceSpan Span);
