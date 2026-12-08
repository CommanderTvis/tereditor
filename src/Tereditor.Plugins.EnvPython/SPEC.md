---
id: module-plugin-env-python
type: module-design
status: active
title: Python Environment — the workspace .venv in every shell, as a builtin plugin
parent: module-plugin-env
depends-on: [module-plugin-env]
references: [module-plugin-api, submodule-host-plugins]
tags: [plugins, terminals]
---

# Python Environment — the workspace .venv in every shell, as a builtin plugin

## Responsibility

A new worktree starts without what the main checkout had set up. `env-python` (step id `python`, after direnv) gives
terminals, and the agents in them, the workspace's Python environment. It is one step of the workspace environment
pipeline and follows the shape every step has: see [Env](../Tereditor.Plugins.Env/SPEC.md), which also holds the shared limits and checks.

## Behavior

Nothing is created or installed.

- pyenv, always first: a `.python-version` and an existing `$PYENV_ROOT/shims` (default `~/.pyenv`) set
  `PYENV_VERSION` (every version the file lists, joined by `:`, unless an earlier step set it) and `PYENV_ROOT`, put
  the shims on PATH, and report `pyenv <first version>`.
- Then one environment, unless an earlier step already chose `VIRTUAL_ENV` or `CONDA_PREFIX` (direnv's
  `layout python`):
  - An in-project venv: `.venv`, `venv` or `env` holding `pyvenv.cfg` sets `VIRTUAL_ENV` and puts its `bin`
    (`Scripts` on Windows) first on PATH (chip `venv`). This covers venv, virtualenv, uv, pdm, and poetry or pipenv
    configured to keep the environment in the project.
  - A conda prefix: the same directories holding `conda-meta` set `CONDA_PREFIX` and put its `bin` first (chip
    `conda`).
  - An environment kept elsewhere: with no in-project one, a `poetry.lock` asks `poetry env info --path`, and a
    `Pipfile.lock` or `Pipfile` asks `pipenv --venv` (each tool found on PATH, in Homebrew's `bin` or in
    `~/.local/bin`); a returned directory holding `pyvenv.cfg` is activated like a venv. Neither tool is asked to
    create one.

## Trust in a new worktree

No trust is carried over. The only tools run are `poetry env info --path` and `pipenv --venv`, which create nothing. A
venv is not relocatable, so a git-ignored `.venv` copied into a worktree still points at its origin; a worktree
activates only an environment of its own.
