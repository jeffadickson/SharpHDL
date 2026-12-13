#!/usr/bin/env bash
# Ordinary verification uses the OS memory policy. Outputs stay on native Linux storage.
set -euo pipefail
[[ $# == 1 && "$1" == /tmp/* && -d "$1" ]] || { echo 'Expected an existing /tmp run directory.' >&2; exit 2; }
out=$1
repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
df -Pk "$out"
printf 'Campaign verification artifacts %s\n' "$out"
export CODEX_ARTIFACT_ROOT="$out"
cd -- "$repo"
source tools/setup-z3-linux.sh
dotnet test tests/SharpHDL.CommandTests -c Release -m:1 -nr:false -p:UseSharedCompilation=false \
  --artifacts-path "$out/managed" --collect:'XPlat Code Coverage' --results-directory "$out/coverage" --logger trx
bash tests/check-railway-campaigns.sh "$out/managed"
