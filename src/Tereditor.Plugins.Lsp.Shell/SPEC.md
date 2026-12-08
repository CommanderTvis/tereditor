---
id: module-plugin-lsp-shell
type: module-design
status: draft
title: Shell (Bash LS) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Shell (Bash LS) language server plugin

`lsp-shell` ships enabled and depends on `code-intelligence`. Its host half, `ShellPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `shell`: Bash Language Server · bash-lsp project, version `5.8.1`.
- Launch: `bash-language-server start` on Bun.
- Files: `.sh`, `.bash`, `.zsh`, `.bashrc`, `.zshrc` (language id `shellscript`); aliases `bash`, `sh`.
- Source: `bash-language-server@5.8.1` from the embedded lockfile (`Locks/`).
- Needs: `bun`.
- Manifests: `.bash-language-serverrc`.
- Settings: `bashIde.globPattern`, `bashIde.backgroundAnalysisMaxFiles`, `bashIde.includeAllWorkspaceSymbols`,
  `bashIde.shellcheckPath`.
- Hosts: headless yes; refused on a pure web host.
