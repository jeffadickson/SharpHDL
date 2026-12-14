#!/usr/bin/env bash
# Windows requests run managed instrumentation and AFL on the Linux filesystem.
# Copy the selected source tree, including uncommitted source, without build caches.
set -euo pipefail
case "${1:-}" in scheduled|documentation|z80) ;; *) exit 2 ;; esac
[[ ${2:-} =~ ^[1-9][0-9]{0,3}$ ]] && (( $2 <= 3600 )) || exit 2
test -d /tmp && test -d tools && test -d src && test -d tests && test -d examples || exit 2
command -v afl-fuzz >/dev/null
command -v dotnet >/dev/null
scratch=$(mktemp -d /tmp/sharphdl-wsl-XXXXXX)
test -d "$scratch"
printf 'WSL source snapshot %s\n' "$scratch"
tar --exclude=bin --exclude=obj --exclude=TestResults --exclude=StrykerOutput -cf - global.json src examples tests tools | tar -xf - -C "$scratch"
cd "$scratch"
export DOTNET_PROCESSOR_COUNT=2 SHARPHDL_AFL_TIMEOUT_MS=90000
exec bash "tools/run-$1-fuzz.sh" "$2"
