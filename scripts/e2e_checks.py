#!/usr/bin/env python3
# e2e_checks.py - analysis.json <-> graph.cypher fidelity, construct coverage, and design drift
# for codeanalyzer-csharp (cansharp). Driven by scripts/eval_e2e.sh; run isolated (python3 -I).
#
# Usage:
#   python3 -I scripts/e2e_checks.py ANALYSIS_JSON GRAPH_CYPHER LEVEL OUT_DIR \
#       [--probes PROBES_JSON] [--schema-doc FILE] [--strict-gaps] [--strict-drift]
#
# What it checks (each line printed as PASS / FAIL / GAP / XPASS / DRIFT / INFO):
#   1. projection  - every JSON node (application, module, type incl. nested, callable, field,
#                    external) is MERGEd exactly once in graph.cypher under :CsNode + its kind label
#                    with the identical can:// id; every containment edge and every call_graph edge
#                    is projected (CS_CALLS weight + prov equal); no relationship endpoint is
#                    undefined; nothing is projected that the JSON does not hold.            [FAIL]
#   2. probes      - when PROBES_JSON is given (fixtures/Constructs.E2E/probes.json): each
#                    expect=captured probe must hold (else FAIL, a regression); each expect=gap
#                    probe is reported GAP while missing and XPASS once it starts to hold.
#   3. heuristics  - a source oracle that works on ANY app: module.source is embedded in the JSON,
#                    so declarations the analyzer dropped (field-like events, operators, finalizers,
#                    enum members, method attributes, ctor initializers, ...) and misclassified
#                    externals (in-project namespaces under @external) are counted.       [GAP]
#   4. drift       - projection/CLI departures from the C# design specs (D16, spec 4.10, the
#                    type-identity spec 4.5) and from the codeanalyzer-go sibling.          [DRIFT]
#
# Writes OUT_DIR/e2e-report.json (everything above) and OUT_DIR/e2e-expected.json (per-label
# node counts, per-type relationship counts and the CS_CALLS weight sum) for the Neo4j step.
# Exit: 0 clean; 1 when any FAIL (or GAP/DRIFT under --strict-*); 2 usage/unreadable input.

import json
import os
import re
import sys
from collections import Counter, defaultdict

LABEL_OF_KIND = {"application": "Application", "module": "Module", "type": "Type",
                 "callable": "Callable", "field": "Field", "external": "External"}
MARKER = "CsNode"
Q = r"'((?:[^'\\]|\\.)*)'"
NODE_RE = re.compile(r"^MERGE \((\w+):([\w:]+) \{(.*)\}\);$")
# Artifact layer: `MERGE (v:Labels {id: '...'}) SET v.k = <literal>, ...;`
NODE_SET_RE = re.compile(r"^MERGE \((\w+):([\w:]+) \{id: " + Q + r"\}\) SET (.*);$")
SET_PROP_RE = re.compile(r"\w+\.(\w+) = (" + Q + r"|\[[^\]]*\]|true|false|-?\d+)")
PROP_RE = re.compile(r"(\w+): " + Q)
REL_RE = re.compile(
    r"^MATCH \(\w+:(\w+) \{id: " + Q + r"\}\), \(\w+:(\w+) \{id: " + Q + r"\}\) "
    r"MERGE \(\w+\)-\[(?:\w+)?:(\w+)(?: \{_k: " + Q + r"\})?\]->\(\w+\)"
    r"(?: SET (?:r\.weight = (\d+), r\.prov = \[(.*)\]|.*))?;$")

out_lines = []
counts = Counter()


def emit(status, key, msg):
    counts[status] += 1
    line = f"   {status}: [{key}] {msg}"
    out_lines.append({"status": status, "key": key, "msg": msg})
    print(line, flush=True)


def unq(s):
    return s.replace("\\'", "'").replace("\\\\", "\\")


# ---------------------------------------------------------------- JSON inventory

def iter_types(types, parent_id, module_id):
    """Yield (key, type, parent_id) recursively: today nested types are flattened into
    module.types (Outer/Inner); the type-identity spec 4.3 moves them under TypeNode.types."""
    for key, t in (types or {}).items():
        yield key, t, parent_id
        yield from iter_types(t.get("types"), t["id"], module_id)


