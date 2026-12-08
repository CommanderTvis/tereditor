---
id: module-plugin-lsp-powershell
type: module-design
status: draft
title: PowerShell (Editor Services) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# PowerShell (Editor Services) language server plugin

`lsp-powershell` ships enabled and depends on `code-intelligence`. Its host half, `PowerShellPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `powershell`: PowerShell Editor Services · Microsoft, version `4.7.0`.
- Launch: `pwsh -NoLogo -NoProfile -File Start-EditorServices.ps1 -Stdio` with tereditor's host name, `-LogLevel Normal`,
  and its log and session files in the workspace state.
- Files: `.ps1`, `.psm1`, `.psd1`.
- Source: `PowerShellEditorServices.zip` from the GitHub release `v4.7.0`, one for every platform, SHA-256 checked.
- Needs: `pwsh` (PowerShell 7). Not PATH-capable: `pwsh` is only the runtime.
- Manifests: `.psd1` files, `PSScriptAnalyzerSettings.psd1` among them.
- Settings: `powershell.scriptAnalysis.enable`, `powershell.scriptAnalysis.settingsPath`.
- Hosts: headless no; refused on a pure web host.
