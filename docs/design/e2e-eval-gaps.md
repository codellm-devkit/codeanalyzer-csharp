# C# analyzer gaps found by the e2e eval

Status: **findings inventory.** Planned 2026-12-04 in codellm-devkit/.github#113. Items 1, 5, 6, 7, 8, 14 and 15 are designed as roadmap Group D (codeanalyzer-csharp#2; spec `specs/v2-csharp-type-identity-containment.md` §3 decisions 7–18). The rest are routed per the roadmap. Input to `planning-cldk-work` (the contract
items) and `maintaining-cldk` (the local items). Found 2026-12-02..04 with `scripts/eval_e2e.sh`
on branch `l2_call_graph_level`.

Reproduce any row:

```sh
scripts/eval_e2e.sh --json-only fixtures/Constructs.E2E          # probes (fixtures/Constructs.E2E/probes.json)
scripts/eval_e2e.sh --json-only ../c-sharp-datasets/<app>       # source-oracle heuristics on a real app
NEO4J_PASSWORD=... EAGER=1 scripts/eval_e2e.sh <app>             # + live Neo4j load and graph checks
```

Evidence apps: FluentCleaner, OfficeCLI, Kavita, micro-services-apps, eShop (`c-sharp-datasets`).
`probe.*` ids are in `probes.json` (`expect: gap`); `heur.*` / `drift.*` ids are printed by
`scripts/e2e_checks.py`. When a fix lands, the probe reports XPASS: flip it to `expect: captured`.

## Already fixed (2026-12-02, contract-neutral)

Field-like events, enum fake `.ctor()`, static-ctor kind, `nameof` call nodes, callable
decorators, `: base(..)`/`: this(..)` call sites, operators/conversions/finalizers as callables.
Recorded in `.claude/SCHEMA_DECISIONS.md` § Construct-coverage fixes; gated by
`test/Cansharp.Tests/ConstructCoverageTests.cs`.

## Contract-moving gaps → `planning-cldk-work`

Each changes schema v2 output, the id grammar, or the Neo4j contract, so each must go through
`designing-cldk-changes`. The items group into **candidate contract decisions** (the rows a
roadmap compares). They are not yet ordered, and no issue exists for any of them.

### D1 Callable model: which syntax owns a callable, and its id

