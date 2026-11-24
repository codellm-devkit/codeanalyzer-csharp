#!/usr/bin/env bash
# eval_l2.sh — L2 call-graph evaluation runner for codeanalyzer-csharp (cansharp).
#
# House split (mirrors eval_l1.sh): this shell OWNS pass/fail —
#   * a run that exits non-zero fails the app
#   * -j determinism: the -j1 and -jN -a 2 analysis.json must be byte-identical (cmp -s)
#   * superset: an -a 1 companion is produced and handed to l2_metrics.py (--l1), which turns a
#     broken L1 ⊆ L2 into a nonzero check_failure
#   * l2_metrics.py is a pure measurement emitter; a nonzero check_failures fails the app
#
# Exit codes (house convention): 2 = usage/build/missing-binary; 1 = run/check failures; 0 = ok.
#
# Requirements: dotnet, python3, cmp. jq optional.
#
# Usage:
#   scripts/eval_l2.sh <input-dir-or-csproj-or-sln> [more inputs...]
#   scripts/eval_l2.sh --all                 # run every dir under $EVAL_INPUTS
#   scripts/eval_l2.sh --clean               # remove $EVAL_OUT
#   scripts/eval_l2.sh -h | --help
#
# Env:
#   CANSHARP     path to a prebuilt cansharp binary; if unset, built from ./src/Cansharp
#   EVAL_OUT     output root (default /tmp/cansharp-eval-l2)
#   EVAL_INPUTS  directory of input apps for --all (default: none)
#   JOBS         worker count for the -jN run (default: CPU count)

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
METRICS="$SCRIPT_DIR/l2_metrics.py"

EVAL_OUT="${EVAL_OUT:-/tmp/cansharp-eval-l2}"
EVAL_INPUTS="${EVAL_INPUTS:-}"
JOBS="${JOBS:-$(getconf _NPROCESSORS_ONLN 2>/dev/null || echo 4)}"
NOTE="$EVAL_OUT/l2-$(date +%Y%m%d-%H%M%S).md"

die()  { echo "error: $*" >&2; exit 2; }
info() { echo ">> $*" >&2; }
append_row() {
  # name status edges externals resolved/sites rate jdet checks
  printf '| %s | %s | %s | %s | %s | %s | %s | %s |\n' "$@" >> "$NOTE"
}

usage() {
  sed -n '2,30p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
  exit 0
}

# ---- arg parse ----
MODE="run"
INPUTS=()
[ $# -eq 0 ] && usage
for a in "$@"; do
  case "$a" in
    -h|--help) usage ;;
    --clean)   MODE="clean" ;;
    --all)     MODE="all" ;;
    --*)       die "unknown flag '$a'" ;;
    *)         INPUTS+=("$a") ;;
  esac
done

if [ "$MODE" = "clean" ]; then
  case "$EVAL_OUT" in /|"") die "refusing to clean '$EVAL_OUT'";; esac
  rm -rf "$EVAL_OUT"; info "cleaned $EVAL_OUT"; exit 0
fi

# ---- locate or build the analyzer ----
if [ -n "${CANSHARP:-}" ]; then
  [ -x "$CANSHARP" ] || die "CANSHARP='$CANSHARP' is not executable"
  RUN=( "$CANSHARP" )
else
  info "building cansharp (Release)…"
  dotnet build "$REPO_ROOT/src/Cansharp" -c Release --nologo >/dev/null \
    || die "build failed"
  RUN=( dotnet run --project "$REPO_ROOT/src/Cansharp" -c Release --no-build -- )
fi

# ---- collect inputs ----
if [ "$MODE" = "all" ]; then
  [ -n "$EVAL_INPUTS" ] && [ -d "$EVAL_INPUTS" ] || die "--all needs EVAL_INPUTS=<dir>"
  while IFS= read -r d; do INPUTS+=("$d"); done \
    < <(find "$EVAL_INPUTS" -mindepth 1 -maxdepth 1 -type d | sort)
fi
[ "${#INPUTS[@]}" -gt 0 ] || die "no inputs"

mkdir -p "$EVAL_OUT"
: > "${NOTE}"
{
  echo "# cansharp L2 eval — $(date)"
  echo
  echo "| app | status | edges | externals | resolved/sites | rate | -j det | checks |"
  echo "|---|---|---|---|---|---|---|---|"
} >> "$NOTE"

FAILS=0
JSONL="$EVAL_OUT/metrics.jsonl"
: > "$JSONL"

for input in "${INPUTS[@]}"; do
  [ -e "$input" ] || { info "skip missing: $input"; continue; }
  name="$(basename "${input%/}")"
  d1="$EVAL_OUT/$name-a1"       # L1 companion (superset reference)
  dj1="$EVAL_OUT/$name-a2-j1"   # L2 -j1
  djN="$EVAL_OUT/$name-a2-jN"   # L2 -jN (determinism)
  mkdir -p "$d1" "$dj1" "$djN"
  status="OK"; det="ok"

  # L1 companion
  if ! "${RUN[@]}" -i "$input" -o "$d1" -a 1 >/dev/null 2>"$d1/err.txt"; then
    status="FAIL(run -a1)"; FAILS=$((FAILS+1))
    append_row "$name" "$status" "-" "-" "-" "-" "-" "-"; continue
  fi
  # L2 -j1
  if ! "${RUN[@]}" -i "$input" -o "$dj1" -a 2 >/dev/null 2>"$dj1/err.txt"; then
    status="FAIL(run -a2 -j1)"; FAILS=$((FAILS+1))
    append_row "$name" "$status" "-" "-" "-" "-" "-" "-"; continue
  fi
  # L2 -jN (determinism)
  if ! "${RUN[@]}" -i "$input" -o "$djN" -a 2 >/dev/null 2>"$djN/err.txt"; then
    status="FAIL(run -a2 -jN)"; FAILS=$((FAILS+1))
    append_row "$name" "$status" "-" "-" "-" "-" "-" "-"; continue
  fi

  if ! cmp -s "$dj1/analysis.json" "$djN/analysis.json"; then
    status="FAIL(-j differs)"; det="DIFF"; FAILS=$((FAILS+1))
  fi

  # measure (python owns measurement only); hand the L1 companion for the superset gate.
  rec="$(python3 -I "$METRICS" "$name=$dj1/analysis.json" --l1 "$name=$d1/analysis.json")" || {
    status="FAIL(metrics)"; FAILS=$((FAILS+1))
    append_row "$name" "$status" "-" "-" "-" "-" "$det" "-"; continue; }
  echo "$rec" >> "$JSONL"

  checks="$(printf '%s' "$rec" | python3 -I -c '
import json,sys
d=json.load(sys.stdin); cf=d.get("check_failures") or {}
print(";".join(f"{k}={v}" for k,v in cf.items()) if cf else "clean")
')"
  if [ "$checks" != "clean" ]; then
    status="FAIL(checks)"; FAILS=$((FAILS+1))
  fi

  read -r edges exts resolved sites rate < <(printf '%s' "$rec" | python3 -I -c '
import json,sys
d=json.load(sys.stdin)
print(d.get("edges",0), d.get("external_symbols",0), d.get("resolved_calls",0),
      d.get("call_sites",0), d.get("resolution_rate",0.0))
')
  append_row "$name" "$status" "$edges" "$exts" "$resolved/$sites" "$rate" "$det" "$checks"
done

info "note:    $NOTE"
info "metrics: $JSONL"
if [ "$FAILS" -gt 0 ]; then
  info "FAILURES: $FAILS"
  exit 1
fi
info "all passed"
exit 0
