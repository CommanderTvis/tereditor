---
id: module-plugin-env
type: module-design
status: active
title: Env — the workspace environment pipeline policy and chips, as a builtin plugin
parent: group-plugins-environment
references: [module-plugin-api, submodule-host-plugins, submodule-ui-plugins]
tags: [plugins, terminals]
---

# Env — the workspace environment pipeline policy and chips, as a builtin plugin

## Responsibility

What a workspace's shells start with is invisible and, in a new worktree, missing. `Env` (`env`, shown as
"Environment", enabled by default, category Environment, not headless) owns the abstraction of the workspace
environment; the mise, direnv, Python, JavaScript and JVM plugins are its dependents, each providing one step. It owns:

- Order, by step id (`IWorkspaceEnvironmentPolicy.Rank`, `EnvContract.StepOrder`). The steps run mise, direnv, Python,
  JavaScript, JVM, so direnv sees mise's tools and the project's own binaries end up first on PATH. A step id the policy
  does not know runs last; ties go by plugin id.
- Chips: under each terminal, one chip per step report, in the order the steps ran, hidden while none applies.
  A chip reads like `mise`, `direnv`, `venv`, `pyenv 3.12.1`, `node 20.11.1`, `JDK 21.0.2-tem`; its tooltip holds what the
  step said and `Sets <variables>`. The step supplies the chip data (label, detail, variables it set); `Env` keeps the
  last list per workspace. Each chip carries the id of the plugin whose step applied it and is the strip's chip kind
  `env/<pluginId>` (listed by its label), so the terminal's gear menu can hide, say, the mise chip alone.
  A chips row (`EnvChipsRow`) subscribes to the chip data only while it is in the visual tree and drops the
  subscription when it leaves, so a closed chat or terminal is not kept by its chips (`--memory-leaks`).

Merge, failure and timeout rules are fixed by the host's mechanism, not by the policy: each step sees the earlier
steps' edits, the result is the variables that differ from the host's own, PATH entries a step adds go in front, a
removed variable affects later steps only, a step that throws is logged against its plugin and skipped, and a shell
waits at most 10 seconds (tools 30 seconds) before it starts with the last good result
([Plugins](../Tereditor.Host.Core/Plugins.SPEC.md#workspace-environment-pipeline-h22-h23)).

It does not spawn processes or read project files: the steps do, through the host. The mechanism stays in
Host.Core, because terminals need the environment before plugin UI loads (startup performance).

## Hooks

H22 (the policy and the resolution observer), H23 (a step, on each dependent), W11 (the chips accessory, also offered
per workspace) and the state channel `changed` (keyed by `workspaceId`, snapshot `get`, published only when the chips
differ). Three projects: `Contract` (`Tereditor.Plugins.Env`), `Host` (`Tereditor.Plugins.Env.Host`) and `UI`
(`Tereditor.Plugins.Env.UI`, which builds its chips with the shared terminal fact chips of `Tereditor.Plugins.Agent.UI`
and `Tereditor.Plugins.UI.Kit`).

## Steps

Each dependent (`env-mise`, `env-direnv`, `env-python`, `env-javascript`, `env-jvm`) follows one shape:

- It is builtin, enabled by default, not headless, refused on a pure web host, and `dependsOn` `env`, so it goes off
  with `Env`. It is independent of the other steps: turning one off leaves the rest working.
- It registers exactly one step (`WorkspaceEnvironmentStep`, Plugin API H23) with the id in its contract's `StepId`.
  With nothing to apply it runs nothing and reports nothing.
- It has no UI half and no setting; Settings › Plugins is the off switch.
- Two projects: `Contract` (`Tereditor.Plugins.Env<Name>`: manifest, empty settings, the step id) and `Host`
  (`Tereditor.Plugins.Env<Name>.Host`). The namespace avoids `Environment`, which would shadow `System.Environment`.
- A tool it needs is found on PATH or in a well-known directory, because an app started from the dock or Finder has
  only the system's PATH. It installs nothing.

## Switching off

Switching `Env` off switches its dependents off with it (the settings cascade); workspaces then launch with the plain
environment and no chips. Turning `Env` back on does not bring the dependents back. Chips describe the last resolution
of a workspace, not one shell: a shell that started earlier keeps the environment it was given.

## Limits

- A workspace whose first resolution has not finished shows no chips until it does.
- Chips are read-only.
- A login shell's own start-up files run after the host passes the environment. On macOS `path_helper` can move
  system directories ahead of contributed PATH entries until the user's shell hook re-applies them.
- Only terminals, the agents in them and commands a plugin runs through `ShellEnvironmentAsync` get this environment;
  language servers and other processes the host starts itself do not.

## Verification

`--environment` (gate case `environment`), shared by all environment plugins: fake `mise`, `direnv` and `poetry`
scripts on PATH and a fake home (none of the real tools is a prerequisite of the checks), composition order, an unknown
step id last, chips in step order with `Sets …`, trust inheritance, each plugin working alone, the `Env` cascade, and a
real `/bin/sh` whose first shell has the result. The real tools' JSON formats were taken from their documentation and
not run against the real binaries here.