def inventory(doc):
    app = doc["application"]
    nodes = {}            # id -> label
    kinds = {}            # id -> kind property
    rels = set()          # (type, src, dst)
    calls = {}            # (src, dst) -> (weight, prov)
    nodes[app["id"]] = "Application"
    for fk, m in app.get("symbol_table", {}).items():
        nodes[m["id"]] = "Module"
        rels.add(("CS_HAS_MODULE", app["id"], m["id"]))
        for key, t, parent in iter_types(m.get("types"), m["id"], m["id"]):
            nodes[t["id"]] = "Type"; kinds[t["id"]] = t["kind"]
            # The declaring parent: the module today (nested types are flattened as Outer/Inner);
            # the enclosing type once type-identity spec 4.3/4.5 nests them.
            rels.add(("CS_DECLARES", parent, t["id"]))
            for c in (t.get("callables") or {}).values():
                nodes[c["id"]] = "Callable"; kinds[c["id"]] = c["kind"]
                rels.add(("CS_HAS_METHOD", t["id"], c["id"]))
            for f in (t.get("fields") or {}).values():
                nodes[f["id"]] = "Field"; kinds[f["id"]] = f["kind"]
                rels.add(("CS_HAS_FIELD", t["id"], f["id"]))
        for c in (m.get("functions") or {}).values():
            nodes[c["id"]] = "Callable"; kinds[c["id"]] = c["kind"]
    for ext in (app.get("external_symbols") or {}).values():
        nodes[ext["id"]] = "External"
    # Artifact layer (artifacts spec decision 19): neutral labels.
    for art in (app.get("artifacts") or {}).values():
        nodes[art["id"]] = "Artifact"; kinds[art["id"]] = "artifact"
        rels.add(("HAS_ARTIFACT", app["id"], art["id"]))
        for k in art.get("config_keys") or []:
            nodes[k["id"]] = "ConfigKey"
            rels.add(("DEFINES_CONFIG", art["id"], k["id"]))
    art_ids = {a["id"] for a in (app.get("artifacts") or {}).values()}
    for d in app.get("dependencies") or []:
        if d.get("kind") == "project":
            if d.get("target"): rels.add(("DECLARES_DEPENDENCY", d["declared_in"], d["target"]))
            continue
        if d.get("ecosystem") != "nuget": continue
        pid = "pkg:nuget/" + d["name"].lower()
        nodes[pid] = "Package"
        rels.add(("DECLARES_DEPENDENCY", d["declared_in"], pid))
        lock = d["declared_in"].rsplit("/", 1)[0] + "/packages.lock.json"
        if d.get("locked_version") and "lockfile" in (d.get("prov") or []) and lock in art_ids:
            rels.add(("LOCKS", lock, pid))
    for e in app.get("call_graph") or []:
        calls[(e["src"], e["dst"])] = (e["weight"], list(e["prov"]))
    return nodes, kinds, rels, calls


def parse_cypher(path):
    nodes = defaultdict(list)     # id -> [(labels, props)]
    rels = Counter()              # (type, src, dst) -> n
    rel_endpoint_labels = []      # (type, src_label, dst_label)
    calls = {}
    other = []
    with open(path, encoding="utf-8") as fh:
        for raw in fh:
            line = raw.rstrip("\n")
            if not line.strip():
                continue
            m = NODE_SET_RE.match(line)
            if m:
                props = {"id": unq(m.group(3))}
                for pm in SET_PROP_RE.finditer(m.group(4)):
                    k, v = pm.group(1), pm.group(2)
                    props[k] = unq(v[1:-1]) if v.startswith("'") else v
                nodes[props["id"]].append((m.group(2).split(":"), props))
                continue
            m = NODE_RE.match(line)
            if m:
                props = {k: unq(v) for k, v in PROP_RE.findall(m.group(3))}
                nodes[props.get("id", "")].append((m.group(2).split(":"), props))
                continue
            m = REL_RE.match(line)
            if m:
                sl, s, dl, d, rt, _k, w, prov = m.groups()
                s, d = unq(s), unq(d)
                rels[(rt, s, d)] += 1
                rel_endpoint_labels.append((rt, sl, dl))
                if rt == "CS_CALLS":
                    calls[(s, d)] = (int(w) if w else None,
                                     [unq(x) for x in re.findall(Q, prov or "")])
                continue
            other.append(line)
    return nodes, rels, rel_endpoint_labels, calls, other


# ---------------------------------------------------------------- 1. projection fidelity

