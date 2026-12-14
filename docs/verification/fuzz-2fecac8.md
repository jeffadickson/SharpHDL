# Managed fuzz qualification, 2026-12-14

RAIL-BUILD-001 and RAIL-MCP-001. Used a native WSL archive of 2fecac8
with the updated launchers, SDK 10.0.402, SharpFuzz.CommandLine 2.2.0 and
AFL++ 4.09c. All three ToolCli workload calls used 180 seconds and a
1,800,000 ms outer timeout. No skipped timeout seeds on the successful runs.
These are managed harnesses on the starting compiler revision. They do
not establish coverage of the new arithmetic scheduler.

| Workload | Seed | Per-input ms | Executions | Corpus | Crashes | Hangs | Linux output under /tmp |
|---|---:|---:|---:|---:|---:|---:|---|
| fuzz.scheduled | 261026 | 90000 | 602 | 74 | 0 | 0 | sharphdl-fuzz-7XvXzd |
| fuzz.documentation | 261026 | 90000 | 373588 | 8 | 0 | 0 | sharphdl-doc-fuzz-2iP5xd |
| fuzz.z80 | 261027 | 10000 | 484 | 13 | 0 | 0 | sharphdl-z80-fuzz-bQS1Dd |

The scheduled dry run at 5000 ms failed because every seed timed out.
An in-place change of the isolated documentation launcher during its first
execution caused a shell parse error. Both attempts were excluded and
retained separately. Replays set SHARPHDL_AFL_TIMEOUT_MS=90000 before
launch. The longer timeout can mask slow inputs. No saved counterexamples
were available to minimize.

Reproduce with the workload registry using seconds=180 and the per-input
override above. Run bash tests/check-railway-shell.sh on Linux. It passed
missing directory, failed scan, clean scan, retained crash and hang, bad
timeout and benchmark failure checks. The new timeout is validated in
100..120000 ms and defaults to 5000 for documentation and scheduling,
10000 for Z80. Launchers now reject saved hangs as well as crashes.
