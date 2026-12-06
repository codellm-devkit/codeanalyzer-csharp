#!/usr/bin/env bash
# eval_e2e.sh - end-to-end check: C# app -> analysis.json -> Neo4j projection -> loaded graph.
# The C# counterpart of codeanalyzer-go/scripts/eval_e2e.sh.
#
# Usage (from the repository root):
#   scripts/eval_e2e.sh [--json-only] APP_DIR [OUT_DIR]
#
#   APP_DIR     a C# source root (a directory holding .cs files, usually with .csproj/.sln).
#   OUT_DIR     where analysis.json, graph.cypher and the reports go (default: a temp dir,
#               never APP_DIR: output inside the project would be analyzed on the next run).
#   --json-only write and check analysis.json + graph.cypher only: no Neo4j load, no graph
#               check, no password or running database needed.
#
# Example:
#   scripts/eval_e2e.sh --json-only fixtures/Constructs.E2E
#   NEO4J_PASSWORD='...' EAGER=1 scripts/eval_e2e.sh ../c-sharp-datasets/OfficeCLI
#
# Environment:
#   LEVEL           analysis level (default 2; this build supports 1..2)
#   APP_NAME        --application anchor (default: APP_DIR base name, as cansharp does)
#   APP_NS          --namespace (default: APP_NAME, as cansharp does)
#   CANSHARP        analyzer command. When unset, src/Cansharp is built (Release) into a temp
#                   dir and run with `dotnet <dll>`.
#   PROBES          construct-probe manifest (default: APP_DIR/probes.json when present; the
#                   Constructs.E2E fixture ships one). expect=captured misses FAIL the run.
#   STRICT_GAPS     1 = known construct GAPs fail the run (default 0: reported only)
#   STRICT_DRIFT    1 = design DRIFT findings fail the run (default 0: reported only)
#   NEO4J_URI       Bolt URI (default bolt://localhost:7687)
#   NEO4J_USER      username (default neo4j)
#   NEO4J_PASSWORD  password (default neo4j). Passed to cypher-shell only; never echoed.
#   EAGER           1 = reload: DETACH DELETE this application's :CsNode subgraph (its
#                   can://<ns>/<app>/ prefix only) before loading, so counts must match exactly.
#                   Default 0 (additive MERGE; stale nodes are reported, not failed).
#   E2E_INDEXES     1 (default) = CREATE INDEX IF NOT EXISTS on (:<Label>).id for the labels
#                   graph.cypher MATCHes on, so the load is not a label scan per statement.
#   ARTIFACT_TEXT   1 = pass --artifact-text (artifact source + config-key values). Default 0.
#   CYPHER_SHELL    cypher-shell binary (auto-detected when unset). When it cannot be found or
#                   connected, the graph checks are reported as skipped.
#
# Steps:
#   1. Validate APP_DIR and the requested level; build the analyzer (unless CANSHARP is set).
#   2. cansharp -a LEVEL -i APP_DIR -o OUT_DIR                 -> OUT_DIR/analysis.json
#      (+ an -a 1 companion under OUT_DIR/l1 when LEVEL=2, for the L1 subset-of-L2 gate)
#   3. Schema invariants: scripts/l1_metrics.py or l2_metrics.py (ids, spans, containment,
#      callee/edge joins, superset) - nonzero check_failures fail.
#   4. cansharp --emit neo4j / --emit schema                   -> OUT_DIR/graph.cypher
#   5. scripts/e2e_checks.py: JSON <-> Cypher projection fidelity (FAIL), construct probes
#      (FAIL on regression, GAP on known-missing), source-oracle heuristics (GAP), design
#      drift vs specs and the Go sibling (DRIFT).
#   6. Load graph.cypher via cypher-shell and verify the database: per-label node counts,
#      relationship counts, CS_CALLS weight sum, no duplicate ids, single containment parent,
#      CS_CALLS endpoint labels.
#
# Exit status: 0 when every check passes (or is skipped with a reason), 1 on a failed check,
# 2 on usage/build errors.
set -euo pipefail