def check_projection(doc, cypher_path, level):
    jn, jk, jr, jc = inventory(doc)
    cn, cr, cr_labels, cc, other = parse_cypher(cypher_path)

    missing = [i for i in jn if i not in cn]
    extra = [i for i in cn if i not in jn]
    dup = [i for i, v in cn.items() if len(v) > 1]
    UNMARKED = {"Package", "ConfigKey"}   # neutral, cross-analyzer nodes: no language marker
    wrong_label = [i for i in jn if i in cn and
                   ((MARKER not in cn[i][0][0] and jn[i] not in UNMARKED) or jn[i] not in cn[i][0][0])]
    wrong_kind = [i for i, k in jk.items() if i in cn and cn[i][0][1].get("kind") != k]
    if missing: emit("FAIL", "proj.node_missing", f"{len(missing)} JSON nodes not projected, e.g. {missing[0]}")
    if extra: emit("FAIL", "proj.node_extra", f"{len(extra)} projected nodes absent from analysis.json, e.g. {extra[0]}")
    if dup: emit("FAIL", "proj.node_duplicate_merge", f"{len(dup)} ids MERGEd more than once, e.g. {dup[0]}")
    if wrong_label: emit("FAIL", "proj.node_label", f"{len(wrong_label)} nodes lack :{MARKER} or their kind label, e.g. {wrong_label[0]}")
    if wrong_kind: emit("FAIL", "proj.node_kind", f"{len(wrong_kind)} nodes whose kind property differs from JSON, e.g. {wrong_kind[0]}")
    if not (missing or extra or dup or wrong_label or wrong_kind):
        by = Counter(jn.values())
        emit("PASS", "proj.nodes", f"{len(jn)} nodes match 1:1 ({', '.join(f'{k} {v}' for k, v in sorted(by.items()))})")

    containment = {r for r in cr if r[0] != "CS_CALLS"}
    rmiss = jr - containment
    rextra = containment - jr
    if rmiss: emit("FAIL", "proj.containment_missing", f"{len(rmiss)} containment edges not projected, e.g. {sorted(rmiss)[0]}")
    if rextra: emit("FAIL", "proj.containment_extra", f"{len(rextra)} projected containment edges not in JSON, e.g. {sorted(rextra)[0]}")
    if not (rmiss or rextra):
        emit("PASS", "proj.containment", f"{len(jr)} containment edges match 1:1")

    dangling = [r for r in cr if r[1] not in cn or r[2] not in cn]
    if dangling: emit("FAIL", "proj.dangling", f"{len(dangling)} relationships with an endpoint no MERGE defines, e.g. {dangling[0]}")

    cmiss = set(jc) - set(cc)
    cextra = set(cc) - set(jc)
    wdiff = [k for k in set(jc) & set(cc) if jc[k] != cc[k]]
    if cmiss: emit("FAIL", "proj.calls_missing", f"{len(cmiss)} call_graph edges not projected as CS_CALLS")
    if cextra: emit("FAIL", "proj.calls_extra", f"{len(cextra)} CS_CALLS not in call_graph")
    if wdiff: emit("FAIL", "proj.calls_props", f"{len(wdiff)} CS_CALLS whose weight/prov differ, e.g. {wdiff[0]}")
    if not (cmiss or cextra or wdiff):
        emit("PASS", "proj.calls", f"{len(jc)} CS_CALLS match call_graph (weight sum {sum(w for w, _ in jc.values())})")

    # D-L2-neo4j: no CS_CALLS for a null / is_dynamic callee — every edge has a resolved site.
    sites = Counter()
    for c in all_callables(doc):
        for b in (c.get("body") or {}).values():
            if b.get("callee"):
                sites[(c["id"], b["callee"])] += 1
    unsupported = [k for k in jc if sites.get(k, 0) != jc[k][0]]
    if level >= 2 and unsupported:
        emit("FAIL", "proj.calls_weight_vs_sites", f"{len(unsupported)} edges whose weight != resolved call sites, e.g. {unsupported[0]}")

    # The projection must use the same relationship vocabulary everywhere (D16 prefix).
    # The artifact layer's relationships are language-neutral by design (artifacts spec decision 19).
    NEUTRAL_RELS = {"HAS_ARTIFACT", "DECLARES_DEPENDENCY", "LOCKS", "DEFINES_CONFIG"}
    bad_rel = sorted({t for t, _, _ in cr if not t.startswith("CS_") and t not in NEUTRAL_RELS})
    if bad_rel: emit("FAIL", "proj.rel_prefix", f"relationship types without the CS_ prefix: {bad_rel}")
    if other:
        emit("INFO", "proj.unparsed", f"{len(other)} Cypher statements not recognised by the checker, e.g. {other[0][:100]}")

    expected = {
        "labels": dict(Counter(jn.values())),
        "rels": dict(Counter(t for t, _, _ in (jr | {("CS_CALLS", s, d) for s, d in jc}))),
        "calls_weight_sum": sum(w for w, _ in jc.values()),
        "nodes_total": len(jn),
    }
    return expected, cn, cr_labels, other


