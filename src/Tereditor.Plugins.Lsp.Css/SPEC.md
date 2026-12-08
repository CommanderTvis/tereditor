---
id: module-plugin-lsp-css
type: module-design
status: draft
title: CSS (VS Code) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# CSS (VS Code) language server plugin

`lsp-css` ships enabled and depends on `code-intelligence`. Its host half, `CssPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `css`: VS Code CSS Language Server · Microsoft, packaged by vscode-langservers-extracted, version `4.10.0`.
- Launch: `vscode-css-language-server --stdio` on Bun.
- Files: `.css`, `.scss`, `.less` (language ids `css`, `scss`, `less`).
- Source: `vscode-langservers-extracted@4.10.0` from the embedded lockfile (`Locks/`).
- Needs: `bun`.
- Manifests: `package.json`.
- Settings: `css.validate`, `scss.validate`, `less.validate`.
- Hosts: headless yes. It is the one language server plugin a pure web host (the Playground) runs: the page starts
  `css` in a Web Worker with its own bundled `vscode-css-languageservice` (`src/Tereditor.Browser`), not this package.
