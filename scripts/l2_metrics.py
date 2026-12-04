#!/usr/bin/env python3
# L2 call-graph metrics for codeanalyzer-csharp (cansharp).
#
# Self-validating, oracle-free: reads an emitted -a 2 analysis.json (optionally with its -a 1
# companion for the superset gate) and checks it against the canonical schema v2 L2 invariants and
# its own internal consistency. Mirrors the house convention from l1_metrics.py: descriptive
# distributions + a check_failures dict listing ONLY nonzero invariant violations. JSONL to stdout.
#
# Pass/fail is the SHELL's job (eval_l2.sh): a clean run has check_failures == {}.
#
# L2 invariants checked (references/level-2-call-graph.md):
#   - envelope max_level == 2;
#   - every call_graph edge has non-empty prov and resolves to a real callable id (src) and a real
#     callable OR @external id (dst) — NO dangling endpoints;
#   - a backfilled callee (non-null) points at a real callable or @external id;
#   - a call node is EITHER resolved (callee set) OR honestly unresolved (callee null) — an
#     is_dynamic node must be null (D-L2-indirect) and carry no edge;
#   - L1 ⊆ L2 superset (when the -a 1 companion is given): same callable ids, same body keys,
#     L1 callee all null, call_graph absent at L1.
#
# Usage:
#   python3 -I scripts/l2_metrics.py LABEL=l2.json [--l1 LABEL=l1.json ...] > metrics.jsonl

import json
import os
import re
import sys

SCHEMA_VERSION = "2.0.0"
IDENTITY_VERSION = 3   # C# identity v3 (spec v2-csharp-type-identity-containment.md §4.6)
LANGUAGE = "csharp"
MAX_LEVEL = 2

ID_ROOT_RE = re.compile(r"^can://[^/]+/[^/]+/csharp(?:/.+)?$")
EXTERNAL_RE = re.compile(r"^can://[^/]+/[^/]+/@external/.+$")

# L2 decision breadth checklist — which constructs this app actually exercises.
DECISION_PROBES = [
    "internal_edge", "external_edge",       # D-L2-external
    "virtual_call", "dynamic_call",         # D-L2-dispatch / D-L2-indirect
    "constructor_call",                     # D-L2-constructor-calls
    "extension_call",                       # D-L2-extmethods (best-effort: ext target has a callee)
    "receiver_type", "static_call",         # D-L2-callsite-context
    "weight_accumulated",                   # D-L2-weight (an edge with weight > 1)
]


def pct(xs, q):
    if not xs:
        return 0
    s = sorted(xs)
    return s[min(len(s) - 1, int(q * (len(s) - 1) + 0.5))]


def distribution(values):
    s = sorted(values)
    return {
        "median": pct(s, 0.50), "p90": pct(s, 0.90), "p99": pct(s, 0.99),
        "max": s[-1] if s else 0, "zero": sum(1 for v in values if v == 0), "n": len(values),
    }


def all_callables(app):
    """Yield every callable node (id → node) across the symbol table."""
    def walk(types):
        for t in (types or {}).values():
            yield from (t.get("callables") or {}).values()
            yield from walk(t.get("types"))   # nested types live under their enclosing type
    for module in app.get("symbol_table", {}).values():
        yield from walk(module.get("types"))
        yield from (module.get("functions") or {}).values()