def all_callables(doc):
    for m in doc["application"].get("symbol_table", {}).values():
        for _, t, _ in iter_types(m.get("types"), m["id"], m["id"]):
            yield from (t.get("callables") or {}).values()
        yield from (m.get("functions") or {}).values()


# ---------------------------------------------------------------- 4. drift

def check_drift(doc, cypher_nodes, rel_labels, other, level, schema_doc):
    app = doc["application"]
    labels = {l for v in cypher_nodes.values() for l in v[0][0] if l != MARKER}
    unprefixed = sorted(l for l in labels if not l.startswith("Cs"))
    if unprefixed:
        emit("DRIFT", "drift.kind_labels_unprefixed",
             f"kind labels {unprefixed} are unprefixed; the Go sibling uses GoType/GoCallable/... and "
             "D16 makes each language's subgraph separable - `MATCH (:Type)` collides with any other "
             "analyzer that emits unprefixed labels (TypeScript v2 does)")
    if not any(o.upper().startswith(("CREATE CONSTRAINT", "CREATE INDEX")) for o in other):
        emit("DRIFT", "drift.no_constraints",
             "graph.cypher emits no uniqueness constraint or id index; every `MATCH (x:Label {id})` "
             "is a label scan (O(n) per statement, quadratic load) and MERGE cannot be made race-free. "
             "Go emits CREATE CONSTRAINT .. GoSymbol.id IS UNIQUE + a GoCanNode id range index")
    composite = Counter()
    for v in cypher_nodes.values():
        keys = set(v[0][1]) - {"id"}
        if keys:
            composite[tuple(sorted(keys))] += 1
    if composite:
        emit("DRIFT", "drift.merge_composite_key",
             f"nodes MERGE on id plus {sorted({k for ks in composite for k in ks})} instead of "
             "`MERGE (n {id}) SET n += props`: a re-run after a kind/name/file_key change creates a "
             "second node with the same id rather than updating it")
    cal_props = {k for v in cypher_nodes.values() if "Callable" in v[0][0] for k in v[0][1]}
    if "signature" not in cal_props:
        emit("DRIFT", "drift.thin_properties",
             f"Callable nodes carry only {sorted(cal_props)}; signature/name/span/modifiers/file are "
             "not projected, so the graph cannot answer `which method is this` without the JSON "
             "(Go projects signature, and indexes it)")
    rel_types = {t for t, _, _ in rel_labels}
    spec_rels = ["CS_HAS_BODY_NODE", "CS_EXTENDS", "CS_IMPLEMENTS"]
    missing_rels = [r for r in spec_rels if r not in rel_types]
    if missing_rels:
        emit("DRIFT", "drift.spec_rel_families",
             f"{missing_rels} are specified (codeanalyzer-dotnet spec 4.10) but never emitted; body "
             "call nodes are not projected at all, so the call-site -> callee (Go: GO_RESOLVES_TO) "
             "and inheritance views exist only in JSON")
    nested_from_module = 0
    for m in app.get("symbol_table", {}).values():
        for key in (m.get("types") or {}):
            if "/" in key:
                nested_from_module += 1
    if nested_from_module:
        emit("DRIFT", "drift.nested_declared_by_module",
             f"{nested_from_module} nested types are CS_DECLARES children of their module, not of "
             "their containing type (type-identity spec 4.5, approved but not yet implemented)")
    if level < 2 and "CS_CALLS" not in rel_types:
        emit("DRIFT", "drift.neo4j_not_full_depth",
             "--emit neo4j at -a 1 has no CS_CALLS; the L2 spec 3 says the graph is full-depth "
             "regardless of -a (only the JSON path is gated)")
    if schema_doc is not None:
        if "nodes" not in schema_doc or "relationships" not in schema_doc:
            emit("DRIFT", "drift.emit_schema_stub",
                 f"--emit schema returns a stub {json.dumps(schema_doc)[:80]}; the spec requires a "
                 "generated, conformance-tested schema.neo4j.json (Go emits nodes/rels/constraints)")
    emit("DRIFT", "drift.no_bolt_push",
         "--emit neo4j only writes graph.cypher; there is no --neo4j-uri/--neo4j-user/--eager live "
         "upsert as in cango (spec 4.10 names `Cypher script or direct Bolt upsert`). "
         "eval_e2e.sh loads the script through cypher-shell instead")
    ext_ctor = [e for e in (app.get("external_symbols") or {}).values() if e.get("name") == ".ctor"]
    if ext_ctor:
        emit("DRIFT", "drift.external_id_no_type",
             f"@external ids are <namespace>/<signature> without the declaring type: {len(ext_ctor)} "
             "external .ctor nodes stand for EVERY constructor of that shape in the namespace "
             f"(e.g. {ext_ctor[0]['id'].split('/@external/')[-1]}); same for any same-signature "
             "member of two types in one namespace (known, deferred in type-identity spec 5)")


