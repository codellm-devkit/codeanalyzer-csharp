# C# repository artifacts, dependencies and config

Status: design decisions approved (2026-12-06); implementation pending.
Scope: codeanalyzer-csharp only. Ships in 0.2.0, with Group D.
Ladder: designing-cldk-changes → codeanalyzer-backend (two PRs) → finishing-cldk-work.

## 1. Contract-impact triage

Additive schema v2 change. It adds application-scoped fields (`artifacts`, `dependencies`,
`config_uses`, `config_reads_unresolved`), new id shapes (artifact, config key, package), a new
dependency field (`target`), a new dependency kind value (`project`), and the language-neutral Neo4j
layer. It coins nothing else: the vocabulary is the siblings'.

| Repo | Change | Why |
| --- | --- | --- |
| codeanalyzer-csharp | emit + project + evals | this spec |
| python-sdk | none now | no C# model; `cldk/analysis/commons/artifacts.py` reads the neutral `:Artifact` / `:Package` / `:ConfigKey` labels for any language, so it can read C# graphs as-is. A C# facade is future work. |
| other analyzers | none | C# adopts their vocabulary (parity clause). Two C#-only additions (`kind: "project"`, `target`) are recorded below. |
| docs | this spec, `SCHEMA_DECISIONS.md`, README | |

## 2. Anchors

- **Python (origin)**: `codeanalyzer-python/codeanalyzer/schema/py_schema.py`, with `PyArtifact`, `PyConfigKey`, `PyDependency`, `PyConfigUseEdge` and `PyConfigRead`. Detectors-as-data live in `codeanalyzer/artifacts/config_use.py` + `config_use_rules.yml`.
- **Go**: `codeanalyzer-go/docs/design/specs/artifacts.md` (design transcript, Python parity) and `internal/neo4j/schema.go` (`Artifact`, `Package`, `ConfigKey`, `HAS_ARTIFACT`, `DECLARES_DEPENDENCY`, `LOCKS`, `DEFINES_CONFIG`).
- **Java / TypeScript**: `J_USES_CONFIG` / `J_READS_CONFIG_UNRESOLVED`, `TS_USES_CONFIG` / `TS_READS_CONFIG_UNRESOLVED`.
- **Org**: `codellm-devkit/.github` → `docs/design/specs/2026-09-02-artifact-source-whole-file.md` (`source` is the whole file or `""`; there is no `text_truncated`).
- Sibling outputs on the same minimal project were compared on 2026-12-06 (published codeanalyzer-go 0.4.0, -java 3.4.1, -typescript 1.7.0).

## 3. Design-loop decisions (transcript)

Run node by node with the user on 2026-12-06. Each decision is the user's; **(≠rec)** marks an
answer that differs from the recommended option.

### Artifact node
1. **Scope: recognized formats only.** Build and manifest files: `*.csproj`, `*.props`, `*.targets`, `*.sln`, `*.slnx`, `global.json`, `nuget.config`, `packages.lock.json`. Config files: `appsettings*.json`, `launchSettings.json`, `.env`, `*.yaml` / `*.yml`. Container files: `Dockerfile*`, `docker-compose*`. Not included: `wwwroot/` static assets, `.resx`, `.razor` / `.cshtml` / `.xaml`, binaries, and anything under `bin/`, `obj/` or `.git/`.
2. **Id: language-neutral `can://<ns>/<app>/artifact/<repo-relative path>`** (Python/Go/Java/TS parity). `application.artifacts` is a map keyed by that path.
3. **`source` is off by default (≠rec).** With `--artifact-text`, `source` is the whole file (`""` for undecodable files), per the org spec. `size_bytes`, `sha256` and `extraction: none|partial|full` are always set. There is no `text_truncated`.
4. **`format` is the syntax; meaning goes in `roles`.** `.csproj` / `.props` / `.targets` / `.slnx` → `xml`, `packages.lock.json` / appsettings → `json`, `.sln` → `text`, `.env` → `env`, `Dockerfile` → `dockerfile`, `*.yml` → `yaml`. Roles come from the sibling set: `dependency-manifest`, `lockfile`, `tool-config`, `env`, `container-image`.