JSON_ONLY=0
if [ "${1:-}" = "--json-only" ]; then JSON_ONLY=1; shift; fi
case "${1:-}" in -h|--help|"") sed -n '2,/^set -euo/p' "$0" | sed '$d' >&2; exit 2 ;; esac

REPO=$(cd "$(dirname "$0")/.." && pwd)
SCRIPTS="$REPO/scripts"
APP=$(cd "$1" && pwd)
APP_NAME=${APP_NAME:-$(basename "$APP")}
APP_NS=${APP_NS:-$APP_NAME}
OUT=${2:-${TMPDIR:-/tmp}/cldk-e2e-cs-${APP_NAME}}
mkdir -p "$OUT"
OUT=$(cd "$OUT" && pwd)

LEVEL=${LEVEL:-2}
URI=${NEO4J_URI:-bolt://localhost:7687}
USER=${NEO4J_USER:-neo4j}
PASS=${NEO4J_PASSWORD:-neo4j}
LOG="$OUT/e2e-run.log"

fail=0
step() { echo; echo "== $1"; }
pass() { echo "   PASS: $1"; }
bad() { echo "   FAIL: $1"; fail=1; }
graph_skipped=0
skip() { echo "   SKIP: $1"; graph_skipped=1; }
info() { echo "   info: $1"; }

# Strings that become id segments or Cypher literals must be plain names.
for v in "$APP_NAME" "$APP_NS"; do
  case "$v" in
    *[!A-Za-z0-9._-]*|"") echo "APP_NAME/APP_NS '$v' must contain only letters, digits, '.', '_' or '-'" >&2; exit 2 ;;
  esac
done
case "$LEVEL" in 1|2) ;; *) echo "LEVEL must be 1 or 2 for this build (got '$LEVEL')" >&2; exit 2 ;; esac
[ -n "$(find "$APP" -name '*.cs' -not -path '*/obj/*' -not -path '*/bin/*' -print -quit)" ] \
  || { echo "APP_DIR '$APP' holds no .cs files; not a C# source root" >&2; exit 2; }
