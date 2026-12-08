---
id: module-plugin-env-mise
type: module-design
status: active
title: mise Environment — mise tools and variables in every shell, as a builtin plugin
parent: module-plugin-env
depends-on: [module-plugin-env]
references: [module-plugin-api, submodule-host-plugins]
tags: [plugins, terminals]
---

# mise Environment — mise tools and variables in every shell, as a builtin plugin

## Responsibility

A new worktree starts without what the main checkout had set up. `env-mise` (step id `mise`, first in the order) gives
terminals, and the agents in them, the workspace's mise tools and variables. It is one step of the workspace
environment pipeline and follows the shape every step has: see [Env](../Tereditor.Plugins.Env/SPEC.md), which also holds the shared limits and checks.

## Behavior

When the workspace has mise configuration (`mise.toml`, `.mise.toml`, `mise.local.toml`, `.mise.local.toml`,
`.tool-versions`, `.config/mise.toml`, `.config/mise/config.toml`, `.mise/config.toml`) and `mise` is found, it
applies `mise env --json`: the tool versions' PATH and the `[env]` table.

In zsh and fish the step also adds `eval "$(mise activate zsh)"` (fish: `mise activate fish | source`) to the shell,
naming mise by absolute path and guarded by `[ -x <path> ]` (fish: `test -x`), so the shell keeps the environment in
sync as it changes directory; the host runs it after the user's own start-up files (see `Terminals.SPEC.md`). On
success it reports a `mise` chip.

mise is a dependency of this plugin, not something it installs. It is found on PATH, at `$MISE_INSTALL_PATH`, or in
`/opt/homebrew/bin`, `/usr/local/bin`, Linuxbrew, MacPorts (`/opt/local/bin`), `~/.local/bin`,
`~/.local/share/mise/bin` or `~/.cargo/bin`. A workspace with mise configuration and no mise is logged and shows a
`mise missing` chip (`brew install mise`); an untrusted configuration shows `mise untrusted`, and a failing
`mise env` shows `mise failed` with its first error line. mise runs against the user's own configuration and data
directory, so a repository's `mise.toml` must not depend on variables only its own wrapper sets, and the tools only
appear once installed in that data directory (`mise install`; this repository's `scripts/mise` uses that default
directory too).

## Trust in a new worktree

mise refuses unreviewed configuration per path. A worktree inherits the default workspace's decision only when every
file of the list above is byte-identical to the default workspace's and `mise env --json` already succeeds there; the
plugin then runs `mise trust` in the worktree and logs it. Anything else stays untrusted and is logged with the
command to run. Edited configuration is never trusted by the plugin.
