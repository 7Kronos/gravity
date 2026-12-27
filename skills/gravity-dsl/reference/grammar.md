# Gravity DSL — grammar reference

Transcribed from `Gravity.Dsl.Compiler/Lexing/{TokenKind,Lexer}.cs` and
`Gravity.Dsl.Compiler/Parsing/Parser.cs`. This is the v1 grammar.

## Lexical structure

### Trivia (skipped, never tokens)

- **Whitespace**: space, tab, `\r`, `\n`. Line/column are tracked for diagnostics.
- **Line comment**: `// ... ` to end of line.
- **Block comment**: `/* ... */`, may span lines. Unterminated → `LEX001`.
- Comments are **dropped** by the canonical serializer — they do not round-trip.

### Identifiers and reserved words

- Identifier: `[A-Za-z_][A-Za-z0-9_]*` (ASCII only; `_` allowed anywhere).
- An identifier matching a reserved word lexes as that keyword.

The **22 reserved words** (`ClassifyIdentifier`):

```
namespace  import   entity   type     enum     version  deprecates  until
identity   relations properties  lifecycle  states  transitions  on
events     commands returns  with     side_effect  cardinality  semantic
```

Plus the two boolean literals used only in annotation values: `true`, `false`.

> `migrate`, `fallback`, `rename`, `to`, `add`, `remove`, `change`, `by`, `hand`,
> `up`, `down` and the member kinds in a `migrate` step are words only where the
> grammar expects them. They stay usable as names everywhere.

> `cardinality`'s argument (`one`/`many`) and a relation's `semantic` name are
> ordinary identifiers, not keywords — they are validated by the parser, not the
> lexer.

### Literals

- **Integer**: `'-'? [0-9]+`. A version is never negative.
- **Decimal**: `'-'? [0-9]+ '.' [0-9]+` — digits required on **both** sides of the dot.
- **String**: `"..."`. Supported escapes: `\"`, `\\`, `\n`, `\t`, `\r`. Any other
  escape is `LEX002`. Strings do not span lines (newline → unterminated, `LEX001`).

### Punctuation / operators

```
{  }  (  )  [  ]   ;  ,  :  ?   ->   @  .  =
```

`->` is the only two-character token.

## Grammar (EBNF)

Notation: `?` = optional, `*` = zero+, `+` = one+, `|` = alternation,
`'x'` = literal token, UPPER = lexical class.

```ebnf
SourceFile   = Namespace? Import* TopLevelDecl* ;

Namespace    = 'namespace' DottedName ';' ;
DottedName   = IDENT ( '.' IDENT )* ;

Import       = 'import' STRING ';' ;

TopLevelDecl = Annotation* ( EntityDecl | ValueTypeDecl | EnumDecl ) ;

(* ---------- value type & enum ---------- *)
ValueTypeDecl = 'type' IDENT ( 'version' INT )? Deprecates?
                '{' Field* Migrate? '}' ;
EnumDecl      = 'enum' IDENT ( 'version' INT )? Deprecates?
                '{' Values? Migrate? '}' ;
Values        = Value ( ',' Value )* ','? ;
Value         = IDENT ( 'fallback' IDENT )? ;

Field         = IDENT ':' TypeRef Default? ';' ;
Default       = '=' Literal ;
Literal       = STRING | INT | DECIMAL | 'true' | 'false'
              | IDENT                             (* enum value *)
              | 'null' | '[' ']' | '{' '}' ;

(* ---------- entity ---------- *)
EntityDecl   = 'entity' IDENT 'version' INT ( '.' INT )? Deprecates?
               '{' EntitySection* '}' ;          (* identity section REQUIRED *)
Deprecates   = 'deprecates' 'version' INT ( 'until' STRING )? ;

EntitySection = Identity | Relations | Properties
              | Lifecycle | Events | Commands
              | Migrate ;                         (* each at most once *)

Identity     = 'identity' IDENT ':' TypeRef ';' ;

Relations    = 'relations' '{' Relation* '}' ;
Relation     = Annotation* IDENT ':' IDENT VersionSuffix? '?'?
               'cardinality' ('one'|'many')
               ( 'semantic' IDENT )? ';' ;        (* no [] on target *)

Properties   = 'properties' '{' Property* '}' ;
Property     = IDENT ':' TypeRef Default? Annotation* ';' ;

Lifecycle    = 'lifecycle' '{' ( States | Transitions )* '}' ;
States       = 'states' '{' Values? ';'? '}' ;
Transitions  = 'transitions' '{' Transition* '}' ;
Transition   = IDENT '->' IDENT 'on' IDENT ';' ;

Events       = 'events' '{' Event* '}' ;
Event        = IDENT '{' Field* '}' ';' ;          (* note trailing ';' *)

Commands     = 'commands' '{' Command* '}' ;
Command      = IDENT '(' ( Arg ( ',' Arg )* )? ')'
               'returns' IDENT VersionSuffix?
               ( 'with' 'side_effect' IDENT )? ';' ;
Arg          = IDENT ':' TypeRef Default? ;         (* no trailing ';' *)

(* ---------- migrate: from the major named in 'deprecates' to this one ---------- *)
Migrate      = 'migrate' '{' Step* '}' ;
Step         = 'rename' Kind? IDENT 'to' IDENT ByHand? ( ';' | '{' Step* '}' )
             | 'add'    Kind? IDENT ( '=' Literal | 'by' 'hand' ) ';'
             | 'remove' Kind? IDENT ( '=' Literal | 'by' 'hand' ) ';'
             | 'remove' ( 'event' | 'command' ) IDENT ';'
             | 'change' Kind? IDENT ByHand? ';'
             | 'change' 'returns' ByHand ';'      (* in a command *)
             | 'change' 'side_effect' ';'         (* in a command *)
             | ( 'event' | 'command' ) IDENT '{' Step* '}' ;
Kind         = 'relation' | 'state' | 'event' | 'command' ;   (* none: field or enum value *)
ByHand       = ( 'up' | 'down' )? 'by' 'hand' ;

(* ---------- types ---------- *)
TypeRef      = MapType | ( IDENT VersionSuffix? ) TypeMods ;
MapType      = 'Map' '<' TypeRef ',' TypeRef '>' TypeMods ;
VersionSuffix= '@' INT ;                            (* named refs only *)
TypeMods     = ( '?' ( '[' ']' )? ) | ( '[' ']' '?'? ) | (* nothing *) ;

(* ---------- annotations ---------- *)
Annotation   = '@' IDENT ( '.' IDENT )? ( '(' AnnArg ( ',' AnnArg )* ')' )? ;
AnnArg       = IDENT ':' AnnValue ;
AnnValue     = STRING | INT | DECIMAL | 'true' | 'false' | IDENT ;
```

