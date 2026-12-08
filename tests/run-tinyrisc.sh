#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
DOTNET_ROOT="${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}"
if [ ! -x "$DOTNET_ROOT/dotnet" ]; then
  echo "Set DOTNET_ROOT to .NET 10 SDK directory" >&2
  exit 1
fi
python3 tests/check-tinyrisc-assembler.py
python3 examples/TinyRisc/assemble.py examples/TinyRisc/count.asm generated/tinyrisc/count.hex
python3 examples/TinyRisc/test_hello_world_smoke.py
python3 examples/TinyRisc/assemble.py examples/TinyRisc/hello_world.asm generated/tinyrisc/hello_world.hex
python3 examples/TinyRisc/build.py "$DOTNET_ROOT"
"$DOTNET_ROOT/dotnet" build/tinyrisc/TinyRisc.dll --compiled-tinyrisc
for bench in generated/tinyrisc/*_tb.v; do
  iverilog -g2012 -s tb -o build/tinyrisc/test "${bench%_tb.v}.v" "$bench"
  vvp build/tinyrisc/test
done
iverilog -g2012 -s tb_tinyrisc_uart -o build/tinyrisc/hello_uart_test \
  generated/tinyrisc/HelloWorld.v \
  examples/TinyRisc/hello_uart_top.v examples/TinyRisc/hello_uart_tb.v
vvp build/tinyrisc/hello_uart_test

# Independent Core IR RTL backend must pass the identical cycle-by-cycle
# HelloWorld CPU bench and full serial UART top-level bench.
"$DOTNET_ROOT/dotnet" run --project tools/SharpHDL.NativeTinyRisc/SharpHDL.NativeTinyRisc.csproj -c Release -- "$PWD"
iverilog -g2012 -s tb -o build/tinyrisc/native_hello generated/tinyrisc/native/HelloWorld.v generated/tinyrisc/HelloWorld_tb.v
vvp build/tinyrisc/native_hello
iverilog -g2012 -s tb_tinyrisc_uart -o build/tinyrisc/native_uart generated/tinyrisc/native/HelloWorld.v examples/TinyRisc/hello_uart_top.v examples/TinyRisc/hello_uart_tb.v
vvp build/tinyrisc/native_uart

# Yosys structural elaboration checks across legacy and native Core IR Verilog backends.
yosys -q -p "read_verilog generated/tinyrisc/HelloWorld.v examples/TinyRisc/hello_uart_top.v; hierarchy -check -top tinyrisc_hello_top; proc; opt; check -assert"
yosys -q -p "read_verilog generated/tinyrisc/native/HelloWorld.v examples/TinyRisc/hello_uart_top.v; hierarchy -check -top tinyrisc_hello_top; proc; opt; check -assert"
echo "PASS: TinyRisc16 Hello World verification (assembler + JIT + iverilog + 8N1 UART + Native Core IR + Yosys)."
