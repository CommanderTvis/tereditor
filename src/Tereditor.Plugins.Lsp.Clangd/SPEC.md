---
id: module-plugin-lsp-clangd
type: module-design
status: draft
title: C / C++ (clangd) — a language server as a builtin plugin
parent: group-plugins-language-servers
depends-on: [module-plugin-code-intelligence, module-plugin-api]
references: [module-host-language]
tags: [plugins, language]
---

# C / C++ (clangd) language server plugin

`lsp-clangd` ships enabled and depends on `code-intelligence`. Its host half, `ClangdPlugin` (a `LanguageServerPlugin`, Plugin API
H21), provides one server and has no UI half, methods, channels or plugin settings. The facts below are that class's
`LanguageServerSpec`. What every server shares (installing, the PATH opt-in, sessions, turning the plugin off) is in
[language services](../Tereditor.Host.Core/Language/SPEC.md); setting types are in [configuration](../Tereditor.Host.Core/Language/CONFIGURATION.md).

## Server

- Id `clangd`: clangd · LLVM project, version `23.1.0`.
- Launch: `clangd --background-index`.
- Files: `.c`, `.h`, `.cc`, `.cpp`, `.cxx`, `.hpp`, `.m`, `.mm` (language ids `c`, `cpp`, `objective-c`,
  `objective-cpp`); aliases `c`, `c++`, `cpp`.
- Source: GitHub releases of clangd/clangd (macOS, Linux x64 and Windows x64 zips), SHA-256 per platform. Linux arm64
  uses LLVM's own `23.1.5` toolchain archive, which only the headless image build extracts (too big to fetch at run time).
- Needs: nothing.
- Manifests: `compile_commands.json`, `compile_flags.txt`, `.clangd`, `CMakeLists.txt`, plus
  `build/compile_commands.json` and the configured database.
- Settings: no named settings; the compiler option group (include paths, compiler flags, compilation database
  directory). Flags and `-I<path>` for each include path are sent as `fallbackFlags`, the directory as
  `compilationDatabasePath`.
- Hosts: headless yes; refused on a pure web host.

## Primed index in new workspaces

clangd's `--background-index` keeps one shard per source file in `<project root>/.cache/clangd/index`, named
`<file name>.<hex of XXH3-64 of the absolute path, little-endian>.idx` (clangd 23.1), and stores absolute paths and
`file://` URIs in the shard's string table. A shard copied into another checkout is therefore never looked up: a
plain clone of `.cache/clangd` re-indexed all 151 files of a 150-file C++ fixture (35 s, the same as cold).

The plugin's `PrimeWorkspaceAsync` (`ClangdIndexPrimer`), which the host runs after a managed workspace is created,
finds index directories up to four levels below the source checkout (skipping dot directories, links, `node_modules`,
`bin` and `obj`), and for each shard: reads the RIFF `CdIx` container, rewrites every string where the source root
stands as a whole path prefix (raw or URI-encoded) to the target root, re-compresses the zlib string table, keeps every
other chunk byte for byte, and writes it atomically under the name clangd derives from the new path. The shard's own
path is found by matching the old file name against its strings; a shard that does not match, is malformed, or already
exists in the target is skipped and left for clangd. Content digests are kept, so clangd loads every unchanged file's
shard and indexes only changed ones.

Measured on that fixture (Apple silicon, clangd 23.1): cold 36.9 s to background-index idle; primed 0.29 s with no
file re-indexed and no failed shard load; after editing one file, only that file was indexed (0.89 s). Priming the
151 shards took 57 ms. The target's compilation database must name its own paths: a database that is ignored and
not cloned leaves nothing for clangd to index either way. Check mode `--workspace-clone` covers the rewrite.
