---
id: module-plugin-lsp-php
type: module-design
status: draft
title: PHP (Intelephense) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# PHP (Intelephense) language server plugin

`lsp-php` ships enabled and depends on `code-intelligence`. Its host half, `PhpPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `php`: Intelephense · Ben Mewburn, version `1.18.5`.
- Launch: `intelephense --stdio` on Bun.
- Files: `.php`.
- Source: `intelephense@1.18.5` from the embedded lockfile (`Locks/`).
- Needs: `bun`.
- Manifests: `composer.json`.
- Settings: `intelephense.environment.includePaths`, `intelephense.environment.phpVersion`,
  `intelephense.files.exclude`, `intelephense.diagnostics.enable`.
- Hosts: headless yes; refused on a pure web host.

## Behavior

Unless the user set them, Intelephense's `storagePath` is tereditor's per-workspace state for the server and
`globalStoragePath` its cache for this server version. Some features depend on Intelephense's own license.
