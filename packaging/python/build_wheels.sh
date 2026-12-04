#!/usr/bin/env bash
#
# Build platform-tagged Python wheels for the cansharp (codeanalyzer-csharp) binary.
#
# For each target: `dotnet publish` a framework-dependent single-file cansharp for that runtime
# identifier, build a pure wheel with hatchling, then retag it from `py3-none-any` to the matching
# platform tag. The binary is python-agnostic, so each platform gets exactly one wheel.
#
# Why framework-dependent (needs the .NET 10 runtime) and not self-contained single-file: the
# analyzer reads the running framework's reference assemblies from disk. In a self-contained
# single-file bundle they have no file paths, and resolution silently degrades (measured on eShop:
# 4,844 -> 4,425 resolved call sites). Framework-dependent output is byte-identical to the dev build.
#
# .NET cross-publishes every RID from one host (it downloads the per-RID apphost), so one Linux
# job suffices — the same shape as codeanalyzer-go.
#
# Requirements on the build host:
#   - .NET SDK 10 (https://dot.net)
#   - python -m pip install build wheel hatchling
#
# Usage:
#   PKG_VERSION=0.2.0 ./build_wheels.sh     # build all targets into ./dist
#
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$HERE/../.." && pwd)"
PROJECT="$REPO_ROOT/src/Cansharp"
PROGRAM_CS="$PROJECT/Program.cs"

# The analyzer's own version is the `const string Version` in Program.cs (it is what
# `analysis.json` reports as analyzer.version). The wheel version must match it, so a tag can never
# publish a binary that reports a different version.
ANALYZER_VERSION="$(sed -n 's/^const string Version = "\([^"]*\)";.*/\1/p' "$PROGRAM_CS")"
[[ -n "$ANALYZER_VERSION" ]] || { echo "could not read Version from $PROGRAM_CS" >&2; exit 1; }
PKG_VERSION="${PKG_VERSION:-$ANALYZER_VERSION}"
if [[ "${PKG_VERSION%%-*}" != "$ANALYZER_VERSION" ]]; then
  echo "version mismatch: PKG_VERSION=$PKG_VERSION but Program.cs Version=$ANALYZER_VERSION" >&2
  echo "bump 'const string Version' in $PROGRAM_CS before tagging" >&2
  exit 1
fi

# PEP 440-normalized version for the wheel filename (0.2.0-rc.1 -> 0.2.0rc1).
WHEEL_VERSION="$(python -c 'import sys; from packaging.version import Version; print(Version(sys.argv[1]))' "$PKG_VERSION")"
WHEEL_STEM="codeanalyzer_csharp-${WHEEL_VERSION}-py3-none-any.whl"
BIN_DIR="$HERE/src/codeanalyzer_csharp/_bin"
INIT_PY="$HERE/src/codeanalyzer_csharp/__init__.py"

clean_bin() { mkdir -p "$BIN_DIR"; find "$BIN_DIR" -mindepth 1 ! -name '.gitignore' -delete; }

# Stamp $PKG_VERSION into __init__.py for the build; restore it and clean up on exit so the
# working tree stays pristine.
ORIG_INIT="$(cat "$INIT_PY")"
cleanup() { printf '%s\n' "$ORIG_INIT" > "$INIT_PY"; clean_bin; rm -f "$HERE/README.md"; rm -rf "$HERE/.publish"; }
trap cleanup EXIT
python - "$INIT_PY" "$PKG_VERSION" <<'PY'
import re, sys
path, version = sys.argv[1], sys.argv[2]
text = open(path).read()
new, n = re.subn(r'__version__ = "[^"]*"', f'__version__ = "{version}"', text)
if n != 1:
    raise SystemExit(f"expected exactly one __version__ assignment in {path}, found {n}")
open(path, "w").write(new)
print(f">>> stamped __version__ = {version}")
PY

# ".NET runtime identifier : wheel platform tag"
TARGETS=(
  "osx-arm64:macosx_11_0_arm64"
  "osx-x64:macosx_10_12_x86_64"
  "linux-x64:manylinux2014_x86_64"
  "linux-arm64:manylinux2014_aarch64"
  "win-x64:win_amd64"
)

rm -rf "$HERE/dist"
mkdir -p "$HERE/dist"
cp "$REPO_ROOT/README.md" "$HERE/README.md"

for entry in "${TARGETS[@]}"; do
  rid="${entry%%:*}"
  plat="${entry##*:}"
  ext=""; [[ "$rid" == win-* ]] && ext=".exe"
  echo ">>> [$rid] publishing -> wheel ($plat)"

  clean_bin
  out="$HERE/.publish/$rid"
  dotnet publish "$PROJECT" -c Release -r "$rid" --self-contained false \
    -p:PublishSingleFile=true -p:DebugType=none -p:Version="${PKG_VERSION%%-*}" \
    -o "$out" --nologo -v quiet
  cp "$out/cansharp$ext" "$BIN_DIR/cansharp$ext"

  python -m build --wheel --no-isolation -o "$HERE/dist" "$HERE"
  python -m wheel tags --remove --platform-tag "$plat" "$HERE/dist/$WHEEL_STEM"
done

echo
echo ">>> Built wheels:"
ls -lh "$HERE/dist"/*.whl
