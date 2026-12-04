# codeanalyzer-csharp (`cansharp`)

A Roslyn-based static analyzer for C# that emits the canonical CLDK analysis schema v2
(`analysis.json` + a Neo4j projection). Distributed on PyPI as `codeanalyzer-csharp` (the binary is
`cansharp`), for the CLDK `python-sdk`.

## Install

Requires the **.NET 10 runtime**. Full-fidelity analysis of a .NET project also needs the .NET SDK
(its targeting packs) and a prior `dotnet restore` of the project.

```sh
pip install codeanalyzer-csharp                          # installs `cansharp` and `codeanalyzer-csharp`
brew install codellm-devkit/homebrew-tap/codeanalyzer-csharp
```

Raw binaries for macOS (arm64, x64), Linux (x64, arm64) and Windows (x64) are attached to each
[GitHub Release](https://github.com/codellm-devkit/codeanalyzer-csharp/releases), with `SHA256SUMS`.
They're framework-dependent single-file builds; `packaging/python/build_wheels.sh` explains why.

Releases are cut by pushing a `vX.Y.Z` tag that matches `const string Version` in
`src/Cansharp/Program.cs`; `.github/workflows/release.yml` gates on the tests and evals, then
publishes all three channels.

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