### Dependency node
5. **Sources.** One record per `<PackageReference>` (in a `.csproj` or `Directory.Build.props`). Its `spec` is the version from the csproj, or from `Directory.Packages.props` under central package management. `locked_version` comes from `packages.lock.json` (`prov` gains `lockfile`), else from `obj/project.assets.json` (`prov` gains `installed-metadata`).
6. **Direct packages only** (Go parity). Packages that appear only transitively in a lock or assets file are not dependencies.
7. **Package id: `pkg:nuget/<lowercased package id>`**, version-less. NuGet ids are case-insensitive, so this keeps one `:Package` node per package. `dependency.name` keeps the declared spelling, and `ecosystem` is `"nuget"`.
8. **`<ProjectReference>` is a dependency (≠rec)** with **`kind: "project"`** (a new value) and no `ecosystem`. `name` is the referenced project's assembly name and `spec` is the `Include` path. A new field, **`target`**, holds the referenced `.csproj`'s artifact id. In Neo4j it's a `DECLARES_DEPENDENCY` edge between the two csproj `:Artifact` nodes; there's no `:Package` node.
9. **`prov` for assets-resolved versions is the existing `installed-metadata`.** Coining `restore` was rejected for parity.
10. **`kind` uses only existing values.** `build` when `PrivateAssets="all"` or the package is an analyzer or source generator; `dev` when the declaring project is a test project; otherwise `runtime`.
11. **`provides_imports` is filled from bound assemblies at `-a 2` and up.** Each package's compile assemblies (from `project.assets.json`) map to the namespaces Roslyn binds from them. It's empty at `-a 1`.

### Config keys
12. **`config_keys` are included now** (Python/TS parity; Go had deferred them). They're flattened from appsettings*.json, launchSettings.json, `.env` and yaml, as `{id: "<artifact-id>@key/<key>", key, namespace, value, span}`. `value` is set only with `--artifact-text`.
13. **Keys are dotted** (`ConnectionStrings.Default`, Python/TS parity). The .NET `:` form is derivable from them.

