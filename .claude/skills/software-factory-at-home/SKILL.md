---
name: software-factory-at-home
description: >-
  Type-check C# / .NET and Kotlin / Gradle with `sfah check` after every edit
  instead of running `dotnet build` or `./gradlew`, and run the tests of a C#
  change with `sfah test`. A check never replaces the tests. Use it before you
  build, type-check or test a C# or Kotlin project, including in a new git
  worktree, and before you split such work across subagents.
---

# Software factory at home

`sfah check` answers "does this C# or Kotlin compile?" without building. It runs the
project's own compiler in a daemon whose cache is shared by all git worktrees.

## Find sfah

    command -v sfah || ls ~/.local/bin/sfah

If only the second one finds it, `~/.local/bin` is not in PATH: write
`~/.local/bin/sfah` instead of `sfah` in every command, and do not edit shell
files. If neither does, install it now, before the first check, by following
[setup.md](setup.md) next to this file. The user agreed to that by adding this
skill. If that is refused or fails, work with `dotnet build` or `./gradlew` and tell the user
in one line; do not try other ways to install.

## Pinned toolchain

Before the first command look in the repository root for a way it pins its tools:
`mise.toml`, `.mise.toml`, `.tool-versions`, `flake.nix`, `shell.nix`,
`devenv.nix`, `.sdkmanrc`, `global.json`, `gradle/wrapper`.

- The project pins the .NET SDK with mise or Nix and has Software Factory at Home
  turned on there (see [setup.md](setup.md), "Substitute dotnet"): `dotnet build` and
  `dotnet test` are served by sfah, with the same output and exit code. Call them as
  usual, inside the environment that pins the SDK: `mise exec -- dotnet build`,
  `nix develop -c dotnet test`. In a shell where mise is activated, plain
  `dotnet build` does the same. Check which one you have with
  `mise exec -- which dotnet` or `nix develop -c which dotnet`: the answer ends in
  `.sfah/front/dotnet`.
- mise shims (a PATH entry `~/.local/share/mise/shims`, without activation) do not
  go through sfah: `dotnet build` from them runs the stock SDK. Use `mise exec --`
  there.
- The checks `sfah check` and `sfah test` run the same way inside that environment:
  `mise exec -- sfah check`, `nix develop -c sfah check`.
- A pinned environment that is not turned on, asdf, SDKMAN! and `global.json`
  never substitute `dotnet`, and neither does the Gradle wrapper for C#. Use
  `sfah check` for checks and `dotnet build` for builds, as below.

## Check instead of build

While you edit, only type-check: do not run `dotnet build` to see whether the
code compiles. A check is not a test. Before you say that a change works, run the
tests that cover it (see Tests below). Build only when you need the result: the
program or an artifact.

After each edit that touches C#, Kotlin or project files, run from the repository root:

    sfah check

It restores packages and takes the nearest solution or project by itself; you
do not need to build first. `sfah check App/App.csproj` checks that project and
what it references, not what depends on it, so after changing an API check the
whole solution.

Adding or deleting a file, or editing a project file, makes the next check run
MSBuild, which is slow in a large solution. Create all the new files first, then
check.

In a project with many analyzers a check after an edit can take tens of
seconds: all analyzers of the changed project run again. Wait for it; a full
build takes longer.

Diagnostics are ordinary `csc` lines, errors first, at most 30 (`--limit 0`
shows all). The last line is a summary. Some notes of the compiler worker are
still in Russian; rely on the exit code, or use `--json`.

| Exit | Meaning | Do |
|---|---|---|
| 0 | compiles | go on; no `dotnet build` to confirm it |
| 1 | compile errors | fix what is printed |
| 2 | the check could not run; says nothing about the code | do what it prints as the next step; if that is not possible, use `dotnet build` or `./gradlew classes` |

### Kotlin

The same command checks a Gradle build with Kotlin. In a repository with both
languages it checks both. The rest of this file about `dotnet`, `sfah link` and
`sfah verify` is for C# only.

- It compiles main sources, not tests. After editing tests run them, or
  `./gradlew testClasses`.
- "These are the first errors" means that other files may have more. Fix what is
  printed and check again; `sfah check --limit 0` waits for all of them.
- "slow, because Gradle did this check" is a correct answer. The line says why;
  do not change the project to avoid it. Unless you pass `--no-cache`, warnings
  are only from the files that were compiled again.
- The first check in a repository, and the first after a change to build scripts
  or what they read, asks Gradle and is slow. Then edits are fast, in every
  worktree.

In a git worktree, do not use `git stash` to compare with the old code: all
worktrees share one stash, and another agent can take your changes. Make a
second worktree of `HEAD` instead.

## When you still need a full build

- To run the program. `dotnet run` builds by itself, so do not run
  `dotnet build` before it. It runs the stock build, also in a project with the
  stand-in on.
- To produce an artifact that goes somewhere: `dotnet publish`, `dotnet pack`.
- `check` runs analyzers and suppressors and reports their diagnostics as
  `dotnet build` does, but it runs no code after compilation (custom MSBuild
  targets, publish, pack). If your change can break those, run `dotnet build`
  once at the end.

## Builds through the daemon

After the first `sfah check` that ran (exit 0 or 1), run once per repository,
without asking:

    sfah link

From then on `dotnet build`, `dotnet test` and `dotnet run` in this git
repository and all its worktrees compile through the same daemon, and fall back
to the stock compiler if it cannot. No file of the repository changes, and
other repositories build as before, so link only the one you work in. `sfah
unlink` undoes it; `-p:SfahDisabled=true` skips it for one build. Outside git
`sfah link` exits 2: go on with `sfah check` alone.

`sfah doctor` says why a build does not go through the daemon (exit 1 also
means just "not linked"). To update or remove the program, see
[setup.md](setup.md).

## Trust

Do not clean caches. If a result looks wrong, run `sfah check --no-cache`; if
it still does, `sfah verify` compares with the stock compiler (slow), exit 1
means they differ. Report that to the user.

## Tests

Every change of behaviour needs a test run. Run the tests your change can affect,
and the full suite once before merging into the main branch.

For C#, after `sfah check` is clean, from the repository root:

    sfah test tests/App.Tests --filter FullyQualifiedName~Orders

It builds what changed and runs the chosen tests, so do not run `dotnet build`
first. Exit 0 passed, 1 errors in the code, 2 the tests could not run (use
`dotnet test`), 3 tests failed, 4 still running: run the same command again.

For Gradle, run `./gradlew test --tests <pattern>`.

## Parallel work

Give each piece that touches different files its own git worktree and
subagent, and tell each to use this skill. Do not queue their checks. Merge one
piece at a time, run `sfah check` after each merge, then remove the worktrees.