case "$OUT/" in "$APP"/*) echo "OUT_DIR '$OUT' is inside APP_DIR; outputs would be analyzed as sources" >&2; exit 2 ;; esac
command -v python3 >/dev/null 2>&1 || { echo "python3 is required" >&2; exit 2; }

: >"$LOG"
PROBES=${PROBES:-}
[ -z "$PROBES" ] && [ -f "$APP/probes.json" ] && PROBES="$APP/probes.json"

step "1/6 analyzer"
if [ -n "${CANSHARP:-}" ]; then
  # shellcheck disable=SC2206  # CANSHARP may be "dotnet path/to/Cansharp.dll"
  RUN=( $CANSHARP )
  echo "   using $CANSHARP"
else
  # Build outside the analyzed project: a binary inside it would be picked up as a source tree.
  BUILD="${E2E_BUILD_DIR:-${TMPDIR:-/tmp}/cldk-e2e-cansharp}"
  dotnet build "$REPO/src/Cansharp" -c Release --nologo -o "$BUILD" >>"$LOG" 2>&1 \
    || { echo "analyzer build failed (see $LOG)" >&2; exit 2; }
  RUN=( dotnet "$BUILD/Cansharp.dll" )
  echo "   built $BUILD/Cansharp.dll from $REPO"
fi
ID_FLAGS=( --application "$APP_NAME" --namespace "$APP_NS" )
[ "${ARTIFACT_TEXT:-0}" = "1" ] && ID_FLAGS+=( --artifact-text )

step "2/6 analysis.json (-a $LEVEL)"
t0=$(date +%s)
if ! "${RUN[@]}" -a "$LEVEL" "${ID_FLAGS[@]}" -i "$APP" -o "$OUT" >>"$LOG" 2>&1; then
  bad "analyzer exited non-zero (see $LOG)"; exit 1
fi
[ -s "$OUT/analysis.json" ] || { bad "analysis.json missing or empty (see $LOG)"; exit 1; }
pass "wrote $OUT/analysis.json ($(wc -c <"$OUT/analysis.json" | tr -d ' ') bytes, $(( $(date +%s) - t0 ))s)"
if [ "$LEVEL" = "2" ]; then
  mkdir -p "$OUT/l1"
  "${RUN[@]}" -a 1 "${ID_FLAGS[@]}" -i "$APP" -o "$OUT/l1" >>"$LOG" 2>&1 \
    || { bad "-a 1 companion run failed (see $LOG)"; exit 1; }
fi

step "3/6 schema invariants"
if [ "$LEVEL" = "2" ]; then
  rec=$(python3 -I "$SCRIPTS/l2_metrics.py" "$APP_NAME=$OUT/analysis.json" --l1 "$APP_NAME=$OUT/l1/analysis.json")
else
  rec=$(python3 -I "$SCRIPTS/l1_metrics.py" "$APP_NAME=$OUT/analysis.json")
fi
printf '%s\n' "$rec" >"$OUT/metrics.jsonl"
inv=$(printf '%s' "$rec" | python3 -I -c '
import json, sys
d = json.loads(sys.stdin.read())
cf = d.get("check_failures") or {}
print(";".join(f"{k}={v}" for k, v in sorted(cf.items())) if cf else "clean")
keys = ["modules", "types", "callables", "call_sites", "resolved_calls", "dynamic_calls", "edges", "external_symbols", "resolution_rate"]
print(", ".join(f"{k} {d[k]}" for k in keys if k in d), file=sys.stderr)
' 2>"$OUT/.inv_summary")
if [ "$inv" = "clean" ]; then
  pass "l${LEVEL}_metrics check_failures clean - $(cat "$OUT/.inv_summary")"
else
  bad "l${LEVEL}_metrics check_failures: $inv"
fi
rm -f "$OUT/.inv_summary"

step "4/6 Neo4j projection (graph.cypher)"
if ! "${RUN[@]}" -a "$LEVEL" "${ID_FLAGS[@]}" --emit neo4j -i "$APP" -o "$OUT" >>"$LOG" 2>&1; then
  bad "--emit neo4j failed (see $LOG)"; exit 1
fi
[ -s "$OUT/graph.cypher" ] && pass "wrote $OUT/graph.cypher ($(grep -c . "$OUT/graph.cypher") statements)" \
  || { bad "graph.cypher missing or empty"; exit 1; }
"${RUN[@]}" --emit schema >"$OUT/schema.neo4j.json" 2>>"$LOG" || : >"$OUT/schema.neo4j.json"

step "5/6 projection fidelity, construct coverage, drift"
CHECK_ARGS=( "$OUT/analysis.json" "$OUT/graph.cypher" "$LEVEL" "$OUT" --schema-doc "$OUT/schema.neo4j.json" )
[ -n "$PROBES" ] && CHECK_ARGS+=( --probes "$PROBES" )
[ "${STRICT_GAPS:-0}" = "1" ] && CHECK_ARGS+=( --strict-gaps )
[ "${STRICT_DRIFT:-0}" = "1" ] && CHECK_ARGS+=( --strict-drift )
[ -z "$PROBES" ] && info "no probes.json for this app; construct coverage uses the source-oracle heuristics only"
if python3 -I "$SCRIPTS/e2e_checks.py" "${CHECK_ARGS[@]}"; then :; else fail=1; fi
info "report: $OUT/e2e-report.json"

if [ "$JSON_ONLY" = "1" ]; then
  step "6/6 load + verify graph"; skip "--json-only: graph not loaded"
else
step "6/6 load + verify graph ($URI as $USER)"
CS=${CYPHER_SHELL:-}
if [ -z "$CS" ]; then
  CS=$(command -v cypher-shell || true)
  [ -n "$CS" ] || for c in /opt/homebrew/bin/cypher-shell /usr/local/bin/cypher-shell \
      "$HOME/Library/Application Support/Neo4j Desktop/Application/"*/cypher-shell/bin/cypher-shell; do
    [ -x "$c" ] && { CS=$c; break; }
  done
