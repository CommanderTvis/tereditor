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
rules. Tests, scripts and benchmarks are not gated: they are console programs that block on purpose.

| Rule | Fails on | From |
|---|---|---|
| RS0030 | `Task.Wait`, `WaitAll`, `WaitAny`, `.Result` of `Task<T>` and `ValueTask<T>`, `GetResult` of every task awaiter, `Thread.Sleep` (`BannedSymbols.Threading.txt`) | `Microsoft.CodeAnalysis.BannedApiAnalyzers` |
| CA2008 | `ContinueWith` and `TaskFactory.StartNew` without a `TaskScheduler` | the SDK's analyzers |
| TDT001 | `async void` without an event handler's signature | this project |
| TDT002 | a suppression of the three rules above without a reason, or covering too much | this project |
| TDT003 | one of those rules turned off or lowered | this project |
| TDT004 | a banned entry that names nothing, which the banned API analyzer would ignore | this project |

TDT002 to TDT004 cannot be suppressed. A build that turns the analyzers off (`RunAnalyzers`, `EnableNETAnalyzers`) fails too.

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
