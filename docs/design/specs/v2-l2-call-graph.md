# codeanalyzer-csharp — L2 call graph (schema v2)

**Status:** designed (datamodel loop run with user, 2026-11-11), implementation pending.
**Scope:** single-repo, additive. Analyzer only — no SDK surface change.
**Ladder:** `designing-cldk-changes` → next rung `codeanalyzer-backend`.
**Keystone:** the canonical v2 schema (`designing-cldk-changes/references/canonical-schema.md`).
**Precedent anchored:** `codeanalyzer-go` L2 (most recent shipped), Java + Python SDK models.

---

## 1. Contract-Impact Triage

**Does this change the schema v2 output?** Yes — additively, the lightest level change:

- **Node depth:** unchanged. No new node kinds.
- **Refinement:** the sanctioned `callee: null → id` backfill on existing `call` nodes
  (the analyzer already emits ~2094 `call` nodes with `callee: null` at L1).
- **New edge family:** `call_graph` (callable → callable) at application scope,
  `prov: string[]`, `weight: int`.
- **New application-scope map:** `external_symbols{}` (library/BCL callee leaf nodes).
- **New typed fields on the `call` node:** `is_virtual`, `is_dynamic` (language-expansion
  rubric — new fields, not new kinds).
- **Manifest:** `max_level: 1 → 2`.

**Repos affected:**

| Change type | Analyzers | SDKs | Docs |
| --- | --- | --- | --- |
| New analysis level (L2) | `codeanalyzer-csharp` | none — `call_graph`/`callee` are shared spine the SDK already models (one `Edge`, one `Application`); SDK reads `max_level`, does not sniff keys | this repo's README / level table |

`call_graph` and `callee` are **shared spine vocabulary**, not C#-additive, so the SDK
surface does not change. This is a single-repo change.

**Monotonicity:** every change is additive or the one sanctioned `callee: null→id`
refinement. `analysis.json(-a 1) ⊆ analysis.json(-a 2)` — CI-checkable superset gate.

---

## 2. Datamodel decisions (design loop, run with user)

Each decision was taken interactively (`AskUserQuestion`), anchored on the Go/Java/Python
references, with a recommended default. Transcript mirrored in
`.claude/SCHEMA_DECISIONS.md`.

### D-L2-external — library / BCL calls kept as `@external` leaf nodes
A call to code outside the analyzed project (`Console.WriteLine`, `List<T>.Add`) resolves:
the `call` node's `callee` and the `call_graph` edge `dst` are the callee's `@external` id.

- **Id:** `can://<namespace>/<application>/@external/<assembly-or-namespace>/<sig>`.
  `@external` is **language-neutral** (not `csharp/`), so a polyglot app shares one external
  namespace — Go precedent.
- **Home:** `application.external_symbols{ <id>: { id, kind:"external", name, module,
  signature, parameters, return_type } }`, omitted when empty.
- **On by default** at L2, no flag. Mirrors Go/Java/Python (library callees are leaf nodes at
  application scope).
- **Resolution substrate:** host trusted-platform-assemblies for the BCL (as L1), plus
  `obj/project.assets.json` for package references (see D-L2-gating). No MSBuild (carries D2).

### D-L2-dispatch — static binding at L2; CHA/VTA deferred to L4
A virtual/interface call (`IFoo.Bar()`, an `override`) binds the **statically-declared
member** Roslyn resolves (the interface method / base virtual method / concrete method):
exactly one `call_graph` edge per call site.

- Typed boolean **`is_virtual`** on the `call` node marks a nominal (dispatch-approximate)
  binding; **`is_dynamic`** marks a target that is a runtime value (see D-L2-indirect).
- **Rationale:** `call_graph` edges are *immutable once written* (keystone). Emitting
  over-approximate CHA edges at L2 would freeze false edges L4 cannot retract. L2 stays
  **cheap** (keystone posture); L4 **adds** override edges `prov: ["cha"]`/`["vta"]`
  additively. `callee` is single-valued and stays consistent with the one edge. Parity with
  `codeanalyzer-go` (VTA at L4).

### D-L2-prov — `prov: ["roslyn"]`
L2 `call_graph` edges carry `["roslyn"]`, naming the resolver (the Roslyn semantic model /
`SymbolInfo`) — parallel to Go's `["go/types"]`, unprefixed. A later CHA/VTA pass adds its own
token without touching L2 edges.

### D-L2-extmethods — extension methods resolve to the static target
`list.Where(...)` (instance syntax over a static method) resolves `callee` to the actual
static extension method Roslyn binds (`Enumerable.Where` → `@external`; a project extension
method → internal id). No special-casing and no marker — it is a resolved static call.

### D-L2-indirect — delegate / event / lambda-value invocation stays unresolved
Invocation through a delegate, event, or `Func<T>`/function-value variable has no single
static target: `callee: null` (the sanctioned unresolved state) **plus** `is_dynamic`, so a
consumer distinguishes intentional non-resolution from a resolver gap. **No `call_graph`
edge** is emitted. L4 points-to may resolve targets later. Parity with Go's function-value
handling. (We do **not** resolve to the delegate's `Invoke` member — that models the mechanism,
not intent, and pollutes the graph.)

