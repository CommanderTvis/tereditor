---
id: module-plugin-lsp-rust
type: module-design
status: draft
title: Rust (rust-analyzer) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Rust (rust-analyzer) language server plugin

`lsp-rust` ships enabled and depends on `code-intelligence`. Its host half, `RustPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `rust`: rust-analyzer · Rust project, version `2026-10-12`.
- Launch: `rust-analyzer`.
- Files: `.rs`; alias `rs`.
- Source: GitHub releases of rust-lang/rust-analyzer (macOS, Linux and Windows, each x64 and arm64), SHA-256 checked.
- Needs: nothing to run; the project's Rust toolchain for Cargo metadata.
- Manifests: `Cargo.toml`, `rust-project.json`.
- Settings: `rust-analyzer.cargo.features`, `rust-analyzer.check.command`, `rust-analyzer.checkOnSave`,
  `rust-analyzer.procMacro.enable`, `rust-analyzer.cargo.buildScripts.enable`.
- Hosts: headless no; refused on a pure web host.

## Behavior

It shows rust-analyzer's `experimental/serverStatus` as progress until the server is quiescent, and links the
discovered Cargo or rust-project manifests (`linkedProjects`) unless the user set `linkedProjects`.
