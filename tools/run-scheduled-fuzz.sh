#!/usr/bin/env bash
# Bounded coverage-guided campaign; keep native Linux output and all crash/queue evidence.
set -euo pipefail
repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
source "$repo/tools/setup-z3-linux.sh"
seconds=${1:-60}
# Cold managed startup can exceed the default on shared hosts.
timeout_ms=${SHARPHDL_AFL_TIMEOUT_MS:-5000}
[[ "$timeout_ms" =~ ^[1-9][0-9]{2,5}$ ]] && ((timeout_ms <= 120000)) || { echo 'Timeout must be 100..120000 ms' >&2; exit 2; }
printf 'AFL execution timeout %s ms\n' "$timeout_ms"
[[ "$seconds" =~ ^[0-9]+$ ]] && ((seconds >= 1 && seconds <= 3600)) || { echo 'Budget must be 1..3600 seconds' >&2; exit 2; }
test -d "$repo/tools/SharpHDL.ScheduledFuzz" && test -d /tmp
output=$(mktemp -d /tmp/sharphdl-fuzz-XXXXXX)
# Local SDK installations may be outside the apphost's default runtime search path.
DOTNET_ROOT=$(dirname -- "$(readlink -f -- "$(command -v dotnet)")")
test -d "$DOTNET_ROOT"
export DOTNET_ROOT DOTNET_ROLL_FORWARD=Major
dotnet publish "$repo/tools/SharpHDL.ScheduledFuzz" -c Release --artifacts-path "$output/artifacts" -o "$output/publish"
dotnet tool install SharpFuzz.CommandLine --version 2.2.0 --tool-path "$output/tools"
for assembly in SharpHDL SharpHDL.HLS SharpHDL.Core SharpHDL.Simulation SharpHDL.ScheduledExamples SharpHDL.Verification; do
  "$output/tools/sharpfuzz" "$output/publish/$assembly.dll"
done
AFL_SKIP_BIN_CHECK=1 AFL_NO_UI=1 AFL_SKIP_CPUFREQ=1 AFL_I_DONT_CARE_ABOUT_MISSING_CRASHES=1 
export AFL_SKIP_BIN_CHECK AFL_NO_UI AFL_SKIP_CPUFREQ AFL_I_DONT_CARE_ABOUT_MISSING_CRASHES
afl-fuzz -i "$repo/tools/SharpHDL.ScheduledFuzz/corpus" -o "$output/findings" -V "$seconds" -s 261026 -t "$timeout_ms" -m none -- dotnet "$output/publish/SharpHDL.ScheduledFuzz.dll"
printf 'Campaign retained at %s\n' "$output"
cat "$output/findings/default/fuzzer_stats"
# AFL can finish successfully despite retained crashes; make those fail verification.
bash "$repo/tools/check-fuzz-crashes.sh" "$output/findings/default/crashes"
bash "$repo/tools/check-fuzz-crashes.sh" "$output/findings/default/hangs"
