---
id: module-plugin-lsp-kotlin
type: module-design
status: draft
title: Kotlin (Kotlin LS) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Kotlin (Kotlin LS) language server plugin

`lsp-kotlin` ships enabled and depends on `code-intelligence`. Its host half, `KotlinPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `kotlin`: Kotlin Language Server · JetBrains, version `271.2085.0`.
- Launch: `kotlin-lsp --stdio` (the archive's executable is `intellij-server`).
- Files: `.kt`, `.kts`; alias `kt`.
- Source: `download.jetbrains.com/language-server/kotlin-server`, one archive per platform (macOS, Linux and Windows,
  each x64 and arm64), SHA-256 checked. The archive bundles the JVM that runs the server.
- Needs: nothing.
- Manifests: `pom.xml`, `settings.gradle(.kts)`, `build.gradle(.kts)`, `workspace.json`.
- Settings: `defaultSdk` (initialization: the project JDK for analysis and import).
- Hosts: headless yes; refused on a pure web host.

## Behavior

It shapes initialization like the [IntelliJ server](../Tereditor.Plugins.Lsp.IntelliJ/SPEC.md) from its own copy of
`JvmInitialization` (plugins never reference each other), without the index directory and Maven lookup: IntelliJ
extensions, lazy intentions and run code lenses off, `projects` as an array, and the project JDK the host resolves
(`defaultSdk`, `.sdkmanrc`, SDKMAN; precedence in [language services](../Tereditor.Host.Core/Language/SPEC.md#headless-validation-and-named-settings))
given to analysis (`defaultSdk`) and as the `java-home` of a discovered root Gradle or Maven import. It logs which JDK
it chose. IntelliJ, once chosen, replaces this server.
