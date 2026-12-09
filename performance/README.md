# macOS startup and initial RAM

This toolkit publishes a separate Release NativeAOT app and host, as the packages ship them, launches a reproducible
workspace with isolated state, measures startup and RAM, and writes raw observations plus an offline
HTML report. It does not replace `artifacts/tereditor.app` or use your normal tereditor profile.

Run from this checkout on macOS with the local .NET SDK, Xcode command-line tools, and AC power:

```sh
scripts/mise run perf -- publish
scripts/mise run perf -- measure
scripts/mise run perf -- diagnose
```

`DOTNET=/absolute/path/to/dotnet` selects an existing SDK when a worktree has no local SDK.
Publishing and diagnostic tool restoration require network access on first use. The diagnostic
manifest pins `dotnet-trace` and `dotnet-counters` locally; no global tools are installed.
Launching the actual graphical app needs a logged-in macOS desktop. WindowServer probing does
not capture the screen or require a screenshot of other applications.

The default measurement performs one excluded warm-up and ten fresh launches for each of embedded
and remote mode. Remote starts a new local host and waits for its readiness before launching the UI.
Each launch gets its own profile and host state. Agents are not launched and no terminal is created
implicitly. The tiny signed Git bundle in `fixture/` supplies the same two-file workspace; its bundle,
commit, tree and file hashes are verified. No runtime commit or signing override is needed.

```sh
scripts/mise run perf -- measure --warmups 1 --repetitions 10 --modes embedded,remote --memory-delay-ms 5000 --output artifacts/performance/current
scripts/mise run perf -- report --input artifacts/performance/current/results.json --baseline artifacts/performance/baseline/results.json --output artifacts/performance/comparison
scripts/mise run perf -- self-test
```

Use a new output directory per run. Outputs default to `artifacts/performance/<command>-<time>/`.
`publish` uses only `artifacts/performance/build/`. Measurement checks every published-file hash
against its build manifest and verifies that the output is NativeAOT; a changed output requires a new publish.
The report contains the manifest, source commit/dirty state, SDK/RID (the SDK names the runtime a NativeAOT binary links), machine, sample statuses and
per-process memory. Dirty builds are explicitly identified; they are not represented as clean commits.

## Measurement contract

`t0` is the harness's monotonic timestamp immediately before the first target launch. Milestones are
independent; their order is not assumed:

- `first-window`: WindowServer first lists an onscreen normal window at least 300 × 200. The native
  probe polls every 10 ms, starting after process launch; helper startup can add detection latency.
  This is not the first painted pixel.
- `first-content-rendered`: completion of the first workbench content composition batch is observed after it rendered.
  Scheduling latency is included; this is not an exact render-thread timestamp or physical screen presentation. If rendering is unavailable or fails, the
  raw marker retains that status and no successful time is invented.
- `workspace-layout`: workspace mounting and the layout pass completed; files and Git may still load.
- `workspace-ready`: the initial file cache and Git snapshot/branch catalog have been applied.
  Gitless workspaces can complete successfully. Errors invalidate the sample. Background workspace
  statistics, spec scans, agent initialization and arbitrary document loading are outside this boundary.

RAM is measured five seconds **after workspace-ready**, not five seconds after launch. Actual
snapshot time is retained; a snapshot more than 500 ms late is invalid. The native probe reads
`proc_pid_rusage` physical footprint and resident bytes per target and live descendant, validating
process identity around each read. Inaccessible/missing targets invalidate the sample. PIDs whose
parent information could not be classified are retained as exclusions; short-lived descendants that
exit before the snapshot are not included. Snapshots are not atomic across PIDs. Neither memory
measure proves physical GPU residency.

Runtime/profiler injection overrides (`COMPlus_*`, `CORECLR_*`, `COR_*`, `DYLD_*` and runtime-affecting `DOTNET_*`) are rejected before launch; variable values are withheld. Routine SDK/CLI location settings are allowed.

Headline launches enable lightweight milestone logging and one extra render-batch request. They
exclude EventPipe tracing and counters, whose overhead would contaminate startup/RAM comparisons.
Filesystem caches are warmed, not flushed. AC is checked before and after each launch. This small
fixture is a reproducible regression workload, not a claim about all user projects.

All observations, failed attempts and warm-ups remain in `results.json`; only successful measured
samples enter aggregates. Means, sample standard deviations, medians and ranges are displayed.
The first-window chart partitions measured wall time from UI launch through managed entry, Avalonia bootstrap, app resources/services, window construction and OS observation. A nested table measures Avalonia’s windowing, Skia and text-shaping initialization callbacks without adding them twice. These boundaries locate expensive phases; they do not isolate pure CLR or total Skia/GPU cost. Early marks are buffered until later workspace logging. The separate milestone chart retains endpoint uncertainty and a report section explains controlled baselines still needed. The v2 instrumentation contract cannot be compared with v1 baselines. Single-sample standard deviation is unavailable. Baseline comparisons require the same schema,
measurement contract, machine, SDK, target runtime, RID, workload, modes and RAM delay; they are descriptive rather
than significance tests. Optional `report --max-startup-regression-percent N` and
`--max-memory-regression-percent N` fail when the workspace-ready or total physical-footprint mean, respectively, increases beyond that percentage;
these opt-in limits require `--baseline` and are not statistical significance tests. CLI output explains each gate and `comparison.json` retains its verdict. Incomplete or failed measured launches/warm-ups invalidate gates rather than passing on the successful subset. Historical report numbers from other projects are not imported as baselines.

