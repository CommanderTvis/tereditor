---
id: module-plugin-env-jvm
type: module-design
status: active
title: JVM Environment — the workspace's chosen JDK in every shell, as a builtin plugin
parent: module-plugin-env
depends-on: [module-plugin-env]
references: [module-plugin-api, submodule-host-plugins]
tags: [plugins, terminals]
---

# JVM Environment — the workspace's chosen JDK in every shell, as a builtin plugin

## Responsibility

Gradle, Maven and agents in a terminal build with whichever `JAVA_HOME` their shell has, so a worktree whose project
pins another JDK builds with the wrong one. `env-jvm` (step id `jvm`, last in the order) points `JAVA_HOME` and PATH
at the JDK the workspace chooses. It is one step of the workspace environment pipeline and follows the shape every step
has: see [Env](../Tereditor.Plugins.Env/SPEC.md), which also holds the shared limits and checks.

## Behavior

- A `JAVA_HOME` an earlier step (mise, direnv) set is kept and the step does nothing; one the host inherited is
  replaced.
- `.sdkmanrc`: its `java=<identifier>` line names the sdkman candidate `candidates/java/<identifier>` under `$SDKMAN_DIR`,
  else `~/.sdkman`, else Homebrew's sdkman (`<prefix>/opt/sdkman-cli/libexec` for `/opt/homebrew`, `/usr/local` and
  Linuxbrew), because an app started from the dock has no `SDKMAN_DIR`.
- Otherwise `.java-version`: its first entry names a jenv version (`$JENV_ROOT/versions/<name>`, default `~/.jenv`),
  whose link is followed to the JDK's home; a name jenv does not have selects the highest sdkman candidate it is a
  prefix of, comparing numbers as numbers (`21` selects `21.0.10-tem` over `21.0.5-tem`).
- A candidate counts only when its `bin/java` exists. The choice sets `JAVA_HOME`, puts its `bin` first on PATH and
  reports `JDK <directory name>`.
- A choice that is not installed selects nothing and the log says so, with `sdk env install` for sdkman.
- Nothing is installed or downloaded. JDKs managed through `.tool-versions` or `mise.toml` arrive through the mise
  plugin.

## Limits

- Language servers do not get this environment (see [Env](../Tereditor.Plugins.Env/SPEC.md)); an IntelliJ or Kotlin server's own project JDK
  (`projectJdk`, `defaultSdk`) is resolved separately.
- Only sdkman and jenv are read; other JDK locations (`/Library/Java/JavaVirtualMachines`, `~/.jdks`) are reached only
  through a jenv link.

## Verification

In `--environment`: a fake home with sdkman candidates and a jenv link covers `.sdkmanrc`, a jenv name, a prefix
match, an uninstalled choice, Homebrew's sdkman, an earlier step's `JAVA_HOME` kept and a host-inherited one replaced.
