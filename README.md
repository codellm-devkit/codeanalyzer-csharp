# codeanalyzer-csharp (`cansharp`)

A Roslyn-based static analyzer for C# that emits the canonical CLDK analysis schema v2
(`analysis.json` + a Neo4j projection). Distributed on PyPI as `cansharp`; consumed by the
`csharp` model package in `python-sdk`.

## Build & test

```sh
dotnet build src/Cansharp -c Release
dotnet test  test/Cansharp.Tests
```

## Analysis levels

The analyzer grows the one canonical tree level by level; each level is additive over the last
(`-a N` implies `-a N-1`) and `max_level` in the payload declares what was populated.

| Level | Flag | Grows | Adds |
|---|---|---|---|
| **L1** symbol table | `-a 1` (default) | the tree to callable depth + `call` nodes (`callee` null) | — |
| **L2** call graph | `-a 2` | backfills `callee` (`null → id`) | `call_graph` edges + `external_symbols` |

L2 resolves each call site against the Roslyn semantic model: an in-project callee resolves to its
`can://…` callable id, a BCL/package callee to a language-neutral `can://…/@external/…` leaf node
(recorded under `application.external_symbols`). A `call_graph` edge is
`{src, dst, prov:["roslyn"], weight}`, one per caller→callee pair with `weight` = call-site count.
Virtual/interface calls bind the statically-declared member and are marked `is_virtual` (override
enumeration is deferred to L4); delegate/event/lambda-value invocations stay `callee:null`, marked
`is_dynamic`, and emit no edge. Object-creation (`new T(...)`) is a `call` node resolved to the
constructor. See `docs/design/specs/v2-l2-call-graph.md` and `.claude/SCHEMA_DECISIONS.md`.

## Identity version 3

`analysis.json` carries `identity_version: 3` on the envelope and the application (`schema_version` stays `2.0.0`). The C# id grammar changed:
- type keys are namespace-qualified (`A.C`), with the generic backtick encoded as `%60`
- nested types live under their outer type
- a partial class is one node with `parts`
- signatures carry ref kinds (`M(ref System.Int32)`), and indexers their parameters
- every type-valued field uses the signature spelling (`System.Int32`)

See `docs/design/specs/v2-csharp-type-identity-containment.md`.

**Migrating from identity_version 2:** regenerate `analysis.json` from source and rebuild the application's Neo4j subgraph (`EAGER=1 scripts/eval_e2e.sh <app>` purges only that app's `can://` prefix). Version 2 and 3 ids aren't interchangeable, and no alias mapping is provided.

## Run

```sh
# symbol table to stdout (compact JSON)
dotnet run --project src/Cansharp -- -i <path-to-csharp-project>

# L2 call graph, to a directory, with explicit application identity
dotnet run --project src/Cansharp -- -i <path> -o /tmp/out -a 2 \
  --namespace online-boutique --application payments

# Neo4j projection (Cypher) — always full depth, CS_CALLS overlay at L2+
dotnet run --project src/Cansharp -- -i <path> -o /tmp/out -a 2 --emit neo4j
```

## Evaluate

```sh
scripts/eval_l1.sh <path>        # L1 gate: run + -j determinism + schema invariants
scripts/eval_l2.sh <path>        # L2 gate: + callee resolution, no dangling edges, L1 ⊆ L2 superset
scripts/eval_e2e.sh [--json-only] <path>   # e2e: analysis.json -> graph.cypher -> Neo4j; projection fidelity,
                                         # construct probes (fixtures/Constructs.E2E), gaps + design drift
```
