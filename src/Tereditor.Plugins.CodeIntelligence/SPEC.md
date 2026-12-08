---
id: module-plugin-code-intelligence
type: module-design
status: active
title: plugin-code-intelligence — the switch for every language feature, as a builtin plugin
parent: group-plugins-code-intelligence
depends-on: [module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

## Responsibility

The plugin `code-intelligence` is the one switch for the language features of the app. Builtin, enabled by default, wire
version 1, headless host half (`Host/`) plus a UI half (`UI/`) that holds the Settings page. The host half serves the methods and channels the page uses (below). Every language server plugin and Air Context require it.

## Where the line is

The host keeps the language services, the `lsp_*` agent tools, headless, the on-demand lifecycle and server
installation: agents and headless need them whatever the interface shows. The plugin governs what the interface shows.

## Dependency rule

A plugin lists the plugins it requires. Switching Code Intelligence off switches off every plugin that requires it, and
switching them back on is the user's: turning the base on does not bring them back. Enabling one of them while the base
is off is refused and says what it requires ("depends on code-intelligence, which is off"); the settings page offers
to switch the base on with it. A cycle is refused. This is the host's general dependency rule, not new.

## When the plugin is disabled

The host follows the same rule without any UI: with the plugin off every dependent language server plugin is off, so the
language catalog is empty, running servers stop, nothing starts or downloads, and no `lsp_*` tool is served. Saved
settings, installed servers and caches stay. At startup, before the first reconcile, a builtin server whose required
plugin is off is not offered either.

There is no Code Intelligence settings section, no Language tool tab, strip entry or catalog entry, no language keymap
group, and in the editor or a source diff no hover, go to definition, usages, diagnostics decorations, quick info or status chip
(`Tereditor.UI/LanguageSupport.cs`). A saved layout that names the Language tool restores without it and keeps its
slot. Enabling the plugin brings all of it back.

## Settings page

Settings lists the page as the plugin's own section, "Code Intelligence", under Plugins (key `plugin:code-intelligence:code-intelligence`; the old name `Code Intelligence` still opens it). The plugin's UI half registers the section with a factory that receives the workspace root (`SettingsSectionRegistration.CreateForWorkspace`) and builds the whole page: the switch, the Java and Kotlin provider, each server's launcher, terms, tools and install, and the limits. With an empty catalog (no language server plugin enabled) it shows only "No language server plugins are enabled. Turn one on in Settings › Plugins." with a button to that page. It talks to the host only through the plugin's methods and channels, so it references the contract, `Api.UI` and `UI.Kit` and nothing of the host. What other plugins add to the page (Air Context) is a slot core appends below it. "Turn it on" for Runtimes is offered in the tool pane only; the page shows the same hint without the button, because a plugin cannot switch another plugin on. On Settings › Plugins the plugin sits in its own group, Code Intelligence, with Air Context; each language server stays in its language's group. The limits rows (idle timeout, memory budget, server caps) share one grid: label, a 128 px box column and one shared unit column.

The terms row of a server with terms never stays on "Checking license terms…". Until the host answers, it shows the last known acceptance of the same server version (kept per server), or "Checking license terms…", never "not accepted"; only a known "not accepted" offers Review and accept terms, and a known acceptance shows its date and version. A check (the executable, then the terms of an installed server) ends with the accepted or not accepted state, or with "Terms unavailable" and a Retry button. The host half answers a terms read that outlasts its deadline (90 seconds; reading hashes the whole installation) with the unavailable state; the page has its own, longer deadline (120 seconds) for a host that does not answer at all. A newer check, or leaving the page (including the section being rebuilt for another workspace), cancels the older one without showing an error. `--settings-terms-ui` covers each outcome.

## Contract and host half

`Contract/CodeIntelligenceContract.cs` holds the page-shaped records (server rows, resolution, terms, running state,
settings state) and the plugin's methods and channels. The page never sees host types: its assembly references the
contract, `Plugins.Api`, `Api.UI` and `UI.Kit` only (`--conformance` enforces the layering).

Methods: `catalog`, `resolution`, `provision`, `configurationSchema` and `running` (read through the language service);
`terms` (read the terms of an installation or record the user's acceptance with the answers to its questions);
`setServerOptions` (allow PATH, command, arguments), `setTool` (a host-wide tool path), `setLimits`, `setEnabled`,
`setProvider` (Java and Kotlin) and `readSettings`. Every write returns the settings state read again from host state.
Channels: `settings`, a state channel whose snapshot is `readSettings`, so every client shows one state and the page
updates on broadcast; `catalogChanged`, an event with a growing revision when a plugin activates or deactivates, which
makes the page reload the catalog.

`Host/CodeIntelligenceHost.cs` is an adapter, not a second implementation: it maps the host's JSON answers to the
contract's records and keeps no value of its own. It uses five `IPluginHostContext` members, all under the
`language.settings` permission and listed as pending in the isolated runtime (`isolation-pending.txt`); the builtin
plugin runs in process:

- `LanguageSettingsAsync` reads the language settings; `OnLanguageChanged` fires after they change (false) or after the
  catalog changes (true).
- `SetLanguageSettingAsync(key, value)` writes through host state. Only `lsp-enabled`, `java-kotlin-provider`,
  `language-limits`, `language-server:<id>` and `language-tool:<program>` are accepted.
- `LanguageCallAsync(operation, workspace, server)` runs `catalog`, `resolution`, `provision`, `configurationSchema` or
  `running` and returns JSON text; `LanguageTermsAsync` does the same for terms. No other operation is accepted.

The language service, server lifecycle, installation, the `lsp_*` MCP tools and headless hosting stay in core
([Language SPEC](../Tereditor.Host.Core/Language/SPEC.md)). In headless only the methods run; there is no page.
Check: `--code-intelligence-plugin` (`PluginHostChecks.CodeIntelligenceHost.cs`).

## The Code Intelligence tool pane stays in core

The pane (`LanguagePanel`, tool id `lsp`, the Running section and the logs window) is a docked workbench tool that polls
the language service and renders large lists, so it stays in `Tereditor.UI` on host types. Going through plugin
methods would add a copy and a hop per refresh, and moving it would change saved layouts. The cost is that the views
both use exist twice: `LanguageDependencyList` and `LanguageTermsWindow` in `Tereditor.UI/Panels` and in `UI/`. They
can merge into `UI.Kit` once the pane reads the contract records.
