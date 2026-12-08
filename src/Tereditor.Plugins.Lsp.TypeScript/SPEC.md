---
id: module-plugin-lsp-typescript
type: module-design
status: draft
title: JavaScript / TypeScript (TypeScript LS) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# JavaScript / TypeScript (TypeScript LS) language server plugin

`lsp-typescript` ships enabled and depends on `code-intelligence`. Its host half, `TypeScriptPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `typescript`: TypeScript Language Server · typescript-language-server project, on Microsoft's TypeScript engine,
  version `6.0.2`.
- Launch: `typescript-language-server --stdio` on Bun.
- Files: `.js`, `.jsx`, `.mjs`, `.cjs`, `.ts`, `.tsx`, `.mts`, `.cts` (language ids `javascript`, `javascriptreact`,
  `typescript`, `typescriptreact`); aliases `javascript`, `js`, `ts`.
- Source: `typescript-language-server@6.0.2` and `typescript@5.9.3` from the embedded lockfile (`Locks/`).
- Needs: `bun`.
- Manifests: `tsconfig.json`, `jsconfig.json`, `package.json`.
- Settings: `maxTsServerMemory`, `tsserver.path`, `tsserver.logVerbosity` (all initialization).
- Hosts: headless yes; refused on a pure web host.

## Behavior

A PATH executable, once allowed, is used only when it can reach a TypeScript engine (`node_modules/typescript/lib`
with `tsserver.js` and `typescript.js`) in the workspace or beside the executable.
