---
id: module-plugin-lsp-python
type: module-design
status: draft
title: Python (Pyright) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Python (Pyright) language server plugin

`lsp-python` ships enabled and depends on `code-intelligence`. Its host half, `PythonPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `python`: Pyright · Microsoft, version `1.1.414`.
- Launch: `pyright-langserver --stdio` on Bun.
- Files: `.py`, `.pyi`; alias `py`.
- Source: `pyright@1.1.414` from the embedded lockfile (`Locks/`).
- Needs: `bun`. Imports resolve from the project's Python environment.
- Manifests: `pyrightconfig.json`, `pyproject.toml`, `setup.py`, `setup.cfg`.
- Settings: `python.pythonPath`, `python.analysis.extraPaths`, `python.analysis.typeCheckingMode`,
  `python.analysis.diagnosticMode`, `python.analysis.useLibraryCodeForTypes`, `python.analysis.stubPath`.
- Hosts: headless yes; refused on a pure web host.
