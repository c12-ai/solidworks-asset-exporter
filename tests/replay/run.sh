#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
plugin=$(cd "$here/../.." && pwd)
wx=$(cd "${WX_REPO:-$plugin/../wanxiang-mvp}/backend" && pwd)
data=$(cd "${DATA_REPO:-$plugin/../wanxiang-data-service}" && pwd)
snapshot=$(cd "${1:?Pass a local snapshot directory}" && pwd)
expected=${2:-pass}
rules=${3:-formal}
case "$rules" in formal|legacy) ;; *) echo "Rules must be formal or legacy" >&2; exit 2;; esac
case "$expected" in pass|reject|needs_review) ;; *) exit 2;; esac
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
cd "$plugin"
if [[ -n "${MONO_ROOT:-}" ]]; then
    export PATH="$MONO_ROOT/bin:$PATH" MONO_GAC_PREFIX="$MONO_ROOT" MONO_CFG_DIR="$MONO_ROOT/etc"
    export MONO_PATH="$MONO_ROOT/lib/mono/4.5"
    build=(mono "$MONO_PATH/xbuild.exe")
    compiler=(mono "$MONO_PATH/mcs.exe")
else
    build=(xbuild)
    compiler=(mcs)
fi
"${build[@]}" /verbosity:quiet src/SolidWorksAssetExporter.AddIn/SolidWorksAssetExporter.AddIn.csproj
cp src/SolidWorksAssetExporter.AddIn/bin/Debug/*.dll "$scratch/"
cd "$scratch"
"${compiler[@]}" -r:System.Net.Http -r:System.Web.Extensions -r:SolidWorksAssetExporter.AddIn.dll \
    -r:SolidWorksAssetExporter.Core.dll "$here/Replay.cs" -out:Replay.exe
cp "$here/replay_case.py" .
env -i PATH="$PATH" HOME="$scratch" TMPDIR="$scratch" XDG_DATA_HOME="$scratch" LANG=en_US.UTF-8 \
    MONO_PATH="${MONO_PATH:-}" MONO_GAC_PREFIX="${MONO_GAC_PREFIX:-}" MONO_CFG_DIR="${MONO_CFG_DIR:-}" \
    SNAPSHOT="$snapshot" EXPECTED="$expected" RULES="$rules" DATA_REPO="$data" PYTHONPATH="$wx:$wx/tests" \
    WANXIANG_DB_PATH="$scratch/replay.db" WANXIANG_SEED_DEMO=1 WANXIANG_SKILL_GIT_ENABLED=false \
    "$wx/.venv/bin/python" -m pytest -q -s --tb=short --basetemp="$scratch/cases" replay_case.py