## Diagnostic outputs

`diagnose` performs a separate embedded launch using the same published binaries and fixture:

- `startup.nettrace`: startup EventPipe trace with managed thread sampling and common runtime events.
- `startup.speedscope.json`: converted managed stack samples, suitable for Speedscope.
- `hot-methods.txt`: the .NET trace tool's top-method report.
- `runtime-counters.json`: five seconds of runtime counters starting after workspace readiness.
- `report.html`: managed stack visualization, hot methods, caveats and artifact links.
- `diagnostic.json`, `trace.log`, `counters.log`: provenance and original collection output.

Startup tracing can suspend the runtime and adds observer overhead. Managed thread sampling includes
waiting threads; it is not precise on-CPU time, native stack profiling or a GPU memory measurement.
GC heap counters and working set are not substituted for physical footprint. Heap dumps are deliberately
outside this startup/RAM workflow because collection can force a GC. The trace report describes the
instrumented run only and is never merged into measurement aggregates.

The runner terminates only its own isolated target process groups, including the traced app, and
removes temporary profiles and workspace copies. It retains requested reports and raw evidence.

Primary tool references: [dotnet-trace](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-trace),
[dotnet-counters](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-counters),
[runtime metrics](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/built-in-metrics-runtime),
[macOS resource accounting](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/sys/resource.h).

The runner does not enforce CPU affinity, desktop quiescence or thermal isolation. Results from a shared development Mac are exploratory baselines; background desktop activity can contribute to variation.

## Memory settings

The macOS footprint by category, its levers and the next Mac measurement: [memory-budget.md](memory-budget.md).

The desktop app and the standalone host import `DesktopGc.props`, so every packaged NativeAOT binary is compiled with
`System.GC.ConserveMemory=5` (the Server and hard-limit settings stay off; Android and Browser do not import it;
`System.Runtime.TieredPGO=false` only mattered to the JIT builds). `check:packaged` fails when a packaged macOS or Linux binary
lacks the setting (`--gc-settings` and `--packaged` check it). `IdleMemoryTrim` additionally runs one blocking, compacting
`GC.Collect(2, Aggressive)` per quiet period (30 s without input and under 5% of a core, never in the first 60 s). A busy
app nobody uses (an agent terminal streaming output kept it above 5% of a core, so the trim never ran) trims after 2 minutes
without input, then again only after 10 minutes and 64 MB of regrowth. On a heap shaped like the one the Mac counters showed
(gen2 and LOH with about 50 MB free between live objects) `--memory-workload` measured committed 241 MB to 102 MB and a 102 ms
pause on a Linux VM; the pause stalls a streaming terminal once, while nobody has touched the app for 2 minutes. Each trim
also asks Skia to free the GPU resources no frame used for 30 s (on by default since 2026-12-08; memory switch
`TEREDITOR_MEMORY_GPU_PURGE_SECONDS`, `off` turns it off; scripts/README.md, Memory switches).

Measured on an Apple-silicon Mac, Release, isolated profile, this checkout as the workspace:

- Startup, `workspace-ready` median of 5 launches from `managed-entry`: default 1031 ms, ConserveMemory=5 1014 ms, ConserveMemory=7 1031 ms, TieredPGO off 985 ms. Debug build: 1.5 to 5.0 s (3 launches, noisy), median 2.9 s.
- Fresh app, physical footprint 20 s after launch (median of 2 to 3): Debug 270 MB, Release 256 MB; no GC option moves it by more than noise, because a fresh app has nothing to return.
- Long-session emulation (a console workload with 430 MB live small objects, 60 MB live large objects and about 10 MB/s of churn, 90 s of use then idle; one run per variant, so indicative): committed heap after use, default 789 MB (384 MB fragmentation), ConserveMemory=5 657 MB, ConserveMemory=7 602 MB, non-concurrent GC 730 MB with total pause 4.4 s against 2.0 s, so it was rejected.
- The idle compaction took 100 to 150 ms once and cut the committed heap from 758 MB to 366 MB (fragmentation 369 MB to 0); worst GC pause stayed near 113 to 152 ms.

Switch back to a Debug build with `TEREDITOR_CONFIGURATION=Debug scripts/mise run dev`. The first Release `dev` build compiles everything once (about 12 minutes on a cold tree here, native libraries only when their inputs changed); later runs rebuild incrementally in seconds.
