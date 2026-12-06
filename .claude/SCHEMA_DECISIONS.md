# Schema decisions — codeanalyzer-csharp (`cansharp`)

Transcript of the design-loop decisions (see org `.github` specs:
`codeanalyzer-dotnet.md` D1–D16, and the 2026-11-08 amendment
`2026-11-08-dotnet-application-identity.md`). Each entry is auditable; a later session
can see why the schema looks the way it does.

## Identity (amended 2026-11-08, per python-sdk#440)

- **D-identity.** Two-segment application-scoped root:
  `can://<namespace>/<application>/csharp/<file>/<Type>/<member-signature>`. Derivation follows
  the shipped codeanalyzer-go precedent EXACTLY: `--application` ⇒ else input-root basename;
  `--namespace` ⇒ else resolved application name; omitted ≠ explicit-empty (latter rejected).
  Envelope + application anchor carry integer `identity_version: 2` alongside
  `schema_version: "2.0.0"`. Raw `application_name` / `identity_namespace` retained on the
  application record. `--app-name` is a deprecated alias for `--application`.
  Encoding (#435): uppercase percent-escapes outside ASCII `[A-Za-z0-9-._~]`, no trim/normalize.

## Language modelling (L1)

- **D-records** (spec D8). `record` / `record_struct` as first-class `type` kinds alongside
  class/struct/interface/enum. Records carry `positional_parameters[]` (primary constructor).
- **D-delegate** (spec D8). `delegate` as a first-class `type` kind carrying `invoke_signature`.
- **D-props** (spec D7). Properties/events emit BOTH a `field` node (`kind: property|event`,
  `is_auto` for compiler-synthesized backing) AND, for non-auto accessors, `#get`/`#set`
  callables. **Recorded as a DIVERGENCE** from codeanalyzer-typescript's first-class accessor
  kinds (`getter|setter`), per codeanalyzer-dotnet#40 — not a precedent match. An
  expression-bodied property (`=> expr`) is a getter (emits `#get`), not an auto-property.
- **D-refkind** (spec D9). `param.ref_kind ∈ {ref, out, in, ref_readonly}`; absent = by value.
  At L4 (future), by-ref params also get an `@formal_out:<name>` vertex.
- **D-async** (spec, 2026-11-08 session). `is_async` / `is_iterator` are typed boolean fields on
  `callable`, NOT new kinds — per the keystone's language-expansion rubric.

## Call graph (L2 — design loop 2026-11-11; spec `docs/design/specs/v2-l2-call-graph.md`)

Additive over L1: `callee` backfill (`null → id`), new `call_graph` edge family,
`external_symbols{}` map, `is_virtual`/`is_dynamic` call-node fields. Single-repo, no SDK
surface change. Anchored on codeanalyzer-go L2 + Java/Python SDK models.

- **D-L2-external.** Library/BCL calls kept as `@external` leaf nodes:
  `callee`/edge `dst` = `can://<ns>/<app>/@external/<assembly-or-ns>/<sig>`; `@external` is
  language-neutral. Home: `application.external_symbols{id → {id, kind:"external", name,
  module, signature, parameters, return_type}}`. On by default. Go/Java/Python precedent.
- **D-L2-dispatch.** Virtual/interface calls bind the **statically-declared member** (one edge
  per site); typed `is_virtual` marks nominal binding, `is_dynamic` a runtime-value target.
  CHA/VTA override edges **deferred to L4** (`prov: ["cha"]`/`["vta"]`) — L2 edges are
  immutable once written, so L2 must not freeze over-approximate edges. Keeps L2 cheap; parity
  with codeanalyzer-go.
- **D-L2-prov.** L2 `call_graph` edges carry `prov: ["roslyn"]` (names the resolver, parallel
  to Go's `["go/types"]`, unprefixed).
- **D-L2-extmethods.** Extension methods resolve `callee` to the actual **static target**
  (`Enumerable.Where` → `@external`; project ext method → internal). No marker — a resolved
  static call.
- **D-L2-indirect.** Delegate / event / lambda-value invocation: `callee: null` +
  `is_dynamic`, **no `call_graph` edge** (intentional non-resolution, not a gap). Not resolved
  to the delegate `Invoke`. L4 points-to may resolve later. Go function-value parity.
- **D-L2-weight.** One `call_graph` edge per caller→callee pair; `weight` = number of call
  sites (accumulated). Per-site detail stays in `body` call nodes. Go precedent.
- **D-L2-callsite-context** (amended 2026-11-11, after re-checking the **Java** analyzer). The
  `call` node also carries `receiver_type` (declared receiver type; absent for static/free calls)
  and `is_static_call`. Both Go (`method_name`,`receiver_type`) and Java
  (`receiver_type`,`is_static_call`,…) carry call-site context; the Go-only first draft missed it.
  `receiver_type` is the anchor a downstream/L4 pass uses to enumerate implementors of an
  unresolved virtual call — load-bearing for enterprise C# (DI/EF/interfaces). Fuller Java set
  (`method_name`,`argument_types`,`accessibility`) deferred.
- **D-L2-constructor-calls** (amended 2026-11-11). Record `ObjectCreationExpressionSyntax` (+
  implicit `new()`) as `call` nodes; resolve to the `.ctor` callable id (internal) or `@external`;
  `is_constructor_call: true`; emit a `call_graph` edge. **Follows Java** (explicit-`new`→ctor
  model); Go dropped `is_constructor_call` in v2 (Go `new` is an ordinary CallExpr). Without this
  the DI/construction graph is invisible. L1 recorded invocations only — this is the additive fix.
- **D-L2-implicit-ctor** (amended 2026-11-11, found via the CallGraph.L2 fixture). A type with **no
  explicitly-declared instance constructor** gets a **synthetic implicit `.ctor()` callable** at L1
  — span-less (keystone: implicit callables carry no span), no body, `kind: "constructor"`,
  `modifiers: ["implicit"]`. **Follows Java** (models implicit callables / default constructors).
  Without it, `new T()` on an in-project type whose ctor is implicit resolves to `@external` (the
  id isn't in the symbol table) — a pervasive misclassification for enterprise DI, which
  instantiates via parameterless constructors constantly. L1 change (more callables); L2 then binds
  `new T()` to the real in-project id and emits an internal edge. Static/abstract/interface types
  and types that already declare any instance constructor are excluded.
- **D-L2-gating.** `-a 2 ⇒ -a 1`; backfill + emit + `max_level: 2`, strict superset of `-a 1`.
  L2 resolver reads `obj/project.assets.json` for package refs (BCL via host TPA as L1). No
  MSBuild (carries D2).
- **D-L2-neo4j.** `CS_CALLS {weight, prov}` overlay arrives with L2 (carries D16); keyed on the
  same `can://` ids; no edge for `null`/`is_dynamic` callees. Full-depth graph regardless of
  `-a` level.

## Construct-coverage fixes (2026-12-02, maintaining-cldk; found by scripts/eval_e2e.sh)

Contract-neutral: each emits node kinds, fields and ids the v2 schema already defines, so no
spec amendment. Gated by `test/Cansharp.Tests/ConstructCoverageTests.cs` and the
`fixtures/Constructs.E2E/probes.json` probes.

- **Field-like events** (`event T X, Y;`, EventFieldDeclarationSyntax) emit `field` nodes,
  `kind: event`, `is_auto: true` — the D-props shape that accessor-form events already had.
- **Enums** get no synthetic implicit `.ctor()` (D-L2-implicit-ctor excludes them like interfaces).
- **Static constructors** are `kind: constructor` (was `method`), no `return_type`.
- **`nameof(..)`** is not a `call` node (it is a compile-time constant; a user method named
  `nameof` still is).
- **Callable decorators** are populated from method/constructor/operator attribute lists.
- **Constructor initializers** `: base(..)` / `: this(..)` are `call` nodes in the constructor's
  body, `is_constructor_call: true`, resolved to the chained `.ctor` — extends
  D-L2-constructor-calls. Keyed/spanned at the `base`/`this` keyword.
- **Operators, conversion operators, finalizers** are callables (`kind: method`) keyed by the
  existing `SignatureOf` (`op_Addition(..)`, `op_Implicit(..)`, `Finalize()`); bodies walked.

Still contract-moving (not done here): field-/property-initializer calls (needs an `initializer`
callable identity), event `#add`/`#remove` accessors (new member-key suffix), enum members,
primary-constructor and local-function callables, @external ids with the declaring type,
overload-safe indexer/ref ids, Neo4j label/constraint/property changes.

## C# identity v3, Group D (designed 2026-12-04; spec `docs/design/specs/v2-csharp-type-identity-containment.md` §3 decisions 7–18; codeanalyzer-csharp#2)

Design loop run node by node with the user. Not yet implemented; ships together as `identity_version: 3` in 0.2.0.

- **D-partials.** One type node per cross-file partial type, with `parts[{file,span}]` and member `declared_in`. Owner = the first hand-written declaring file.
- **D-refsig.** Ref kinds as a keyword prefix in `signatureOf`: `M(ref System.Int32)`.
- **D-indexer-key.** `this[<param types>]#get` / `#set`.
- **D-implicit.** A typed `is_implicit` (Java parity) replaces `modifiers:["implicit"]`.
- **D-primary-ctor.** Primary constructors are source `.ctor(<params>)` callables spanning the parameter list, with the base-argument call sites as their body.
- **D-initializers.** `<clinit>()` / `<init>()`, kind `initializer`, `is_implicit`, span-less, owning field/property initializer call sites.
- **D-event-accessors.** Custom `add`/`remove` bodies become `Name#add` / `Name#remove` callables (kind `method`).
- **D-type-spelling.** The signatureOf spelling applies to every type-valued field. `?` is kept in declaration fields only.
- **D-supertypes.** `base_types` / `interfaces` stay names until roadmap Group A (a recorded divergence from canonical `id[]`).
- **D-primary-base-call** (decision 19). The `: Base(args)` in a primary constructor's base list is a call node (`is_constructor_call`) resolved to the base `.ctor`, the same as an explicit `: base(..)`.
- **D-init-per-file** (decision 20). A partial type's initializers in a non-owner file go to `<init>$N()` / `<clinit>$N()` with `declared_in`, where N = that file's first 1-based position in `parts`. `@` and file keys are excluded from the key: `@` is the body-local delimiter, and file keys contain `/`.

## Repository artifacts, dependencies and config (designed 2026-12-06; spec `docs/design/specs/v2-csharp-artifacts.md`)

Design loop run node by node with the user (decisions 1–21 in the spec). It adopts the siblings' artifact vocabulary (Python origin; Go, Java, TS):
- `application.artifacts` is a map of recognized files, with neutral ids `can://<ns>/<app>/artifact/<path>`; `source` is off by default (`--artifact-text`).
- `application.dependencies` holds NuGet `<PackageReference>`s as `pkg:nuget/<lowercased id>`, with `locked_version` from `packages.lock.json` or else `project.assets.json` (`prov: installed-metadata`).
- `config_keys` are dotted. `config_uses` / `config_reads_unresolved` start at `-a 2`, driven by a rules file, with the `__` env mapping.
- The neutral Neo4j layer is projected now.

C#-only additions: dependency `kind: "project"` with a `target` field, for `<ProjectReference>`. Not implemented yet; ships in 0.2.0.

## Deferred (NOT in the L2 build)

- **D-cfg.** C#-specific CFG edge kinds `await_resume` / `yield_resume` are **deferred to the L3
  design session**, not fixed here.
- **Dispatch over-approximation (CHA/VTA).** Override enumeration for virtual/interface calls is
  **L4** (needs points-to); L2 binds the declared member only (D-L2-dispatch).
- **L3/L4** — each gated on its own design session (L4 needs a points-to design).

## Invariants carried from the base spec

- **D15.** Span offsets are UTF-8 bytes; one UTF-16→UTF-8 offset table per file.
- **D16.** Neo4j labels per-language prefixed: `:CsNode` + kind label; `CS_HAS_MODULE`,
  `CS_DECLARES`, `CS_HAS_METHOD`, `CS_HAS_FIELD` (overlays `CS_*` arrive with L2+).
- **D2/§4.3.** No MSBuild. (L1 uses host trusted-platform-assemblies for the BCL; reading
  `obj/project.assets.json` for full package references lands with the L2 resolver.)