fi
if [ -z "$CS" ]; then
  skip "cypher-shell not found; set CYPHER_SHELL to enable the graph checks"
elif ! "$CS" -a "$URI" -u "$USER" -p "$PASS" --format plain "RETURN 1" >/dev/null 2>&1; then
  skip "cannot connect/authenticate to $URI with cypher-shell; graph checks not run (is the DB started? NEO4J_PASSWORD?)"
else
  shell() { "$CS" -a "$URI" -u "$USER" -p "$PASS" --format plain "$@" 2>>"$LOG"; }
  scalar() { shell "$1" | tail -1 | tr -d '"[:space:]'; }
  EXP="$OUT/e2e-expected.json"
  jq_py() { python3 -I -c "import json,sys; d=json.load(open(sys.argv[1])); print(eval(sys.argv[2], {}, {'d': d}))" "$EXP" "$1"; }
  prefix=$(jq_py 'd["prefix"]')
  case "$prefix" in *"'"*|*"\\"*) bad "prefix '$prefix' is not a safe Cypher literal"; exit 1 ;; esac
  scope="n.id STARTS WITH '$prefix'"

  if [ "${EAGER:-0}" = "1" ]; then
    gone=$(scalar "MATCH (n:CsNode) WHERE $scope WITH n LIMIT 10000000 DETACH DELETE n RETURN count(*) AS c")
    # This app's config keys are unmarked but live under its prefix; shared :Package nodes stay.
    keys=$(scalar "MATCH (n:ConfigKey) WHERE $scope WITH n LIMIT 10000000 DETACH DELETE n RETURN count(*) AS c")
    gone=$(( ${gone:-0} + ${keys:-0} ))
    info "EAGER=1: purged ${gone:-0} :CsNode nodes under $prefix"
  fi
  if [ "${E2E_INDEXES:-1}" = "1" ]; then
    for l in CsNode Application Module Type Callable Field External Artifact Package ConfigKey; do
      shell "CREATE INDEX cldk_e2e_cs_${l}_id IF NOT EXISTS FOR (n:$l) ON (n.id)" >/dev/null || true
    done
    shell "CALL db.awaitIndexes(300)" >/dev/null || true
  fi
  t0=$(date +%s)
  if shell <"$OUT/graph.cypher" >/dev/null; then
    pass "loaded graph.cypher in $(( $(date +%s) - t0 ))s"
  else
    bad "cypher-shell load failed (see $LOG)"
  fi

  # Per-label node counts: exact under EAGER=1, at-least otherwise (earlier runs may linger).
  for l in $(jq_py '" ".join(sorted(d["labels"]))'); do
    want=$(jq_py "d['labels']['$l']")
    case "$l" in
      # Neutral, cross-analyzer nodes carry no :CsNode marker (artifacts spec decision 19).
      Package)   got=$(scalar "MATCH (a:CsNode:Artifact)-[:DECLARES_DEPENDENCY|LOCKS]->(p:Package) WHERE a.id STARTS WITH '$prefix' RETURN count(DISTINCT p) AS c") ;;
      ConfigKey) got=$(scalar "MATCH (n:ConfigKey) WHERE $scope RETURN count(n) AS c") ;;
      *)         got=$(scalar "MATCH (n:CsNode:$l) WHERE $scope RETURN count(n) AS c") ;;
    esac
    if [ "${got:-0}" = "$want" ]; then pass "$l: $got nodes"
    elif [ "${EAGER:-0}" != "1" ] && [ "${got:-0}" -gt "$want" ]; then
      info "$l: $got nodes in DB, $want in this run (stale nodes from earlier runs; use EAGER=1 to reload)"
    else bad "$l: database holds ${got:-0} nodes, analysis.json has $want"; fi
  done
  for r in $(jq_py '" ".join(sorted(d["rels"]))'); do
    want=$(jq_py "d['rels']['$r']")
    got=$(scalar "MATCH (n:CsNode)-[r:$r]->() WHERE $scope RETURN count(r) AS c")
    if [ "${got:-0}" = "$want" ]; then pass "$r: $got relationships"
    elif [ "${EAGER:-0}" != "1" ] && [ "${got:-0}" -gt "$want" ]; then
      info "$r: $got in DB, $want in this run (stale; use EAGER=1)"
    else bad "$r: database holds ${got:-0}, analysis.json has $want"; fi
  done
  want=$(jq_py 'd["calls_weight_sum"]')
  got=$(scalar "MATCH (n:CsNode)-[r:CS_CALLS]->() WHERE $scope RETURN coalesce(sum(r.weight), 0) AS c")
  if [ "${got:-0}" = "$want" ]; then pass "CS_CALLS weight sum $got (call sites with a resolved callee)"
  elif [ "${EAGER:-0}" != "1" ] && [ "${got:-0}" -gt "$want" ]; then
    info "CS_CALLS weight sum $got in DB, $want in this run (stale; use EAGER=1)"
  else bad "CS_CALLS weight sum ${got:-0}, expected $want"; fi

  dups=$(scalar "MATCH (n:CsNode) WHERE $scope WITH n.id AS id, count(*) AS k WHERE k > 1 RETURN count(id) AS c")
  [ "${dups:-0}" = "0" ] && pass "no duplicate ids (composite-key MERGE did not fork a node)" \
    || bad "$dups ids are held by more than one node (MERGE keyed on id + properties forked them)"
  parents=$(scalar "MATCH (n:CsNode) WHERE $scope AND NOT n:Application AND NOT n:External AND NOT n:Artifact
    WITH n, COUNT { (p:CsNode)-[:CS_HAS_MODULE|CS_DECLARES|CS_HAS_METHOD|CS_HAS_FIELD]->(n) } AS k
    WHERE k <> 1 RETURN count(n) AS c")
  [ "${parents:-0}" = "0" ] && pass "every module/type/callable/field has exactly one containment parent" \
    || bad "$parents nodes with zero or several containment parents"
  badcalls=$(scalar "MATCH (n:CsNode)-[:CS_CALLS]->(d) WHERE $scope
    AND (NOT n:Callable OR NOT (d:Callable OR d:External)) RETURN count(*) AS c")
  [ "${badcalls:-0}" = "0" ] && pass "CS_CALLS run Callable -> Callable|External only" \
    || bad "$badcalls CS_CALLS with a non-callable endpoint"

  echo "   -- sample: most-called callees"
  shell "MATCH (n:CsNode:Callable)-[r:CS_CALLS]->(d) WHERE $scope
    RETURN d.id AS callee, sum(r.weight) AS sites ORDER BY sites DESC, callee LIMIT 5" \
    | sed 's#can://[^/]*/[^/]*/##; s/^/      /'
fi
fi

echo
if [ "$fail" -eq 0 ]; then
  if [ "$JSON_ONLY" = "1" ] || [ "$graph_skipped" = "1" ]; then
    echo "E2E OK (graph not verified): $APP_NAME -> $OUT/analysis.json + graph.cypher"
  else
    echo "E2E OK: $APP_NAME -> $OUT/analysis.json -> Neo4j at $URI"
  fi
else
  echo "E2E FAILED for $APP_NAME (log: $LOG, report: $OUT/e2e-report.json)" >&2
fi
exit "$fail"
