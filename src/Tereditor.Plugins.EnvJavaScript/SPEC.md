---
id: module-plugin-env-javascript
type: module-design
status: active
title: JavaScript Environment — node_modules/.bin on PATH in every shell, as a builtin plugin
parent: module-plugin-env
depends-on: [module-plugin-env]
references: [module-plugin-api, submodule-host-plugins]
tags: [plugins, terminals]
---

# JavaScript Environment — node_modules/.bin on PATH in every shell, as a builtin plugin

## Responsibility

A new worktree starts without what the main checkout had set up. `env-javascript` (step id `javascript`, after
Python) puts the workspace's JavaScript runtime and its own binaries on PATH for terminals and the agents in them. It is
one step of the workspace environment pipeline and follows the shape every step has: see [Env](../Tereditor.Plugins.Env/SPEC.md), which also holds the
shared limits and checks.

## Behavior

Applied in this order, each putting its directory first on PATH, so the project's own binaries end up first:

- Deno: a `deno.json`, `deno.jsonc` or `deno.lock` and an existing `$DENO_INSTALL/bin` (default `~/.deno/bin`);
  chip `deno`.
- Bun: a `bun.lock`, `bun.lockb` or `bunfig.toml` and an existing `$BUN_INSTALL/bin` (default `~/.bun/bin`); chip
  `bun`.
- Node: a `package.json` with a `volta` object and an existing `$VOLTA_HOME/bin` (default `~/.volta/bin`) puts Volta's
  shims on PATH and sets `VOLTA_HOME` (chip `volta`); otherwise a `.nvmrc` or `.node-version` selects the highest
  installed nvm (`$NVM_DIR/versions/node`, default `~/.nvm`) or fnm (`<dir>/node-versions` under `$FNM_DIR`,
  `~/.local/share/fnm` or `~/Library/Application Support/fnm`) version (chip `node <version>`). A number is a version
  prefix; for nvm the aliases work too: `node` and `stable` (the newest installed), `lts/*` (the newest LTS line),
  `lts/<name>`, `default` and any other alias file under `$NVM_DIR/alias`, followed through aliases of aliases. A
  selected nvm version also sets `NVM_BIN`. An unknown alias or a version that is not installed selects nothing. nvm
  itself is a shell function, so nothing is run: the alias files and version directories are read.
- `node_modules/.bin` (npm, pnpm, yarn's node-modules linker and bun); chip `node_modules`. Yarn Plug'n'Play has no
  directory to add.

## Trust in a new worktree

No tool runs, so there is no trust to carry over.