class L2Analyzer:
    def __init__(self, label, path, l1_path=None):
        self.label = label
        self.path = path
        self.l1_path = l1_path
        self.C = {}
        self.K = {}
        self.chk = {}
        self.decisions = {k: False for k in DECISION_PROBES}

    def inc(self, k, n=1): self.C[k] = self.C.get(k, 0) + n
    def bump(self, g, k, n=1):
        d = self.K.setdefault(g, {}); d[k] = d.get(k, 0) + n
    def fail(self, k, n=1): self.chk[k] = self.chk.get(k, 0) + n
    def mark(self, d):
        if d in self.decisions: self.decisions[d] = True

    def run(self):
        with open(self.path, "r", encoding="utf-8") as fh:
            doc = json.load(fh)
        app = doc.get("application", {})

        # envelope
        if doc.get("schema_version") != SCHEMA_VERSION \
                or doc.get("identity_version") != IDENTITY_VERSION \
                or doc.get("language") != LANGUAGE \
                or doc.get("max_level") != MAX_LEVEL:
            self.fail("envelope_malformed")
        self.C["max_level"] = doc.get("max_level")

        # the id universe: every callable id + every external id (valid edge endpoints)
        callable_ids = {c.get("id") for c in all_callables(app)}
        externals = app.get("external_symbols") or {}
        external_ids = set(externals.keys())
        self.inc("callables", len(callable_ids))
        self.inc("external_symbols", len(externals))

        # external id grammar + language-neutrality
        for eid in external_ids:
            if not EXTERNAL_RE.match(eid):
                self.fail("external_id_malformed")
            if "/csharp/@external/" in eid:
                self.fail("external_id_not_language_neutral")

        self._walk_call_nodes(app, callable_ids, external_ids)
        self._walk_edges(app, callable_ids, external_ids)
        if self.l1_path:
            self._check_superset(app)

        return self._emit(doc)

    def _walk_call_nodes(self, app, callable_ids, external_ids):
        resolved = unresolved = 0
        for c in all_callables(app):
            for bn in (c.get("body") or {}).values():
                if bn.get("kind") != "call":
                    continue
                self.inc("call_sites")
                callee = bn.get("callee")
                if bn.get("is_constructor_call"):
                    self.inc("constructor_calls"); self.mark("constructor_call")
                if bn.get("receiver_type"):
                    self.mark("receiver_type")
                if bn.get("is_static_call"):
                    self.mark("static_call")
                if bn.get("is_dynamic"):
                    self.inc("dynamic_calls"); self.mark("dynamic_call")
                    # D-L2-indirect: a dynamic call MUST stay null and carry no edge.
                    if callee is not None:
                        self.fail("dynamic_call_has_callee")
                if bn.get("is_virtual"):
                    self.inc("virtual_calls"); self.mark("virtual_call")

                if callee is None:
                    unresolved += 1
                else:
                    resolved += 1
                    if callee not in callable_ids and callee not in external_ids:
                        self.fail("callee_dangling")
                    if callee in external_ids:
                        self.mark("external_edge")
                    elif callee in callable_ids:
                        self.mark("internal_edge")
        self.inc("resolved_calls", resolved)
        self.inc("unresolved_calls", unresolved)
        total = resolved + unresolved
        self.C["resolution_rate"] = round(resolved / total, 4) if total else 0.0

    def _walk_edges(self, app, callable_ids, external_ids):
        edges = app.get("call_graph") or []
        self.inc("edges", len(edges))
        weights = []
        for e in edges:
            src, dst, prov, w = e.get("src"), e.get("dst"), e.get("prov") or [], e.get("weight")
            if not prov:
                self.fail("edge_prov_empty")
            elif prov[0] != "roslyn":
                self.fail("edge_prov_unexpected")
            if src not in callable_ids:
                self.fail("edge_src_dangling")
            if dst not in callable_ids and dst not in external_ids:
                self.fail("edge_dst_dangling")
            if not isinstance(w, int) or w < 1:
                self.fail("edge_weight_invalid")
            else:
                weights.append(w)
                if w > 1:
                    self.mark("weight_accumulated")
        self.C["edge_weight"] = distribution(weights)
        # uniqueness: at most one edge per (src,dst) pair (D-L2-weight aggregation)
        pairs = [(e.get("src"), e.get("dst")) for e in edges]
        if len(pairs) != len(set(pairs)):
            self.fail("edge_pair_duplicated")

    def _check_superset(self, l2_app):
        with open(self.l1_path, "r", encoding="utf-8") as fh:
            l1 = json.load(fh)
        l1_app = l1.get("application", {})

        c1 = {c.get("id"): c for c in all_callables(l1_app)}
        c2 = {c.get("id"): c for c in all_callables(l2_app)}
        if set(c1) != set(c2):
            self.fail("superset_callable_ids_differ")
        # L1 call_graph must be absent; every L1 callee null; body keys ⊆ L2.
        if l1_app.get("call_graph"):
            self.fail("superset_l1_has_call_graph")
        for cid, c in c1.items():
            b1 = c.get("body") or {}
            b2 = (c2.get(cid) or {}).get("body") or {}
            if not set(b1).issubset(set(b2)):
                self.fail("superset_body_keys_shrank")
            for bn in b1.values():
                if bn.get("callee") is not None:
                    self.fail("superset_l1_callee_not_null")

    def _emit(self, doc):
        out = {"app": self.label, "bytes": os.path.getsize(self.path),
               "max_level": self.C.get("max_level")}
        for k in ("callables", "external_symbols", "call_sites", "resolved_calls",
                  "unresolved_calls", "edges", "constructor_calls", "virtual_calls",
                  "dynamic_calls"):
            out[k] = self.C.get(k, 0)
        out["resolution_rate"] = self.C.get("resolution_rate", 0.0)
        out["edge_weight"] = self.C.get("edge_weight", distribution([]))
        out.update(self.K)
        out["decision_coverage"] = self.decisions
        out["check_failures"] = {k: v for k, v in self.chk.items() if v}
        return out


def main(argv):
    if not argv:
        sys.stderr.write("usage: python3 -I l2_metrics.py LABEL=l2.json [--l1 LABEL=l1.json ...]\n")
        return 2
    # Parse --l1 LABEL=path pairs into a map keyed by LABEL.
    l1_by_label = {}
    inputs = []
    i = 0
    while i < len(argv):
        a = argv[i]
        if a == "--l1":
            i += 1
            if i < len(argv) and "=" in argv[i]:
                lbl, p = argv[i].split("=", 1); l1_by_label[lbl] = p
        else:
            inputs.append(a)
        i += 1

    rc = 0
    for arg in inputs:
        label, path = (arg.split("=", 1) if "=" in arg
                       else (os.path.basename(os.path.dirname(arg)) or arg, arg))
        try:
            result = L2Analyzer(label, path, l1_by_label.get(label)).run()
        except (OSError, json.JSONDecodeError) as e:
            result = {"app": label, "check_failures": {"input_unreadable": 1}, "error": str(e)}
            rc = 1
        sys.stdout.write(json.dumps(result) + "\n")
    return rc


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
