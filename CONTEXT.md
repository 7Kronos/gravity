# Gravity DSL

The language in which a domain is declared before any code is written. A term here names something a model author declares, never what a compiler or an emitter does with it.

## Language

**Command**:
A question declared on an entity, with typed arguments and one typed answer.
_Avoid_: request, operation, method

**Major**:
A shape of a declaration that older readers cannot take for the previous one. Majors of one declaration coexist, and a reference names the one it means.
_Avoid_: revision, breaking version

**Minor**:
An accepted change inside a major that every reader of that major survives. Only entities have one.

**Fallback**:
The existing enum value or lifecycle state handed to a reader that does not know a newer one.
_Avoid_: default (the value of a field a message does not carry)

**Contract**:
An entity at one major, with everything its shape reaches. What is accepted, shipped and frozen.
_Avoid_: schema, snapshot

**Lock**:
The file that records the accepted contracts of a model.

**Retired**:
Said of a major that shipped and has left the source for good. Its number stays in the lock and is never given to another shape.
_Avoid_: deleted, deprecated (still in the source, on its way out)

**Side effect**:
The event the answering system publishes because it accepted a command. A refusal has none, and a command whose acceptance makes the answering system publish nothing declares none.
_Avoid_: result (the answer itself), triggered event
