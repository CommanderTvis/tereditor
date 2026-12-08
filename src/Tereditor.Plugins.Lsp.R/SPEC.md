---
id: module-plugin-lsp-r
type: module-design
status: draft
title: R (languageserver) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# R (languageserver) language server plugin

`lsp-r` ships enabled and depends on `code-intelligence`. Its host half, `RPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `r`: languageserver · REditorSupport, version `0.3.17`.
- Launch: `Rscript --vanilla -e languageserver::run()`, with `R_LIBS_USER` set to the installation.
- Files: `.r`, `.R`.
- Source: CRAN. The install runs `Rscript` to add `remotes` (unpinned) and `install_version('languageserver', '0.3.17')`
  into the installation, then checks that the package loads at that version. Partially pinned: CRAN publishes no hash
  and dependencies float.
- Needs: `Rscript` (R). Not PATH-capable: `Rscript` is only the runtime.
- Manifests: `DESCRIPTION`, `*.Rproj`.
- Settings: `r.lsp.diagnostics`, `r.lsp.debug`, `r.lsp.rich_documentation`.
- Hosts: headless no; refused on a pure web host.