### D-L2-weight — one edge per caller→callee pair, `weight` = call-site count
`call_graph` is a set of `(src, dst)` pairs; N distinct call sites from the same caller to the
same callee accumulate into `weight = N`. Matches the keystone's "accumulated on merge"
semantics and keeps the application-scope list compact. Per-site detail remains visible in the
`body` `call` nodes. Go precedent.

### D-L2-callsite-context — call node carries `receiver_type` + `is_static_call`
Amendment (2026-11-11, backend rung) after re-checking the **Java** analyzer against the
Go-anchored draft. **Both** references carry per-call-site context on the `call` body node —
Java (`receiver_type`, `method_name`, `is_static_call`, `receiver_expr`, `argument_types`,
`accessibility`) and Go (`method_name`, `receiver_type`) — which the Go-only first pass missed.
C# L2 adds the **minimal high-value set**: `receiver_type` (declared type of the receiver; absent
for static/free calls) and `is_static_call`. Populated at L2 (resolver walk). Rationale: for an
unresolved or virtual call (a DI-injected `IRepository.Save()`), `receiver_type` is the anchor a
downstream/L4 pass uses to enumerate implementors — without it every virtual site is an opaque
dead end in enterprise C# (DI, EF Core, interface-heavy design). The fuller Java set
(`method_name`, `argument_types`, `accessibility`) is **not** taken now (deferred; revisit if a
CRUD/visibility consumer needs it).

### D-L2-constructor-calls — record object-creation as call nodes; resolve to `.ctor`
Amendment (2026-11-11, backend rung). L1 recorded only `InvocationExpressionSyntax`, so `new Foo()`
(`ObjectCreationExpressionSyntax`) was not a call node — the object-construction graph (DI
registration, manual `new`, factories) was invisible. **Precedent splits:** Java resolves
constructor calls and carries `is_constructor_call` (Java shares C#'s explicit-`new`→constructor
model); Go **dropped** `is_constructor_call` in v2 (in Go, `new`/conversion is an ordinary
`CallExpr`). C# follows **Java** — the right precedent for the explicit-`new` model. The **L1** call-site walk
is extended to record `ObjectCreationExpressionSyntax` (and implicit `new()` /
`ImplicitObjectCreationExpressionSyntax`) as `call` nodes with `callee: null` and the syntactic
fact `is_constructor_call: true`. This keeps the keystone invariant exact — **body depth grows at
L1**, L2 remains pure refinement. **L2** then backfills `callee` (the resolved `.ctor` callable id,
internal or `@external`), `receiver_type`, and emits the `call_graph` edge, exactly as for any
other call node. L1 output changes (more call nodes); L1 is pre-1.0 and this is the node's correct
home. Re-runs the L1 gate.

### D-L2-gating — `-a 2 ⇒ -a 1`, strict superset, assets.json read
`-a 2` runs L1, then backfills `callee`, emits `call_graph` + `external_symbols`, sets
`max_level: 2`. Output is a strict superset of `-a 1`. The L2 resolver reads
`obj/project.assets.json` for full package references (the home D2 named for it); BCL via host
TPA as at L1. No MSBuild.

---

## 3. Neo4j projection (carries D16)

The `CS_CALLS` overlay relationship arrives with L2 — `(:CsNode)-[:CS_CALLS {weight, prov}]->
(:CsNode)`, endpoints resolving to a callable id or an `@external` id, keyed on the identical
`can://` ids as the JSON (join on one string, never recomposed). The Neo4j graph is full-depth
regardless of `-a` level (keystone); the `-a` flag gates the JSON path only. No `CS_CALLS` edge
for a `null`/`is_dynamic` callee. Backend records the leaf decisions in the projection spec.

---

## 4. Decomposition & release plan

**Decomposition (decided with user):** **one issue** on `codeanalyzer-csharp`, implementation
steps as checklist items under *Describe the solution you'd like*. Single-repo, additive,
one PR's worth of work — the skill's default. Tracking granularity follows PR granularity.

**Checklist (the steps inside the PR):**
1. L2 resolver: Roslyn semantic-model `callee` backfill (internal targets).
2. `external_symbols{}` + `@external` id minting; `obj/project.assets.json` package-ref read.
3. `call_graph` edge emission (aggregated, `weight`, `prov: ["roslyn"]`).
4. `is_virtual` / `is_dynamic` call-node markers; delegate/event/lambda → `null` + `is_dynamic`.
5. Manifest `max_level: 2`; `-a 2 ⇒ -a 1` gating.
6. Neo4j `CS_CALLS` overlay.
7. L2 eval: `eval_l2.sh` + `l2_metrics.py` (callee-resolution rate, edge count) mirroring L1.
8. Monotonicity superset gate (`-a 1 ⊆ -a 2`) in CI/fixtures.
9. README / level-table docs update (L2 live).

**Release plan:**
- **Carries in:** analyzer `0.1.0 → 0.2.0` (minor; additive new level, pre-1.0).
  `schema_version` stays `2.0.0` (additive within v2).
- **Gates:** monotonicity superset gate passes on fixtures; L2 eval produced.
- **Lockstep:** none — SDK surface unchanged, no `python-sdk` co-release. A new `prov` token
  or edge attr the SDK must surface would escalate to a cross-repo child (not anticipated).
- **Docs:** README level table + any L2 accessor notes land in the same PR
  (`finishing-cldk-work` docs path at close).
