# C# type identity and containment correction

Status: design decisions approved; implementation pending.
Scope: codeanalyzer-csharp only, pending analyzer 0.2.0 release.
Ladder: maintaining-cldk contract gate → designing-cldk-changes → codeanalyzer-backend (requires a separate checkpoint).

## 1. Contract-impact triage

This is structural work. Namespace qualification changes existing type and descendant member IDs; nested type maps change JSON containment and Neo4j ownership. Reusing existing node kinds does not make these changes contract-neutral.

| Change | Analyzer | SDKs | Documentation |
| --- | --- | --- | --- |
| Namespace-qualified top-level type keys and IDs | codeanalyzer-csharp | No C# model or adapter exists in the inspected python-sdk checkout; no shared SDK validator change is included | This spec, repo schema decisions and README |
| Recursive nested-type containment | codeanalyzer-csharp | Aligns with inspected Java/Python model shapes; future C# consumers must traverse recursively | This spec, repo schema decisions and L2 spec notes |
| C# identity_version 3 | codeanalyzer-csharp | Other languages retain their current markers; a future C# adapter must explicitly support this contract | Migration guidance in README |

No sibling analyzer implementation changes are required by this scoped design. The inspected Python SDK has models/adapters for other languages but no C# surface. Its shared identity validator accepts only integer 2: do not relax that validator globally as part of this work. Compatibility with uninspected external consumers is not claimed.

## 2. Reference anchors

- The canonical schema requires unique durable IDs, single-parent containment, identity-only edges, and L1-to-L2 monotonicity within one contract version.
- The existing application identity amendment (`codellm-devkit/.github`, `docs/design/specs/2026-11-08-dotnet-application-identity.md`, §3.2) states that identity_version tracks the ID grammar and incompatible outputs are regenerated rather than alias-translated.
- Java: `python-sdk/cldk/models/java/models.py`, `JType.types` and `JType.qualified_name`, support nested types and distinguish package/enclosing ownership.
- Python: `codeanalyzer-python/codeanalyzer/schema/py_schema.py`, `PyClass.signature` and `PyClass.types`, support qualified class identity and nested classes.
- Current C# identity composition is in `src/Cansharp/Ids/CanId.cs`; type collection is in `SymbolTableBuilder`; L2 source-symbol mapping is in `CallResolver`.

These references were inspected during the design loop. This spec does not redefine the shared cross-language root grammar.

## 3. Approved decisions (design-loop transcript)

The user explicitly selected:

1. **Always qualify** top-level C# type keys and IDs with their C# namespace, rather than qualifying only on collisions.
2. **Nested types map:** place nested types in the enclosing type's `types{}` map, matching Java and Python.
3. **C# identity version 3:** distinguish the corrected C# identity contract explicitly; retain schema_version `2.0.0` and regenerate previous outputs.
4. **One scoped bug issue**, linked to existing L2 issue #1.
5. **Pending analyzer 0.2.0** carries these changes.
6. Commit and push only this scoped spec, then create its tracking record; existing implementation work remains uncommitted.

The previously proposed lambda/local-function ownership decision was not approved and is outside this spec.

## 4. Scoped contract

### 4.1 Module: unchanged

Keep one module per source file, keyed by its existing repository-relative file key. Do not split a file into namespace modules. Existing application identity namespace/application derivation is unchanged.

A C# namespace is distinct from the application identity namespace in the URI root. A file can contain types from several C# namespaces; each type's own namespace is authoritative for its identity. Do not infer type identity from the module's first namespace declaration.

### 4.2 Top-level types: namespace-qualified identity

A top-level type's named-map key is its C# namespace plus its name-with-generic-arity. For the global namespace, use only the name-with-arity; do not emit a literal `global::` prefix.

Examples (map keys):

- `namespace A { class C {} }` → `A.C`
- `namespace B { class C {} }` → `B.C`
- `class C {}` in the global namespace → `C`
- `namespace A { class Box<T> {} }` → `A.Box` followed by the existing arity suffix `` `1 ``

The type's URI path component carries this qualified identity. Use the canonical encoder for individual identity components; do not encode structural `/` separators as part of a joined containment path. Ordinary `A.C` remains `A.C` because `.` is unreserved. Existing member-signature derivation is outside this change.

All producer-side mappings must use one consistent type-identity routine: declarations, source callee resolution, member/field IDs, nested types, and delegates. Existing namespace and kind fields retain their meaning.

Merge same-file partial declarations only when Roslyn identifies the same declared type symbol. Equal simple names are not sufficient. `A.C` and `B.C` must never merge. This scope does not consolidate partial declarations across different module files; preserve the existing per-file model.

### 4.3 Nested types: recursive containment

Add optional `types: { name-with-arity → TypeNode }` on a C# TypeNode. Omit it when empty, following the existing absent-fact convention. Include nested delegates and every currently supported type kind in the same recursive ownership rules.

Store a nested type exactly once, under its immediately enclosing type. Do not duplicate it as a flattened entry in `module.types`.

Illustrative structure:

```text
module.types["A.Outer"]
  id: …/A.Outer
  types["Inner"]
    id: …/A.Outer/Inner
    callables["M()System.Void"]
      id: …/A.Outer/Inner/M()System.Void