# ---------------------------------------------------------------- 3. source-oracle heuristics

STRIP_RE = re.compile(r'//[^\n]*|/\*.*?\*/|@"(?:[^"]|"")*"|"(?:[^"\\\n]|\\.)*"', re.S)


def strip(src):
    return STRIP_RE.sub(lambda m: " " * len(m.group(0)), src)


def check_heuristics(doc):
    app = doc["application"]
    tally = Counter()
    project_ns = set()
    for m in app.get("symbol_table", {}).values():
        for _, t, _ in iter_types(m.get("types"), m["id"], m["id"]):
            if t.get("namespace"):
                project_ns.add(t["namespace"])
    for fk, m in app.get("symbol_table", {}).items():
        src = strip(m.get("source", ""))
        types = list(iter_types(m.get("types"), m["id"], m["id"]))
        fields = [f for _, t, _ in types for f in (t.get("fields") or {}).values()]
        cals = [c for _, t, _ in types for c in (t.get("callables") or {}).values()]
        tally["src.field_like_events"] += len(re.findall(r"\bevent\s+[\w<>\[\]?.,\s]+?\s+\w+\s*(?:=[^;{]*)?;", src))
        tally["out.events"] += sum(1 for f in fields if f["kind"] == "event")
        tally["src.accessor_events"] += len(re.findall(r"\bevent\s+[\w<>\[\]?.,\s]+?\s+\w+\s*\{", src))
        tally["src.operators"] += len(re.findall(r"\boperator\s*(?:[+\-*/%&|^!~<>=]{1,3}|true|false|\w+)\s*\(", src))
        tally["out.operators"] += sum(1 for c in cals if c["signature"].startswith("op_"))
        tally["src.finalizers"] += len(re.findall(r"~\s*[A-Za-z_]\w*\s*\(\s*\)", src))
        tally["out.finalizers"] += sum(1 for c in cals if c["signature"].startswith("Finalize("))
        tally["src.ctor_initializers"] += len(re.findall(r"\)\s*:\s*(?:base|this)\s*\(", src))
        tally["src.nameof"] += len(re.findall(r"\bnameof\s*\(", src))
        tally["src.local_or_lambda"] += len(re.findall(r"=>", src))
        tally["out.lambda_callables"] += sum(1 for c in cals if c["kind"] == "lambda")
        tally["src.method_attributes"] += len(re.findall(
            r"\]\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|virtual|override|async|abstract|sealed|new|extern|unsafe|partial)\s+)+(?!(?:class|struct|record|interface|enum|delegate)\b)[\w<>\[\]?.,]+\s+\w+\s*(?:<[^>]*>)?\s*\(", src))
        tally["out.method_decorators"] += sum(len(c.get("decorators") or []) for c in cals)
        for _, t, _ in types:
            if t["kind"] == "enum":
                tally["enum_types"] += 1
                if not t.get("fields"):
                    tally["enum_without_members"] += 1
                if any(c["signature"] == ".ctor()" for c in (t.get("callables") or {}).values()):
                    tally["enum_with_ctor"] += 1
            if "partial" in (t.get("modifiers") or []):
                tally["partial_type_decls"] += 1
            for c in (t.get("callables") or {}).values():
                if c["signature"] == ".cctor()" and c["kind"] != "constructor":
                    tally["static_ctor_kind_method"] += 1
                di = c.get("declared_in")
                raw = (app["symbol_table"][di]["source"] if di in app["symbol_table"]
                       else m.get("source", "")).encode("utf-8")
                for b in (c.get("body") or {}).values():
                    tally["call_sites"] += 1
                    lo, hi = b["span"]["bytes"]
                    text = raw[lo:hi].decode("utf-8", "replace")
                    if re.match(r"nameof\s*\(", text):
                        tally["out.nameof_call_nodes"] += 1
                    if b.get("is_constructor_call") and re.match(r"(?:base|this)\s*\(", text):
                        tally["out.ctor_initializer_calls"] += 1
                    rt = b.get("receiver_type")
                    if rt and re.search(r"\b(int|long|string|bool|double|float|decimal|object|char|byte|short|uint|ulong)\b", rt):
                        tally["receiver_type_keyword_alias"] += 1
                    if b.get("callee") is None and not b.get("is_dynamic"):
                        tally["unresolved_sites"] += 1
    for e in (app.get("external_symbols") or {}).values():
        # Projects conventionally add extension classes to Microsoft.Extensions.* / System.*
        # namespaces; those are shared with real libraries, so only app-owned namespaces count.
        mod = e.get("module") or ""
        if mod in project_ns and not mod.startswith(("System", "Microsoft")):
            tally["misclassified_external" + ("_ctor" if e["name"] == ".ctor" else "")] += 1

    split = defaultdict(set)
    for fk, m in app.get("symbol_table", {}).items():
        for key, t, _ in iter_types(m.get("types"), m["id"], m["id"]):
            if "partial" in (t.get("modifiers") or []):
                # same-named types in different projects (e.g. each service's Program) are distinct
                split[(m.get("project"), t.get("namespace"), key)].add(fk)
    tally["partial_types_split_across_files"] = sum(1 for v in split.values() if len(v) > 1)

    def gap(key, cond, msg):
        if cond:
            emit("GAP", key, msg)

    gap("heur.field_like_events", tally["src.field_like_events"] and tally["out.events"] < tally["src.field_like_events"] + tally["src.accessor_events"],
        f"~{tally['src.field_like_events']} field-like `event T X;` + {tally['src.accessor_events']} accessor-form events in source, only {tally['out.events']} event fields emitted")
    gap("heur.operators", tally["src.operators"] > tally["out.operators"],
        f"~{tally['src.operators']} operator/conversion declarations in source, {tally['out.operators']} op_* callables")
    gap("heur.finalizers", tally["src.finalizers"] > tally["out.finalizers"],
        f"{tally['src.finalizers']} finalizers in source, {tally['out.finalizers']} Finalize() callables")
    gap("heur.ctor_initializers", tally["src.ctor_initializers"] > tally["out.ctor_initializer_calls"],
        f"{tally['src.ctor_initializers']} `: base(..)`/`: this(..)` initializers in source, "
        f"{tally['out.ctor_initializer_calls']} initializer call nodes")
    gap("heur.nameof_sites", tally["out.nameof_call_nodes"],
        f"{tally['out.nameof_call_nodes']} nameof(..) uses recorded as `call` nodes")
    gap("heur.method_attributes", tally["src.method_attributes"] > tally["out.method_decorators"],
        f"~{tally['src.method_attributes']} attributed methods in source, {tally['out.method_decorators']} callable decorators emitted")
    gap("heur.lambdas", tally["src.local_or_lambda"] and not tally["out.lambda_callables"],
        f"{tally['src.local_or_lambda']} `=>` occurrences (lambdas, local functions, expression bodies); 0 lambda callables")
    gap("heur.enum_members", tally["enum_without_members"],
        f"{tally['enum_without_members']}/{tally['enum_types']} enums carry no member fields")
    gap("heur.enum_ctor", tally["enum_with_ctor"],
        f"{tally['enum_with_ctor']} enums carry a synthetic implicit .ctor() callable")
    gap("heur.static_ctor_kind", tally["static_ctor_kind_method"],
        f"{tally['static_ctor_kind_method']} static constructors emitted with kind \"method\"")
    gap("heur.misclassified_external_ctor", tally["misclassified_external_ctor"],
        f"{tally['misclassified_external_ctor']} @external .ctor symbols live in an in-project namespace (primary constructors)")
    gap("heur.misclassified_external", tally["misclassified_external"],
        f"{tally['misclassified_external']} other @external symbols live in an in-project namespace (local functions, ...)")
    gap("heur.partial_split", tally["partial_types_split_across_files"],
        f"{tally['partial_types_split_across_files']} partial types are split into per-file type nodes with no `parts`")
    gap("heur.receiver_type_alias", tally["receiver_type_keyword_alias"],
        f"{tally['receiver_type_keyword_alias']} call sites carry receiver_type in C# keyword spelling (int, string, ...) unlike signatures")
    if tally["call_sites"]:
        emit("INFO", "heur.unresolved_rate",
             f"{tally['unresolved_sites']}/{tally['call_sites']} call sites unresolved and not dynamic "
             f"({100.0 * tally['unresolved_sites'] / tally['call_sites']:.1f}%)")
    return dict(tally)


