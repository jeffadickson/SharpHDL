#!/usr/bin/env bash
set -euo pipefail

DAFNY="${1:-dafny}"
Z3_PATH="${Z3_PATH:-/usr/bin/z3}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TMP_DIR="$(mktemp -d /tmp/sharphdl-dafny-stdlib.XXXXXX)"
trap 'rm -rf "$TMP_DIR"' EXIT

echo "--- Dafny verification: RoundRobinArbiter + StreamSkidBuffer + WishboneInterconnect + ElasticPipeline + UartFraming + PipelineRetiming + Axi4BurstMaster + StreamDataflow + SchedulingInvariants + GateNetlistAig + FourStateLogic ---"
"$DAFNY" verify --solver-path "$Z3_PATH" --verification-time-limit 15 \
    "$SCRIPT_DIR/RoundRobinArbiter.dfy" \
    "$SCRIPT_DIR/StreamSkidBuffer.dfy" \
    "$SCRIPT_DIR/WishboneInterconnect.dfy" \
    "$SCRIPT_DIR/ElasticPipeline.dfy" \
    "$SCRIPT_DIR/UartFraming.dfy" \
    "$SCRIPT_DIR/PipelineRetiming.dfy" \
    "$SCRIPT_DIR/Axi4BurstMaster.dfy" \
    "$SCRIPT_DIR/StreamDataflow.dfy" \
    "$SCRIPT_DIR/SchedulingInvariants.dfy" \
    "$SCRIPT_DIR/GateNetlistAig.dfy" \
    "$SCRIPT_DIR/FourStateLogic.dfy"

echo "--- Dafny C# oracle translation ---"
"$DAFNY" translate cs --no-verify --output "$TMP_DIR/StdlibOracles" \
    "$SCRIPT_DIR/RoundRobinArbiter.dfy" \
    "$SCRIPT_DIR/StreamSkidBuffer.dfy" \
    "$SCRIPT_DIR/WishboneInterconnect.dfy" \
    "$SCRIPT_DIR/PipelineRetiming.dfy" \
    "$SCRIPT_DIR/Axi4BurstMaster.dfy" \
    "$SCRIPT_DIR/StreamDataflow.dfy" \
    "$SCRIPT_DIR/SchedulingInvariants.dfy" \
    "$SCRIPT_DIR/GateNetlistAig.dfy" \
    "$SCRIPT_DIR/FourStateLogic.dfy"

echo "--- .NET boundary oracle cross-check (Interpreter + 64-bit JIT + 4-state) ---"
dotnet run --project "$SCRIPT_DIR/stdlib-check/StdlibCheck.csproj" -c Release -p:DafnyGeneratedDir="$TMP_DIR"