### Config reads
14. **Config reads are included in this change (≠rec).**
15. **Field names: the Python/Java pair.** `config_uses: [{src: <call-site global id>, dst: <config-key id>, prov}]` and `config_reads_unresolved: [{site, callee, key, reason: non-literal|undefined-key, prov}]`. In Neo4j they project as `CS_USES_CONFIG` and `CS_READS_CONFIG_UNRESOLVED`.
16. **Detectors are a rules file** (Python's `config_use_rules.yml` precedent). The initial rules are:
    - `IConfiguration["k"]`
    - `GetValue<T>("k")`
    - `GetSection("k")`
    - `GetConnectionString("n")`, which reads `ConnectionStrings.n`
    - `Environment.GetEnvironmentVariable("K")`

    They match on the resolved callee. Options binding (`Configure<T>(section)`) is out of scope.
17. **.NET's `__` environment-variable mapping.** Env keys keep their raw name in the `env` namespace, and a read also matches the config key with `__` translated to `.`. So `Db__Url` links to the appsettings key `Db.Url`, as .NET binds them.

### Levels and Neo4j
18. **Levels.** Artifacts, dependencies and config keys appear at every level (`-a 1` and up, parse-only). Config reads and `provides_imports` start at `-a 2`, with `prov: ["literal"]`; a `dataflow` value may widen it at L3/L4 later. L1 ⊆ L2 still holds.
19. **The neutral Neo4j layer is projected now.**
    - **Nodes:** `:Artifact`, `:Package` and `:ConfigKey`.
    - **Relationships:** `HAS_ARTIFACT` (application → artifact), `DECLARES_DEPENDENCY` (manifest artifact → package or project artifact, with `_k` = kind), `LOCKS` (lockfile → package), `DEFINES_CONFIG` (artifact → config key), plus `CS_USES_CONFIG` and `CS_READS_CONFIG_UNRESOLVED`.

    It's independent of roadmap Group A, because these labels are already shared and stable.

### Tracking and release
20. **Tracking: a parent issue and one child per PR.**
    1. Artifacts, dependencies, config keys and the neutral graph layer (decisions 1–13, 18–19).
    2. Config reads (14–17), which depend on the first.
21. **Release: in 0.2.0 (≠rec).** 0.2.0 waits for both PRs, as well as Group D (#10), the release pipeline (#12) and #14.

## 3a. Implementation notes (PR 1, #16)

Choices the design loop left open, made to match a sibling:
- **`extraction`** follows Python/TS: it says how completely the artifact's structured content was extracted (dependencies for manifests and lockfiles, keys for config files). It's `none` for formats with nothing to extract (Dockerfile, `.sln`, `global.json`). Go writes `full` everywhere, which is the divergence.
- **YAML keys use a best-effort block-subset reader**: mappings, `- ` sequences and scalars. A third-party YAML package wasn't approved. Flow collections, anchors and aliases, tags and block scalars (`run: |`) are skipped, and the artifact is marked `extraction: partial` rather than guessed. A dot inside an original key (`Logging.LogLevel.Microsoft.AspNetCore`) is indistinguishable from nesting; that's inherent to dotted keys, Python included.
- **Multi-document YAML** (user decision, found on pitstop's k8s manifests): in a file with 2+ `---`-separated documents, every key gets its document index as a leading segment (`0.apiVersion`, `1.metadata.name`), the same `.N.` convention arrays use. Single-document files keep plain keys. As a general guard, a repeated key (e.g. a duplicate JSON property) keeps its first occurrence and marks the artifact `partial`, so a config-key id is never emitted twice.
- **Captured text drops a leading UTF-8 BOM**, and spans index the captured text. `sha256` and `size_bytes` are still computed over the raw file bytes.
- **Test projects** (→ `kind: dev`) are recognized by `Sdk="MSTest.Sdk"`, `IsTestProject` (in the project or an enclosing `Directory.Build.props`), or a test-framework package (`Microsoft.NET.Test.Sdk`, xunit, NUnit, MSTest, TUnit).
- **`LOCKS`** edges come only from a real `packages.lock.json` artifact. Versions taken from `obj/project.assets.json` stay JSON-only (`locked_version`), because restore output isn't an artifact.
- **Cypher string literals escape `\n` / `\r` / `\t`**, so artifact `source` keeps each statement on one line. `:Package` nodes are emitted once each, even when declared by several projects.

## 4. Acceptance gates

1. A fixture with a csproj (direct, central-managed, `PrivateAssets="all"` and test-project packages), a `ProjectReference`, `packages.lock.json`, appsettings, `.env`, a Dockerfile and a `wwwroot/lib` file. The exact sets of artifacts, roles, dependencies, `kind`, `locked_version`, `prov` and `target` match ground truth, and `wwwroot` is absent.
2. `source` is `""` without `--artifact-text` and the whole file with it, with `sha256` and `size_bytes` identical in both runs.
3. Config keys are dotted and flattened, including arrays (`a.0.b`). Each key's `span` slices its artifact `source`.
4. Each detector rule yields a `config_uses` edge to the right key. A non-literal key yields `config_reads_unresolved` with `reason: non-literal`, and an unknown key yields `reason: undefined-key`. `Db__Url` links to `Db.Url`.
5. JSON ↔ Cypher is 1:1 for the new nodes and edges (via `scripts/e2e_checks.py`), and the live Neo4j counts match. The `-a 1` output is a subset of `-a 2`.
6. Real-app sweep (eShop, pitstop, Kavita, OfficeCLI): no existing call site, callee or edge changes. Report the artifact, dependency and config-key counts.

## 5. Out of scope

- Transitive dependencies.
- Options binding (`Configure<T>`).
- Dataflow-widened config reads (L3/L4).
- A python-sdk C# facade.
- Reconciliation of removed artifacts. C# has no Bolt push; the e2e `EAGER=1` purge covers it.
