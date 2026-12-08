---
id: module-plugin-env-direnv
type: module-design
status: active
title: direnv Environment — the .envrc environment in every shell, as a builtin plugin
parent: module-plugin-env
depends-on: [module-plugin-env]
references: [module-plugin-api, submodule-host-plugins]
tags: [plugins, terminals]
---

# direnv Environment — the .envrc environment in every shell, as a builtin plugin

## Responsibility

A new worktree starts without what the main checkout had set up. `env-direnv` (step id `direnv`, after mise) gives
terminals, and the agents in them, the workspace's `.envrc` environment. It is one step of the workspace environment
pipeline and follows the shape every step has: see [Env](../Tereditor.Plugins.Env/SPEC.md), which also holds the shared limits and checks.

## Behavior

When the workspace has an `.envrc` and `direnv` is found (on PATH, in `/opt/homebrew/bin`, `/usr/local/bin`,
Linuxbrew, `/opt/local/bin`, `~/.local/bin` or `~/.nix-profile/bin`), it applies `direnv export json` (a null value
removes the variable from the step's copy). It runs after mise, so `use mise` sees the same tools; nix and devenv
setups work through the `.envrc`.

In zsh and fish the step also adds `eval "$(direnv hook zsh)"` (fish: `direnv hook fish | source`) to the shell,
naming direnv by absolute path and guarded by `[ -x <path> ]` (fish: `test -x`), so the shell keeps the environment in
sync as it changes directory; the host runs it after the user's own start-up files (see `Terminals.SPEC.md`). On
success it reports a `direnv` chip.

A workspace with an `.envrc` and no direnv shows a `direnv missing` chip, a blocked one `direnv blocked` (with the
`direnv allow` to run) and a failing export `direnv failed` with its first error line.

## Trust in a new worktree

direnv refuses an unreviewed `.envrc` per path. The step reads `direnv status --json`; for a blocked `.envrc` that is
byte-identical to the default workspace's and allowed there, it runs `direnv allow` in the worktree and logs it.
Anything else stays blocked and is logged with the command to run. A denied `.envrc` is left alone: nothing is applied
and no chip shows.
