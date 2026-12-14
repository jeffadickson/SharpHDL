#!/usr/bin/env bash
# Replay files emitted by AutomaticRamLoopTests in an isolated Linux run directory.
set -euo pipefail
[[ $# == 1 && -d "$1" ]] || { echo "Supply an existing run directory." >&2; exit 2; }
bench=$(realpath "$(dirname "$0")/automatic-ram-loop.sv")
cd -- "$1"
iverilog -g2012 -s tb -o loop.vvp FirLoop.v UpdateLoop.v "$bench"
vvp loop.vvp
verilator --binary --timing --top-module tb -j 2 FirLoop.v UpdateLoop.v "$bench"
./obj_dir/Vtb
for design in FirLoop UpdateLoop; do
    yosys -l "$design.synth.log" -q -p "read_verilog $design.v; synth_ice40 -top h_$design -json $design.json; check -assert; stat"
    nextpnr-ice40 --hx8k --package ct256 --freq 12 --seed 1214 --json "$design.json" \
        --asc "$design.asc" --report "$design.report.json" --log "$design.route.log"
done
