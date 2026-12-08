---
id: module-plugin-lsp-csharp
type: module-design
status: draft
title: C# (Roslyn) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# C# (Roslyn) language server plugin

`lsp-csharp` ships enabled and depends on `code-intelligence`. Its host half, `CSharpPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `csharp`: Roslyn Language Server · Microsoft, version `5.13.0-1.26507.4`.
- Launch: `roslyn-language-server --stdio --autoLoadProjects`, with workstation GC (`DOTNET_gcServer=0`,
  `DOTNET_GCConserveMemory=7`) unless the user exported other values; with a found SDK, `DOTNET_ROOT` and `PATH` name it.
- Files: `.cs`; aliases `c#`, `cs`, `dotnet`.
- Source: NuGet, the `roslyn-language-server` pointer package plus the platform's runtime pack (macOS, Linux and
  Windows, each x64 and arm64), SHA-512 per package, installed by `dotnet tool install` from a local feed
  ([pinning](../Tereditor.Host.Core/Language/SPEC.md#pinning)).
- Needs: `dotnet` (.NET SDK; `DOTNET_ROOT` first).
- Manifests: `.sln`, `.slnx`, `.csproj`.
- Settings: `autoLoadProjects` (initialization; tereditor sends 500 when unset, 0 turns automatic loading off).
- Hosts: headless yes; refused on a pure web host.

## Behavior

While automatic project loading is on, it waits for Roslyn's `workspace/projectInitializationComplete` before serving
requests. It answers `workspace/_roslyn_projectNeedsRestore` with `workspace/_roslyn_restore` once per distinct set of
workspace projects (3-minute limit).

Its project inputs are project and solution files, `.props`/`.targets` and `project.assets.json`; a change to one, or a
created or deleted watched source, holds back incomplete answers until Roslyn logs
`[LanguageServerProjectSystem] Completed (re)load of`. Avalonia `.axaml` views have no Roslyn watcher, so creating or
deleting one is reported as a change of the owning `.csproj` (`ReloadingExtensions`).

This repository's native-library targets skip design-time builds (`DesignTimeBuild=true`, which Roslyn sets): a failing
native build in a fresh workspace made Roslyn drop the whole project.
