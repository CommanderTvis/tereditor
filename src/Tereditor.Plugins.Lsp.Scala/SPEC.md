---
id: module-plugin-lsp-scala
type: module-design
status: draft
title: Scala (Metals) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Scala (Metals) language server plugin

`lsp-scala` ships enabled and depends on `code-intelligence`. Its host half, `ScalaPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `scala`: Metals · Scalameta, version `1.6.9`.
- Launch: `metals`, with `COURSIER_CACHE` set to the server's shared cache.
- Files: `.scala`, `.sc`, `.sbt`.
- Source: Maven repositories through Coursier, `cs bootstrap org.scalameta:metals_2.13:1.6.9`. Partially pinned: no
  stored hash, dependencies resolved at install.
- Needs: `cs` (Coursier, install only) and `java`, a JDK 11, 17 or 21 (`JAVA_HOME` first; with Runtimes for tooling on,
  a pinned Temurin JDK 21 can run it, see [managed runtimes](../Tereditor.Host.Core/Language/SPEC.md#managed-runtimes)).
- Manifests: `build.sbt`, `build.sc`, `build.mill`, `pom.xml`, and `.bsp/*.json`.
- Settings: `metals.autoImportBuilds` (tereditor sends `all` when unset), `metals.excludedPackages`.
- Hosts: headless no; refused on a pure web host.
