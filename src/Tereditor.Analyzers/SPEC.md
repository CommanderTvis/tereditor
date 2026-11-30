---
id: module-threading-analyzers
type: module-design
status: active
title: Threading gates — build errors for blocking waits, unscheduled continuations and async void
parent: group-platform
---

# Threading gates

## Responsibility

Breaking one of these rules fails every build that compiles code under `src/`: the solution, Android, Browser, publishes
and the Mono second compile. `Threading.targets` (imported by `Directory.Build.targets`) gives each such project the
rules. Tests, scripts and benchmarks are not gated: they are console programs that block on purpose. The four Android
sources that `tests/Tereditor.Checks` links are gated only in the Android build.

| Rule | Fails on | From |
|---|---|---|
| RS0030 | `Task.Wait`, `WaitAll`, `WaitAny`, `.Result` of `Task<T>` and `ValueTask<T>`, `GetResult` of every task awaiter, `Thread.Sleep` (`BannedSymbols.Threading.txt`) | `Microsoft.CodeAnalysis.BannedApiAnalyzers` |
| CA2008 | `ContinueWith` and `TaskFactory.StartNew` without a `TaskScheduler` | the SDK's analyzers |
| TDT001 | `async void` without an event handler's signature | this project |
| TDT002 | a suppression of the three rules above (`SuppressMessage`, `UnconditionalSuppressMessage` or a pragma) without a reason, or covering too much | this project |
| TDT003 | one of those rules turned off or lowered | this project |
| TDT004 | a banned entry that names nothing, which the banned API analyzer would ignore | this project |

TDT002 to TDT004 cannot be suppressed. A build that turns the analyzers off (`RunAnalyzers`, `RunAnalyzersDuringBuild`,
`EnableNETAnalyzers`) fails too, and so does one that compiles without the banned API analyzer, the SDK's analyzers or
this project (`Threading.targets`), since the severities alone would then report nothing.

Not covered: waits through other types (`SemaphoreSlim.Wait`, `WaitHandle.WaitOne`, `Thread.Join`,
`Process.WaitForExit`), blocking inside libraries, reflection and contended locks. CA2008 does not read generated code.
Nothing notices an allowlist entry whose member no longer breaks a rule: delete it with the site.

## async void

Allowed only where nothing else fits the signature: two parameters, the first `object`, the second event data (any
`EventArgs`) or, on a declared method, with the first named `sender`; a lambda that becomes an `EventHandler<T>`; an
override or explicit implementation of a `void` member from another assembly that takes one `EventArgs`.

## The allowlist

An allowed site states why. Two forms pass TDT002:

- a pragma around the one site: `#pragma warning disable RS0030 // reason`, restored by name within 12 lines;
- in a project's `ThreadingAllowlist.cs`, an assembly `SuppressMessage` with `Scope = "member"`, a `Target` that names
  one existing member, and a `Justification`.

`ThreadingAllowlist.cs` holds only sites that another threading slice will change, with the justification
`threading slice pending`, so that slice's files stay untouched until it removes the site and the entry. A member entry
also allows a new violation in the same member, so no other reason belongs there.

A task that has already ended is read with `CompletedResult()` in the host core (`CompletedTasks.cs`), which throws
instead of waiting.

## Verification

`--threading-gates` (a merge gate case) holds the banned list to every blocking overload of the pinned SDK, then builds
a throwaway project under a copy of the shared build files. It breaks every banned entry and every other rule once and
requires exactly those errors, then turns a gate off in each of the ways above and requires the failure.

Verified on 2026-11-29 (Linux): the Release solution build is green with the gates on. One of each banned form in a real
library (`Tereditor.Host.Abstractions`) fails its build with RS0030, CA2008 and TDT001. Each of the 25 member entries
in the four `ThreadingAllowlist.cs` files still covers a violation: emptying the files fails those builds on all 25
members. `--threading-gates` fails when the `UnconditionalSuppressMessage` match, the analyzer presence error, a banned
line, the banned API analyzer reference, the CA2008 severity or TDT001's method registration is removed.
Since 2026-11-30 the Claude Code host has no allowlist: its restructured chat start no longer blocks, so 24 entries
in three files remain.
The Browser build passes with the gates, and a banned wait and an `async void` under `#if BROWSER` in
`Tereditor.UI` fail it. The Android build was not run: the Android project evaluates with the gates on, and its own
sources hold none of the banned forms (a text search).
