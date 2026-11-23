#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DAFNY="${1:-dafny}"
SOLVER_ARGS=()
if [[ -n "${Z3_PATH:-}" ]]; then
  SOLVER_ARGS=(--solver-path "$Z3_PATH")
elif command -v z3 >/dev/null 2>&1; then
  SOLVER_ARGS=(--solver-path "$(command -v z3)")
fi

WORK="$(mktemp -d "${TMPDIR:-/tmp}/sharphdl-dafny-fifo.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT

PROOF="$ROOT/tests/dafny/AsyncFifo.dfy"
GENERATED="$WORK/AsyncFifo.cs"
EDA_OUT="$WORK/eda"

"$DAFNY" --version
"$DAFNY" verify "${SOLVER_ARGS[@]}" "$PROOF"
"$DAFNY" translate cs --include-runtime --no-verify --output "$GENERATED" "$PROOF"
dotnet run --project "$ROOT/tests/dafny/async-fifo/AsyncFifoCheck.csproj" \
  --configuration Release \
  -p:GeneratedAsyncFifo="$GENERATED" -- "$EDA_OUT"

if command -v yosys >/dev/null 2>&1; then
  echo "--- Yosys RTLIL verification & iCE40 synthesis ---"
  yosys -p "read_rtlil $EDA_OUT/DafnyVerifiedAsyncFifo.il; hierarchy -check -top DafnyVerifiedAsyncFifo; proc; check -assert; synth_ice40 -top DafnyVerifiedAsyncFifo; stat" \
    | awk '/Printing statistics/,/End of script/'
  echo "PASS: Yosys parsed RTLIL, passed hierarchy/check -assert, and synthesized to iCE40."
fi

if command -v iverilog >/dev/null 2>&1 && command -v vvp >/dev/null 2>&1; then
  echo "--- Icarus Verilog multi-clock CDC simulation ---"
  iverilog -g2012 -Wall -o "$EDA_OUT/fifo_sim.vvp" \
    "$EDA_OUT/DafnyVerifiedAsyncFifo.v" \
    "$EDA_OUT/DafnyVerifiedAsyncFifo_tb.v"
  vvp "$EDA_OUT/fifo_sim.vvp"
fi
