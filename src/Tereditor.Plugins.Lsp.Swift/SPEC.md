---
id: module-plugin-lsp-swift
type: module-design
status: draft
title: Swift (SourceKit-LS) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Swift (SourceKit-LS) language server plugin

`lsp-swift` ships enabled and depends on `code-intelligence`. Its host half, `SwiftPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `swift`: SourceKit-LSP · Swift project, version `toolchain` (the toolchain's own).
- Launch: `sourcekit-lsp`.
- Files: `.swift`.
- Source: none. There is no managed installation: the server runs only from PATH, once the user allows PATH for it,
  falling back to `xcrun --find sourcekit-lsp` on macOS.
- Needs: a Swift toolchain or Xcode.
- Manifests: `Package.swift`, `buildServer.json`, and `.xcodeproj`/`.xcworkspace` directories, which are manifests
  themselves and are not searched.
- Settings: `swiftPM.configuration`, `swiftPM.swiftCompilerFlags`, `compilationDatabase.searchPaths` (all
  initialization).
- Hosts: headless no; refused on a pure web host.