## The `@N` version suffix — exact rules

`@N` is parsed on a `TypeRef` **before** the `?`/`[]` modifiers, with these
constraints:

- `N` must be a positive integer **immediately adjacent** to `@` (no space:
  `Money@2`, not `Money@ 2`), with **no leading zero**. Violations → `PARSE020`.
- Allowed on every **named** reference: fields, properties, arguments, relation
  targets and `returns`. **Rejected** on primitives (`PARSE020`).
- `N` is a major. `Money@2.1` is `PARSE020`.
- **Required** once the target has more than one version (`RES007`), and never
  needed before.
- Disambiguation: `@` followed by an *identifier* is an **annotation**
  (`@csharp(...)`), not a version suffix. `@` followed by a digit/other is a
  version-suffix attempt.

## Map (dictionary) types — exact rules

`Map<KeyType, ValueType>` declares a key/value map (e.g. external identities
`{ "external_tool1": "KEY1", ... }`). `Map` is a **contextual** type keyword —
it is only special when immediately followed by `<`, so a user type literally
named `Map` referenced without `<` still parses as an ordinary named reference.

- The **key type** must be a **non-optional, non-array scalar primitive**
  (`String`, `Int`, `Long`, `Decimal`, `Boolean`, `Date`, `DateTime`, `UUID`).
  A non-scalar key → `VAL031`. Keys become object property names in the JSON
  Schema target, so they must be string-serializable.
- The **value type** may be any `TypeRef`, including a named type, an array
  (`Map<String, String[]>`), or a nested map (`Map<String, Map<String, Int>>`).
- The `?`/`[]` modifiers apply to the map as a whole: `Map<String, String>?`.
- Canonical form is `Map<Key, Value>` with a single space after the comma.
- Emitter mappings: C# → `ImmutableDictionary<K, V>`; JSON Schema →
  `{ "type": "object", "additionalProperties": <value schema> }`; Postgres →
  `JSONB`.

## Things the parser enforces structurally

- An entity with no `identity` section → `PARSE004`.
- A duplicate section inside an entity → `PARSE002`.
- An unexpected token where a section keyword or `}` is expected → `PARSE003`.
- `cardinality` must be `one` or `many` → otherwise `PARSE006`.
- A `[]` on a relation target → `PARSE005`.
- An unknown or incomplete `migrate` step → `PARSE022`.
- Top level expects `entity`/`type`/`enum` → otherwise `PARSE001`.
- Duplicate annotation argument key → `PARSE008`.
- Maximum nesting depth exceeded → `PARSE010`.

See `reference/validation-rules.md` for the full diagnostic catalog and the
semantic (`VAL`) rules that run after a successful parse.
