---
id: module-plugin-lsp-go
type: module-design
status: draft
title: Go (gopls) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Go (gopls) language server plugin

`lsp-go` ships enabled and depends on `code-intelligence`. Its host half, `GoPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `go`: gopls · Go project, version `v0.23.0`.
- Launch: `gopls`, with `GOPLSCACHE` set to the server's shared cache.
- Files: `.go`; alias `golang`.
- Source: `go install golang.org/x/tools/gopls` in a module made from the embedded `go.mod` and `go.sum` (`Locks/`),
  read-only and with the checksum database forced on ([pinning](../Tereditor.Host.Core/Language/SPEC.md#pinning)).
- Needs: `go` (install only).
- Manifests: `go.mod`, `go.work`.
- Settings: `gopls.buildFlags`, `gopls.directoryFilters`, `gopls.staticcheck`, `gopls.semanticTokens` (tereditor
  turns semantic tokens on when unset).
- Hosts: headless no; refused on a pure web host.

## Behavior

Without a root `go.work` or `go.mod`, each nested module is announced as its own workspace folder.