```

Illustrative identity paths:

```text
can://<identity-namespace>/<application>/csharp/<file>/A.C/<member-signature>
can://<identity-namespace>/<application>/csharp/<file>/B.C/<member-signature>
can://<identity-namespace>/<application>/csharp/<file>/A.Outer/Inner/<member-signature>
```

The actual existing signature formatter remains authoritative; these paths do not introduce another formatter.

All type/callable walkers must recurse: symbol collection, known internal callee IDs, L2 resolution, Neo4j node creation, evaluation counts, endpoint checks, monotonicity comparisons, and test helpers. A type's body must not also be attributed to its outer type.

### 4.4 Callable, call, and call-graph: scoped consequences only

Method/constructor kinds, signatures, call-site keys, dispatch approximation, edge provenance, and aggregation semantics are unchanged. Their owning type IDs and containment change where required by §§4.2–4.3.

Calls to a nested source method must reference that method's internal ID rather than an external fallback. Calls to `A.C.M` and `B.C.M` must reference distinct internal IDs. Every emitted edge endpoint must be reachable through the recursive tree or the existing external-symbol map.

### 4.5 Neo4j projection

Create all nested type nodes recursively. Their containing type, not the module, must be the source of the existing `CS_DECLARES` containment relationship. Continue using `CS_HAS_METHOD` and `CS_HAS_FIELD` for their members. JSON and Neo4j must use identical node IDs and agree on each nested type's parent.

This is a containment correction using existing node/relationship vocabulary, not a new overlay edge family. The separate full-depth Neo4j analysis-level finding remains out of scope.

### 4.6 Versioning and migration

The completed implementation emits C# `identity_version: 3` consistently in the envelope and application anchor. Retain `schema_version: "2.0.0"` and target analyzer version `0.2.0`.

Version 2 and version 3 C# output are not interchangeable, even when some global-namespace IDs happen to be unchanged. Regenerate analysis.json from source, invalidate derived C# caches, and rebuild the relevant Neo4j application graph in a controlled migration. Merely merging the new output into an old graph can leave stale IDs and containment edges. Do not delete or migrate any user's graph automatically.

No alias mapping is promised: old collisions destroyed distinctions, so old IDs cannot always be translated unambiguously. No claim of monotonicity is made between old and corrected contract versions. Within identity version 3, L1 ⊆ L2 modulo the sanctioned callee backfill remains required.

## 5. Explicit exclusions

The following review findings are deferred and are not silently incorporated:

- External IDs missing the declaring type.
- Lambda/local-function ownership, identity, and nested-callable representation.
- Indexer overload identity and missing source constructor/local-function models.
- Dynamic invocation marking and Neo4j analysis-level gating.
- Project-reference dependency ordering, TFM-compatible pack selection, and relative intermediate-output resolution.
- Other reference-loading gaps, source-generator execution, or global C# SDK integration.

In particular, completing this spec's implementation does not establish that all call-graph edges are accurate or that the complete analyzer is release-ready.

## 6. Implementation inventory (for the backend rung)

- `Ids/CanId.cs`: central namespace-aware and nested type identity composition.
- `Schema/Nodes.cs`: recursive type containment; `Schema/Analysis.cs`: C# identity marker.
- `SyntacticAnalysis/SymbolTableBuilder.cs`: symbol-aware collection and partial merging with recursive placement.
- `SemanticAnalysis/CallGraph/CallResolver.cs` and `CallGraphBuilder.cs`: consistent source mapping and recursive traversal.
- `Emit/Neo4j/Neo4jProjector.cs`: recursive nodes and correct containing-type relationships.
- `scripts/l2_metrics.py`, relevant other metrics walkers, and tests: recursive counting and invariants.
- Repository `CLAUDE.md` Schema decisions or the established decision record, README, and L2 spec references: approved contract and migration documentation, without discarding existing work.

This inventory names affected responsibilities, not an implementation already performed.

## 7. Acceptance gates

1. **Namespace separation:** one file containing `A.C.M` and `B.C.M` produces exactly two distinct top-level type keys, distinct callable IDs, and the corresponding distinct callee targets.
2. **Partial merging:** two declarations of `A.C` in one file preserve the union of their members, while `B.C` remains separate. Both declared member bodies resolve under their own callable identities.
3. **Nested containment:** `A.Outer.Inner` exists only at `module.types["A.Outer"].types["Inner"]`, with the matching enclosing ID path. Cover multiple nesting levels, generic arity, and nested delegates.
4. **Recursive internal target lookup:** calls into and out of nested types resolve to reachable internal callables; these fixtures produce no external entries for the modeled nested source members.
5. **Projection parity:** JSON and Cypher have the same IDs; a nested type has exactly its enclosing type as containment parent and is not also module-contained.
6. **Version and level consistency:** both identity markers equal integer 3, schema_version remains `2.0.0`, and L1/L2 tree identities agree. Same-version L1 ⊆ L2 and repeat-run determinism pass.
7. **Evaluation integrity:** recursive callable/site counts equal fixture ground truth; reconstructing edges from resolved call nodes exactly matches graph pairs and weights.
8. **Regression evaluation:** re-run the microservices corpus, report changed IDs/containment and counts, and do not treat resolution rate alone as an accuracy test. Ensure old outputs are not silently reused.

Tests must assert exact sets, identities, and ownership. Non-empty graphs and total counts alone are insufficient.

## 8. Tracking and release plan

One scoped bug issue on `codellm-devkit/codeanalyzer-csharp`, linked to existing L2 issue #1, tracks the two type-contract decisions and their version marker. One deliverable PR can close this scoped issue, whether it also closes #1 or lands as a coordinated part of the pending L2 work; no parent/sub-issue hierarchy is required.

The pending 0.2.0 release carries the corrected contract. No other analyzer release or SDK co-release is planned. Acceptance gates above must pass before this scope is declared complete; broader review findings must remain visible in any overall release decision.

Only this design spec is authorized for the current commit/push. Existing dirty implementation files remain uncommitted. Implementation requires a separate checkpoint to `codeanalyzer-backend`; release/merge actions require the finishing rung and appropriate approval.
