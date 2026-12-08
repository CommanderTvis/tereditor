---
id: module-plugin-lsp-java
type: module-design
status: draft
title: Java (Eclipse JDT) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Java (Eclipse JDT) language server plugin

`lsp-java` ships enabled and depends on `code-intelligence`. Its host half, `JavaPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `java`: Eclipse JDT Language Server · Eclipse Foundation, version `1.61.0`.
- Launch: `java` with JDT's Equinox launcher (`-Xmx1G`), a configuration copied into the workspace state, and
  `-data <workspace state>`.
- Files: `.java`.
- Source: the milestone archive from `download.eclipse.org/jdtls/milestones/1.61.0`, one for every platform,
  SHA-256 checked.
- Needs: `java`, a JDK 21 or newer (`JAVA_HOME` first). With Runtimes for tooling on, a pinned Temurin JDK 21 can run
  the server instead ([managed runtimes](../Tereditor.Host.Core/Language/SPEC.md#managed-runtimes)); the project JDK stays
  `java.home`.
- Manifests: `pom.xml`, `settings.gradle(.kts)`, `build.gradle(.kts)`, `.project`, `.classpath`.
- Settings: `java.home`, `java.import.gradle.java.home`, `java.project.referencedLibraries`,
  `java.configuration.updateBuildConfiguration`, `java.import.maven.enabled`, `java.import.gradle.enabled`.
- Hosts: headless yes; refused on a pure web host.

## Behavior

It reports JDT's source roots (`java.project.listSourcePaths`, at most 500) for directory marks.
