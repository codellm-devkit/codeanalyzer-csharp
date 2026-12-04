# C# type identity and containment correction

Status: design decisions approved; **amended 2026-12-04** (roadmap Group D, codeanalyzer-csharp#2) to cover overload-safe signatures, cross-file partial types, synthesized callables and canonical type-name spelling; implementation pending.
Scope: codeanalyzer-csharp only, pending analyzer 0.2.0 release.
Ladder: maintaining-cldk contract gate → designing-cldk-changes → codeanalyzer-backend (requires a separate checkpoint).

## 1. Contract-impact triage

This is structural work. Namespace qualification changes existing type and descendant member IDs; nested type maps change JSON containment and Neo4j ownership. Reusing existing node kinds does not make these changes contract-neutral.

| Change | Analyzer | SDKs | Documentation |
| --- | --- | --- | --- |
| Namespace-qualified top-level type keys and IDs | codeanalyzer-csharp | No C# model or adapter exists in the inspected python-sdk checkout; no shared SDK validator change is included | This spec, repo schema decisions and README |
| Recursive nested-type containment | codeanalyzer-csharp | Aligns with inspected Java/Python model shapes; future C# consumers must traverse recursively | This spec, repo schema decisions and L2 spec notes |
| Cross-file partial types: one type node with `parts` / `declared_in` (§4.7) | codeanalyzer-csharp | No C# model | This spec, schema decisions |
| Overload-safe member signatures: ref kinds, parameterised indexer keys (§4.8) | codeanalyzer-csharp | No C# model | This spec, schema decisions |
| Synthesized callables: primary constructors, initializers, event accessors; typed `is_implicit` (§4.9) | codeanalyzer-csharp | No C# model; `is_implicit` matches Java's `JCallable.is_implicit` | This spec, schema decisions |
| Canonical type-name spelling in every type-valued field (§4.10) | codeanalyzer-csharp | No C# model | This spec, schema decisions |
| C# identity_version 3 | codeanalyzer-csharp | Other languages retain their current markers; a future C# adapter must explicitly support this contract | Migration guidance in README |

No sibling analyzer implementation changes are required by this scoped design. The inspected Python SDK has models/adapters for other languages but no C# surface. Its shared identity validator accepts only integer 2: do not relax that validator globally as part of this work. Compatibility with uninspected external consumers is not claimed.

## 2. Reference anchors

- The canonical schema requires unique durable IDs, single-parent containment, identity-only edges, and L1-to-L2 monotonicity within one contract version.
- The existing application identity amendment (`codellm-devkit/.github`, `docs/design/specs/2026-11-08-dotnet-application-identity.md`, §3.2) states that identity_version tracks the ID grammar and incompatible outputs are regenerated rather than alias-translated.
- Java: `python-sdk/cldk/models/java/models.py`, `JType.types` and `JType.qualified_name`, support nested types and distinguish package/enclosing ownership.
- Python: `codeanalyzer-python/codeanalyzer/schema/py_schema.py`, `PyClass.signature` and `PyClass.types`, support qualified class identity and nested classes.
- Current C# identity composition is in `src/Cansharp/Ids/CanId.cs`; type collection is in `SymbolTableBuilder`; L2 source-symbol mapping is in `CallResolver`.

- Java implicit and initializer callables: `python-sdk/cldk/models/java/models.py`, `JCallable` (`kind: method | constructor | initializer`, `<clinit>$N()` signatures, typed `is_implicit`).
- Type-name spelling: Java and Go both emit fully qualified type names in type-valued fields (`codeanalyzer-go/internal/schema/schema.go`, "the full import-qualified name (one signatureOf())").
- Evidence for the 2026-12-04 amendment: `docs/design/e2e-eval-gaps.md` (D1/D2) and `fixtures/Constructs.E2E/probes.json`.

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

**Amendment decisions (2026-12-04, design loop run node by node with the user; roadmap Group D):**

7. **Partial types (type):** one type node per C# type across files, carrying `parts: [{file, span}]`; members declared in a non-owner file carry `declared_in: <file key>`. Owner = the ordinal-first *hand-written* declaring file (not `.g.cs`, `.Designer.cs` or `<auto-generated>`), else the ordinal-first. This reverses §4.2's earlier "preserve the per-file model" for cross-file partials.
8. **Ref kinds (callable signature):** C# keyword prefix in the parameter list: `M(ref System.Int32)`, `out`, `in`, `ref readonly`.
9. **Indexer keys:** `this[<param types>]#get` / `#set`, e.g. `this[System.Int32]#get`.
10. **Implicit marker:** typed `is_implicit: true` (omitted when false), matching Java; the `"implicit"` modifier is dropped.
11. **Primary constructors:** a source callable `.ctor(<params>)`, kind `constructor`, not implicit, span = the parameter list, body = call sites in the `: Base(args)` argument list. Records keep `positional_parameters` as well.
12. **Initializers:** at most two synthesized callables per type, `<clinit>()` (static) and `<init>()` (instance), kind `initializer`, `is_implicit`, span-less, body = the field/property initializer call sites. Each source call site has exactly one owner.
13. **Event accessors:** custom `add`/`remove` bodies are callables `Name#add` / `Name#remove`, kind `method`. Field-like events stay accessor-less.
14. **Type-name spelling:** every type-valued field (`receiver_type`, `parameters[].type`, `return_type`, field `type`, `base_types`, `interfaces`, `positional_parameters`, external-symbol parameters/return) uses the signatureOf spelling (`System.Int32`, fully qualified).
15. **Nullability:** declaration fields (parameter, return, field types) keep the nullable-reference `?` (`System.String?`); ids, signatures and `receiver_type` do not. Nullable value types are `System.Nullable<T>` everywhere.
16. **Supertypes:** `base_types` / `interfaces` stay type *names* (canonical spelling) in v3, an explicit divergence from canonical `id[]`. They convert to ids when roadmap Group A settles `@external` identity.
17. **Tracking:** parent codeanalyzer-csharp#2, one child sub-issue per implementation PR, filed just in time.
18. **Release:** every Group D PR merges before codeanalyzer-csharp 0.2.0 is tagged; `identity_version: 3` is emitted only once the full grammar is in.
19. **Primary-constructor base call** (2026-12-04, unit 2): the `: Base(args)` in a primary constructor's base list is itself a call node with `is_constructor_call`, resolved to the base `.ctor`. Same behaviour as an explicit `: base(..)` (construct fix E6).
20. **Initializers across files** (2026-12-04, unit 2): when a partial type's initializers sit in more than one file, the owner file's stay in `<init>()` / `<clinit>()`. Each other declaring file gets `<init>$N()` / `<clinit>$N()` with `declared_in`, where N = that file's 1-based position in the type's `parts` (Java's `<clinit>$N()` precedent). So every call node's span indexes one file. `@` and file keys are excluded from the key: `@` is the body-local delimiter, and file keys contain `/`.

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

Merge partial declarations only when Roslyn identifies the same declared type symbol. Equal simple names are not sufficient. `A.C` and `B.C` must never merge. Partial declarations in different files merge into one type node per §4.7 (amendment).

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

Call-site keys, dispatch approximation, edge provenance, and aggregation semantics are unchanged. Owning type IDs and containment change per §§4.2–4.3 and §4.7; member signatures change per §4.8; new callables per §4.9; type-valued fields per §4.10.

Calls to a nested source method must reference that method's internal ID rather than an external fallback. Calls to `A.C.M` and `B.C.M` must reference distinct internal IDs. Every emitted edge endpoint must be reachable through the recursive tree or the existing external-symbol map.

### 4.5 Neo4j projection

Create all nested type nodes recursively. Their containing type, not the module, must be the source of the existing `CS_DECLARES` containment relationship. Continue using `CS_HAS_METHOD` and `CS_HAS_FIELD` for their members. JSON and Neo4j must use identical node IDs and agree on each nested type's parent.

This is a containment correction using existing node/relationship vocabulary, not a new overlay edge family. The separate full-depth Neo4j analysis-level finding remains out of scope.

### 4.6 Versioning and migration

The completed implementation emits C# `identity_version: 3` consistently in the envelope and application anchor. Retain `schema_version: "2.0.0"` and target analyzer version `0.2.0`.

Version 2 and version 3 C# output are not interchangeable, even when some global-namespace IDs happen to be unchanged. Regenerate analysis.json from source, invalidate derived C# caches, and rebuild the relevant Neo4j application graph in a controlled migration. Merely merging the new output into an old graph can leave stale IDs and containment edges. Do not delete or migrate any user's graph automatically.

No alias mapping is promised: old collisions destroyed distinctions, so old IDs cannot always be translated unambiguously. No claim of monotonicity is made between old and corrected contract versions. Within identity version 3, L1 ⊆ L2 modulo the sanctioned callee backfill remains required.

### 4.7 Cross-file partial types (amendment)

A partial type declared in several files is one type node:

```text
module.types["A.Shop"]                          ← owner module: first hand-written declaring file
  id: can://…/csharp/src/Shop.cs/A.Shop
  parts: [{file: "src/Shop.cs", span: …}, {file: "src/Shop.Orders.cs", span: …}]
  callables["Place(System.String)"]               ← declared in src/Shop.Orders.cs
    id: can://…/csharp/src/Shop.cs/A.Shop/Place(System.String)
    declared_in: "src/Shop.Orders.cs"
    span: …                                        ← offsets into src/Shop.Orders.cs's source
```

- `parts` is present only on a type with more than one declaration site, ordered by file key.
- `declared_in` is present only when a member's file ≠ the owner module's file; its `span` (and its call nodes' spans) index that file's `module.source`.
- The non-owner files keep their module node; the merged type is not repeated under them.
- At most one implicit `.ctor()` per type, and at most one `<init>()` / `<clinit>()` (§4.9).
- Owner rule: ordinal-first file key among the hand-written declaring files (generated = `.g.cs`, `.generated.cs`, `.Designer.cs`, or an `<auto-generated` header); if all are generated, the ordinal-first. Deterministic.
- L2 source-callee mapping uses the type's owner module, not the method's own declaring file.
- *Implementation notes (unit 1, #3):*
  - A **nested type** declared in a non-owner file is a member like any other, so it also carries `declared_in`.
  - **Top-level statements** belong to the compiler's `Program`. When the project also declares `partial class Program` (the common test-access pattern), that is the same type, so `<Main>$` joins the declared node with `declared_in: <file with the statements>`. A standalone `Program` is synthesized only when no declaration exists.
  - **Only true partials merge.** Declarations merge across files only when every one is marked `partial`. Duplicate *non-partial* declarations stay one node per file, owned by that file. These come from platform folders (e.g. MAUI `Platforms/iOS` vs `Platforms/MacCatalyst`) compiled together without MSBuild conditions, a compile error Roslyn still binds to one symbol. L2 maps a callee in such a type to the file its member is written in. Found on eShop, where merging them dropped 6 call sites.
  - **Type-id components** go through the canonical encoder, so the arity backtick appears as `%60` in ids (``A.Box`1`` → `…/A.Box%601`); map keys stay raw.

### 4.8 Overload-safe member signatures (amendment)

`signatureOf` adds the C# ref kind as a keyword prefix on each by-ref parameter type: `Refs(ref System.Int32,out System.Int32,in System.Int32,ref readonly System.Int32)`. `params` is not encoded (it cannot distinguish overloads).

Indexer accessors key as `this[<param types>]#get` / `#set`, with parameter types in signatureOf spelling (ref kinds included): `this[System.Int32]#get`, `this[System.String]#get`. Property accessor keys (`Name#get` / `Name#set`) are unchanged. L2 maps an indexer accessor symbol to the same key.

### 4.9 Synthesized callables (amendment)

| Callable | Key | kind | `is_implicit` | span | body |
| --- | --- | --- | --- | --- | --- |
| Implicit default constructor (existing) | `.ctor()` | constructor | true | — | — |
| Primary constructor (class, struct, record, record struct) | `.ctor(<params>)` | constructor | — | the parameter list | the `: Base(args)` constructor call itself (decision 19), then the call sites in its argument list |
| Static field/property initializers | `<clinit>()` (non-owner file: `<clinit>$N()`, decision 20) | initializer | true | — | the initializer expressions' call sites in that file, in source order |
| Instance field/property initializers | `<init>()` (non-owner file: `<init>$N()`) | initializer | true | — | same, instance members |
| Custom event accessors | `Name#add` / `Name#remove` | method | — | the accessor | the accessor body |

- `is_implicit` replaces `modifiers: ["implicit"]`.
- An initializer callable exists only when at least one initializer contains a call site.
- A type with a primary constructor gets no implicit `.ctor()`.
- `new T(..)` on a primary-constructor type resolves to the in-project `.ctor(<params>)` and emits an internal edge.
- Field-like events get no accessor callables (compiler-synthesized, like auto-properties).
- L1 and L2 enumerate these scopes through the one shared scope routine, so call-site keys stay in lockstep.

### 4.10 Canonical type-name spelling (amendment)

Every type-valued field uses the signatureOf spelling: fully qualified, no `global::`, no keyword aliases (`System.Int32`, `System.Collections.Generic.IEnumerable<System.Int32>`), generic arguments as in signatures, value-type nullables as `System.Nullable<T>`.

- Declaration fields (parameter `type`, `return_type`, field `type`, positional-parameter `type`) additionally keep the nullable-reference annotation (`System.String?`).
- `receiver_type`, ids and signatures never carry it, so `receiver_type` byte-joins type names in signatures.
- `base_types` / `interfaces` use the same spelling and remain names (decision 16). This is a recorded divergence from canonical `id[]`, closed by roadmap Group A.

### 4.11 Neo4j consequences of the amendment

The projection gains no new labels, properties or relationship types (C# projection conformance is roadmap Group A, candidate 23). It mirrors the amended ids:
- One `:Type` node per merged partial type.
- The new callables join their type via `CS_HAS_METHOD`.
- JSON ↔ Cypher stays 1:1, which `scripts/eval_e2e.sh` checks.

## 5. Explicit exclusions

The following review findings are deferred and are not silently incorporated:

- External IDs missing the declaring type (roadmap Group A, candidate 21).
- Lambda/local-function ownership, identity, and nested-callable representation (Group A, candidate 22). Calls to local functions still resolve to `@external` in v3.
- Supertype ids in `base_types` / `interfaces` (decision 16; Group A).
- C# Neo4j projection conformance: labels, properties, constraints, body nodes (Group A, candidate 23).
- Declaration detail fields (enum members, type parameters, parameter defaults/attributes, import flags) and operator/conversion use sites (roadmap candidate 24 and not-now).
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
- Amendment: `Ids/CanId.cs` (ref-kind prefix, indexer keys, canonical type-name formatter shared by all type-valued fields); `Schema/Nodes.cs` (`parts`, `declared_in`, `is_implicit`); `SymbolTableBuilder.cs` (cross-file partial merge with the owner rule, primary constructors, `<init>`/`<clinit>`, event accessors, `BodyScopes` extended); `CallResolver.cs` (owner-module mapping, indexer/event accessor keys, new scopes); `scripts/e2e_checks.py` and `fixtures/Constructs.E2E/probes.json` (flip the D1/D2 probes to `captured`).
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

9. **Partials across files:** `Split` declared in two files is one type node with two `parts`; `C()` from the second file carries `declared_in`; exactly one implicit `.ctor()`; `A()` → `B()` and `C()` → `A()` resolve internally.
10. **Overloads:** `M(int)` / `M(ref int)` and `this[int]` / `this[string]` each yield two distinct callables and distinct callee targets.
11. **Synthesized callables:** `new Service(..)` and `new Point(..)` resolve to in-project `.ctor(<params>)`; `static int s = Init();` is a call node in `<clinit>()`; `Log("add")` is a call node in `Resized#add`; no call site has two owners.
12. **Spelling:** no type-valued field contains a C# keyword alias; every `receiver_type` byte-equals a signatureOf type name; declaration fields keep `?` where the source has it.
13. **Probes:** `scripts/eval_e2e.sh fixtures/Constructs.E2E` reports the D1/D2 probes as captured (no GAP among them) and JSON ↔ Cypher 1:1.

Tests must assert exact sets, identities, and ownership. Non-empty graphs and total counts alone are insufficient.

## 8. Tracking and release plan

Amended 2026-12-04. This supersedes the earlier single scoped-issue plan.

- **Parent:** codellm-devkit/codeanalyzer-csharp#2 (roadmap Group D, codellm-devkit/.github#113). It links this spec rather than repeating it.
- **Children:** one sub-issue per implementation PR, filed just in time as each is picked up, on the feature_request form. Expected units: (1) type identity, nesting and cross-file partials (§§4.2–4.3, 4.7); (2) signatures and synthesized callables (§§4.8–4.9); (3) type-name spelling (§4.10). Existing L2 issue #1 stays linked.
- **Release:** every Group D PR merges before `codeanalyzer-csharp` 0.2.0 is tagged. `identity_version: 3` is emitted only when the whole amended grammar is in, so no release ever carries a partial v3. No SDK co-release (python-sdk has no C# model).

Implementation requires a separate checkpoint to `codeanalyzer-backend`. Merge and release go through `finishing-cldk-work`.