| # | Gap | Evidence |
|---|---|---|
| 1 | C# 12 class and record **primary constructors** are not callables, so `new Service(..)` resolves to `@external` | `probe.call.primary_ctor_new`, `probe.callable.primary_ctor_*`; `heur.misclassified_external_ctor`: Kavita 119, OfficeCLI 84 |
| 2 | **Local functions** are not callables, so calls to them resolve to `@external/<ns>/Name(..)` | `probe.call.local_function`; `heur.misclassified_external`: OfficeCLI ~368 |
| 3 | **Lambdas** never get a callable (the `lambda` kind is reserved but unused); their calls are attributed to the enclosing method | `probe.callable.local_function`; 0 lambda callables on every app |
| 7 | **Field and property initializer** calls (`static int s = Init();`) belong to no callable (the `initializer` kind is unused) | `probe.call.field_initializer` |
| 8 | Custom event **`add`/`remove`** bodies are not callables (needs a new `#add`/`#remove` key beside D-props' `#get`/`#set`) | `probe.callable.event_accessors`, `probe.call.event_accessor_body` |

Note: type-identity spec §5 explicitly deferred "lambda/local-function ownership" and "missing
source constructor/local-function models". D1 is that deferral.

### D2 Member and external identity: id grammar (likely `identity_version` 3, with the type-identity spec)

| # | Gap | Evidence |
|---|---|---|
| 4 | **`@external` ids lack the declaring type**: one `@external/<ns>/.ctor()` stands for every same-shape constructor in a namespace | `drift.external_id_no_type`: Kavita 229 and OfficeCLI 225 external `.ctor` nodes |
| 5 | **Overload collisions**: indexers key as `this[]#get` (no parameter list); `M(int)` and `M(ref int)` share an id (ref kind is not in `SignatureOf`) | `probe.callable.indexer_overload` |
| 6 | **Cross-file partial types** are separate per-file type nodes; `parts` (D6) is never populated, and each part gets its own implicit `.ctor()` | `probe.type.partial_parts`; `heur.partial_split`: Kavita 224, micro-services-apps 16 |
| 14 | **`receiver_type` uses keyword spelling** (`int`, `IEnumerable<int>`) while ids and signatures use `System.Int32`, so the L4 dispatch anchor does not byte-join | `probe.call.receiver_type_spelling`; `heur.receiver_type_alias`: Kavita 98,693, OfficeCLI 23,650 sites |
| 15 | **Nested types** are flattened into the module and `CS_DECLARES`'d by it (approved in `specs/v2-csharp-type-identity-containment.md` §4.3/4.5, not implemented) | `drift.nested_declared_by_module` |

### D3 Declaration detail fields: additive fields on existing nodes

| # | Gap | Evidence |
|---|---|---|
| 10 | **Enum members** are not emitted | `probe.field.enum_member`; `heur.enum_members`: every enum on every app (Kavita 122/122) |
| 11 | **Type parameters and `where` constraints** are not modelled | `probe.type.type_parameters` |
| 12 | **Parameter default values and parameter attributes** (`[FromBody]`, `[FromServices]`) are dropped | `probe.param.default_value`, `probe.param.attribute` |
| 13 | **`using static` / `global using`** lose their flag | `probe.import.using_static_flag` |

### D4 Call-site coverage: what counts as a `call` node

| # | Gap | Evidence |
|---|---|---|
| 9 | Uses of **user-defined operators and implicit conversions** are not call sites (`a + b` on a user type leaves no edge) | `probe.call.operator_use` |

### D5 Neo4j projection contract (spec `codeanalyzer-dotnet.md` §4.10, D16)

| # | Drift | Evidence |
|---|---|---|
| 16 | **Thin node properties**: Callable/Type/Field carry only `id` and `kind`; no span, parameters, signature, name or modifiers. Nested JSON (span, parameters) needs a flattening decision, since Neo4j properties are scalars or flat lists | `drift.thin_properties`; confirmed in the loaded eShop graph |
| 17 | **Unprefixed kind labels** (`:Type`, `:Callable`) vs Go's `GoType`/`GoCallable` and D16's separable subgraphs | `drift.kind_labels_unprefixed` |
| 18 | **No constraints or indexes**, one transaction per statement: 16.8k statements load in 94s even with the e2e script's own indexes | `drift.no_constraints`; micro-services-apps load timing |
| 19 | **`MERGE` on id + `kind`/`name`/`file_key`** instead of `MERGE {id} SET` would fork a node if a property changes (an unchanged reload made 0 duplicates) | `drift.merge_composite_key` |
| 20 | **Specified relationship families not emitted**: `CS_HAS_BODY_NODE`, `CS_EXTENDS`, `CS_IMPLEMENTS`; no call-site → callee edge (Go `GO_RESOLVES_TO`) | `drift.spec_rel_families` |
| 21 | **`--emit schema` is a stub**; no Bolt push (`--neo4j-uri`/`--eager`) | `drift.emit_schema_stub`, `drift.no_bolt_push` |
| 22 | **Not full-depth at `-a 1`**: no `CS_CALLS`, contrary to L2 spec §3 | `drift.neo4j_not_full_depth` |

## Local gaps → `maintaining-cldk` (one issue each)

| # | Gap | Evidence |
|---|---|---|
| 23 | **netstandard BCL not resolved** (Gap 7: `NETStandard.Library` `build/<tfm>/ref/*.dll` never read) | FluentCleaner: 23.6% of call sites resolved |
| 24 | **Residual reference gaps**: linked shared global-usings (Gap 6) and source-generator output in `obj/` | micro-services-apps 89.3%, eShop 83.9% resolved |
| 25 | **`eval_l1.sh`/`eval_l2.sh` "-j determinism" is hollow**: `cansharp` has no `-j`, so the two runs are identical serial runs. Either add a parallel mode or rename the check to run-to-run determinism | `Program.cs` arg parser has no `-j` |
| 28 | **In-repo library consumed as a NuGet package**: when a service references a library by `<PackageReference>` even though its source is in the repo, Roslyn binds to the package metadata, so calls into it are `@external` | micro-services-apps (pitstop): 28 `: base(messageId)` calls to `Pitstop.Infrastructure.Messaging.Command..ctor(System.Guid)` (found 2026-12-04, unit 2 sweep) |
| 26 | **Dead `extension_call` flag** in `l2_metrics.py` (never `mark`ed) | always `false` |

## Out of scope for these decisions

| # | Gap | Why |
|---|---|---|
| 27 | Inter-service calls (HTTP/gRPC/event bus) are invisible; cross-project edges exist only through shared libraries | Boundary analysis is its own theme (microservice analysis), not an L1/L2 fix |

## Next step

Contract items D1–D5 are several decisions, so they enter at `planning-cldk-work`: a collision
sweep across them, rows in the org roadmap (`codellm-devkit/.github` → `docs/design/roadmap.md`),
and one parent issue for the single `Starting now` candidate. D2 overlaps the approved but
unimplemented type-identity spec, and the two should be sequenced together. Local items 23–26
can each be picked up independently through `maintaining-cldk`.
