# Gravity DSL

The language in which a domain is declared before any code is written. A term here names something a model author declares, never what a compiler or an emitter does with it.

## Language

**Command**:
A question declared on an entity, with typed arguments and one typed answer.
_Avoid_: request, operation, method

**Side effect**:
The event the answering system publishes because it accepted a command. A refusal has none, and a command whose acceptance makes the answering system publish nothing declares none.
_Avoid_: result (the answer itself), triggered event
