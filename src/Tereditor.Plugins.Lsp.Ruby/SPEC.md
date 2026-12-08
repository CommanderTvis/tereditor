---
id: module-plugin-lsp-ruby
type: module-design
status: draft
title: Ruby (Ruby LS) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# Ruby (Ruby LS) language server plugin

`lsp-ruby` ships enabled and depends on `code-intelligence`. Its host half, `RubyPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `ruby`: Ruby LSP · Shopify, version `0.26.11`.
- Launch: the installed `ruby-lsp`, with `GEM_HOME` and `GEM_PATH` set to the installation.
- Files: `.rb`, `.rake`, `.gemspec`, `Gemfile`, `Rakefile`; alias `rb`.
- Source: RubyGems, `gem install ruby-lsp --version 0.26.11` into the installation. Partially pinned: no stored hash,
  dependencies resolved at install.
- Needs: `gem` (install only).
- Manifests: `Gemfile`, `Rakefile`, `*.gemspec`.
- Settings: `formatter` (initialization; `auto`, `rubocop`, `rubocop_internal`, `syntax_tree`, `none` or an add-on's).
- Hosts: headless no; refused on a pure web host.

## Behavior

It allows `initialize` 15 minutes, since Ruby LSP sets up its bundle first.
