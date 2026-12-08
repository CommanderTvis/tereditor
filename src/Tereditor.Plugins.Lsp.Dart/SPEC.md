---
id: module-plugin-lsp-dart
type: module-design
status: draft
title: Dart (Analysis Server) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Dart (Analysis Server) language server plugin

`lsp-dart` ships enabled and depends on `code-intelligence`. Its host half, `DartPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `dart`: Dart Analysis Server · Dart SDK, version `toolchain` (the SDK's own).
- Launch: `dart language-server --protocol=lsp`.
- Files: `.dart`.
- Source: none. There is no managed installation: the server runs only from the Dart SDK on PATH, once the user allows
  PATH for it.
- Needs: the Dart SDK.
- Manifests: `pubspec.yaml`.
- Settings: `onlyAnalyzeProjectsWithOpenFiles` (initialization), `dart.analysisExcludedFolders`,
  `dart.includeDependenciesInWorkspaceSymbols`, `dart.showTodos`.
- Hosts: headless no; refused on a pure web host.

## Behavior

It shows `$/analyzerStatus` as progress ("Resolving Dart analysis contexts…") while analysis runs.