# ---------------------------------------------------------------- 2. probes

def run_probes(doc, probes_path):
    spec = json.load(open(probes_path, encoding="utf-8"))
    st = doc["application"]["symbol_table"]

    def find_type(tpath, file=None):
        """tpath = top-level key, then nested keys joined by '/' (e.g. 'A.Outer/Inner')."""
        def walk(types, prefix):
            for key, t in (types or {}).items():
                path = f"{prefix}/{key}" if prefix else key
                yield path, t
                yield from walk(t.get("types"), path)
        for fk, m in st.items():
            if file and fk != file:
                continue
            for path, t in walk(m.get("types"), ""):
                if path == tpath:
                    return fk, m, t
        return None, None, None

    def call_text(m, b, owner=None):
        # declared_in (spec §4.7): the call's span indexes the declaring file's source.
        di = owner.get("declared_in") if owner else None
        raw = (st[di]["source"] if di in st else m["source"]).encode("utf-8")
        lo, hi = b["span"]["bytes"]
        return raw[lo:hi].decode("utf-8", "replace")

    def classify(b):
        if b.get("is_dynamic"):
            return "dynamic"
        c = b.get("callee")
        if c is None:
            return "unresolved"
        return "external" if "/@external/" in c else "internal"

    def holds(p):
        ck = p["check"]
        if ck in ("call_anywhere",):
            n = 0
            for m in st.values():
                for _, t, _ in iter_types(m.get("types"), m["id"], m["id"]):
                    for c in (t.get("callables") or {}).values():
                        n += sum(1 for b in (c.get("body") or {}).values() if call_text(m, b, c) == p["text"])
            return n >= p["min"], f"{n} call nodes"
        if ck == "callable_kind_any":
            n = sum(1 for c in all_callables(doc) if c["kind"] == p["kind"])
            return n > 0, f"{n} callables of kind {p['kind']}"
        if ck.startswith("import"):
            imps = st.get(p["file"], {}).get("imports") or []
            hit = [i for i in imps if i["name"] == p["name"]]
            if ck == "import":
                return bool(hit), f"{len(hit)} matches"
            if ck == "import_alias":
                return any(i.get("alias") == p["alias"] for i in hit), str(hit)
            return any(p["attr"] in i for i in hit), str(hit)
        fk, m, t = find_type(p["type"], p.get("file"))
        if t is None:
            return False, "type not found"
        if ck == "type_kind":
            return t["kind"] == p["kind"], f"kind {t['kind']}"
        if ck == "type_modifier":
            return p["modifier"] in (t.get("modifiers") or []), str(t.get("modifiers"))
        if ck == "type_attr":
            return bool(t.get(p["attr"])), f"{p['attr']}={'set' if t.get(p['attr']) else 'absent'}"
        if ck == "type_list_has":
            return p["value"] in (t.get(p["attr"]) or []), str(t.get(p["attr"]))
        if ck == "type_decorator":
            return any(d["name"] == p["name"] for d in t.get("decorators") or []), "decorators"
        cals = t.get("callables") or {}
        if ck == "callable_count_prefix":
            n = sum(1 for k in cals if k.startswith(p["prefix"]))
            return n >= p["count"], f"{n} callables"
        if ck == "callable_absent":
            return p["callable"] not in cals, "present" if p["callable"] in cals else "absent"
        if ck.startswith("field"):
            f = (t.get("fields") or {}).get(p["field"])
            if f is None:
                return False, "field not found"
            if ck == "field_kind":
                return f["kind"] == p["kind"], f"kind {f['kind']}"
            if ck == "field_flag":
                return bool(f.get(p["flag"])), p["flag"]
            return True, "present"
        c = cals.get(p["callable"])
        if c is None:
            return False, "callable not found"
        if ck == "callable":
            return True, "present"
        if ck == "callable_kind":
            return c["kind"] == p["kind"], f"kind {c['kind']}"
        if ck == "callable_modifier":
            return p["modifier"] in (c.get("modifiers") or []), str(c.get("modifiers"))
        if ck == "callable_flag":
            return bool(c.get(p["flag"])), p["flag"]
        if ck == "callable_decorator":
            return any(d["name"] == p["name"] for d in c.get("decorators") or []), "decorators"
        if ck.startswith("param"):
            params = c.get("parameters") or []
            if ck == "param_ref_kinds":
                got = [x.get("ref_kind") for x in params]
                return got == p["value"], str(got)
            prm = next((x for x in params if x["name"] == p["param"]), None)
            if prm is None:
                return False, "parameter not found"
            key = p.get("flag") or p.get("attr")
            return bool(prm.get(key)), f"{key}={prm.get(key)}"
        if ck.startswith("call"):
            hits = [b for b in (c.get("body") or {}).values() if call_text(m, b, c) == p["text"]]
            if ck == "call" and p["callee"] == "absent":
                return not hits, f"{len(hits)} call nodes for `{p['text']}`"
            if not hits:
                return False, f"no call node spans `{p['text']}`"
            b = hits[0]
            if ck == "call":
                got = classify(b)
                return got == p["callee"], f"callee {got}" + (f" ({b['callee'].split('/')[-1]})" if b.get("callee") else "")
            if ck == "call_flag":
                return bool(b.get(p["flag"])), p["flag"]
            if ck == "call_receiver":
                return b.get("receiver_type") == p["value"], f"receiver_type {b.get('receiver_type')!r}"
        return False, f"unknown check {ck}"

    results = []
    for p in spec["probes"]:
        try:
            ok, detail = holds(p)
        except (KeyError, TypeError, ValueError) as ex:
            ok, detail = False, f"probe error {ex!r}"
        if p["expect"] == "captured":
            status = "PASS" if ok else "FAIL"
        else:
            status = "XPASS" if ok else "GAP"
        msg = detail + (f" - {p['note']}" if status == "GAP" and p.get("note") else "")
        if status != "PASS":
            emit(status, "probe." + p["id"], msg)
        results.append({"id": p["id"], "expect": p["expect"], "status": status, "detail": detail})
    by = Counter(r["status"] for r in results)
    emit("INFO", "probe.summary", f"{len(results)} probes: " + ", ".join(f"{k} {v}" for k, v in sorted(by.items())))
    return results


