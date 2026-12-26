# A command's side effect is optional, and its answer is part of the entity's version

Status: accepted · Date: 2026-12-26

The grammar requires `with side_effect E` on every command and never says what it promises. The first real commands (canonical-domain ADR 0009) include one whose acceptance makes the answering system publish nothing: another system publishes the event later.

## Decided

1. **`with side_effect E` is optional.** When present, E is the event the answering system publishes because it accepted the command. A refusal publishes nothing, and a repeated acceptance need not publish it again.
2. **Commands, their arguments and the closure of the type they return belong to the entity's version and to its lock entry** (extends ADR 0001). Today only a command's removal and its arguments are compared: a side effect added, removed or changed between two versions is not reported.
3. **The C# emitter gains `emit_commands`** (default true), as `emit_events`, and emits value types as `partial`, so a plugin can own the commands and mark their answers without the core knowing any framework.

## Rejected

- Keeping the side effect mandatory and reading it as "the event that follows, whoever publishes it": it would state a fact the answering system does not own.
- Tying each outcome to an event: a larger grammar for a need no model has yet.

## Consequences

- Points 1 and 3 are built. Point 2 is not: only a command's removal and its arguments are compared today.
- The side effect in the AST becomes nullable, so an emitter that prints it must handle its absence. The AST version moves to 1.2.0, not 2.0: compiled emitters still load, and a model written before reads as it did.
- ADR 0001 forbids an unversioned reference to a type with two versions, while `returns` accepts no version today. The two must be reconciled before a result type gets a second version.