# ---------------------------------------------------------------- main

def main(argv):
    flags = {a for a in argv if a in ("--strict-gaps", "--strict-drift")}
    args = [a for a in argv if a not in flags]
    opts = {}
    pos = []
    i = 0
    while i < len(args):
        if args[i] in ("--probes", "--schema-doc"):
            opts[args[i]] = args[i + 1]; i += 2
        else:
            pos.append(args[i]); i += 1
    if len(pos) != 4:
        print(__doc__ or "usage: e2e_checks.py ANALYSIS_JSON GRAPH_CYPHER LEVEL OUT_DIR", file=sys.stderr)
        return 2
    aj, gc, level, out = pos[0], pos[1], int(pos[2]), pos[3]
    try:
        doc = json.load(open(aj, encoding="utf-8"))
    except (OSError, ValueError) as ex:
        print(f"   FAIL: cannot read {aj}: {ex}", file=sys.stderr); return 2
    schema_doc = None
    if "--schema-doc" in opts:
        try:
            schema_doc = json.load(open(opts["--schema-doc"], encoding="utf-8"))
        except (OSError, ValueError):
            schema_doc = {"_unparseable": True}

    print("   -- projection fidelity (analysis.json <-> graph.cypher)")
    expected, cn, cr_labels, other = check_projection(doc, gc, level)
    probes = None
    if "--probes" in opts:
        print("   -- construct probes (" + os.path.basename(os.path.dirname(opts["--probes"])) + ")")
        probes = run_probes(doc, opts["--probes"])
    print("   -- source-oracle heuristics")
    tally = check_heuristics(doc)
    print("   -- design drift")
    check_drift(doc, cn, cr_labels, other, level, schema_doc)

    app = doc["application"]
    expected["prefix"] = app["id"].rsplit("/csharp", 1)[0] + "/"
    with open(os.path.join(out, "e2e-expected.json"), "w", encoding="utf-8") as fh:
        json.dump(expected, fh, indent=2, sort_keys=True)
    with open(os.path.join(out, "e2e-report.json"), "w", encoding="utf-8") as fh:
        json.dump({"counts": dict(counts), "findings": out_lines, "probes": probes,
                   "heuristics": tally, "expected": expected}, fh, indent=2)

    print("   -- " + ", ".join(f"{k} {v}" for k, v in sorted(counts.items())))
    bad = counts["FAIL"] + (counts["GAP"] if "--strict-gaps" in flags else 0) \
        + (counts["DRIFT"] if "--strict-drift" in flags else 0)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
