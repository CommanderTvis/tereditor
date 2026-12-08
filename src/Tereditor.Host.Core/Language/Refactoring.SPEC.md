---
id: submodule-host-language-refactoring
type: submodule-design
status: draft
title: Code actions and refactoring through language servers
parent: module-host-language
---

# Code actions and refactoring through language servers

Agents change code through a language server with three MCP tools: `lsp_code_actions`, `lsp_rename` (also file and
directory moves) and `lsp_format`. Semantic refactorings come from a language server, never from textual replace. A
missing capability is reported, not emulated. Code actions are for agents only: the editor offers no quick fixes
(no Alt+Enter popup), rename, Optimize Imports or Refactor menu, and sends no code action requests.

Code: `LanguageRefactoringTools.cs` (the tools), `LanguageService.Refactoring.cs` (list, prepare, apply and the
diagnostics delta), `LanguageService.Queries.cs` (file and directory moves), `LanguageSession.Agent.cs` and
`LanguageSession.CodeActions.cs` (the session side), `WorkspaceEdits.cs` (plan, commit and revert of an edit).
Check: `--lsp-refactoring`.

## Client capabilities

`initialize` advertises what these tools need: `textDocument.codeAction` (dynamic registration, literal support for the
kinds `quickfix`, `refactor`, `refactor.extract`, `refactor.inline`, `refactor.rewrite`, `source`,
`source.organizeImports`, `source.fixAll`, `resolveSupport` for `edit`, `disabledSupport`, `isPreferredSupport`,
`dataSupport`), `textDocument.rename` with `prepareSupport`, `textDocument.formatting`, `workspace.applyEdit`,
`workspace.workspaceEdit` with `documentChanges` and the `create`, `rename` and `delete` resource operations, and
`workspace.executeCommand`. The client declares no `workspace.fileOperations`; a server's own
`workspace.fileOperations` filters decide whether it is asked about a move. Not advertised: completion, signature help,
range formatting.

`lsp_status` operation `capabilities` returns a running server's declared capabilities and the methods it registered
later, so an agent can see whether a server offers code actions, rename, formatting or file operations.

## MCP tools

Three tools, registered with the other `lsp_*` tools in the desktop and the headless host. They follow the
`lsp_navigate` conventions: absolute `workspace`, servers started on demand with the 60 second wait and the 90 second
deadline, zero-based UTF-16 positions, and a 28,000 character budget. The write step is an `operation` value, not a
flag, so `.tereditor/mcp.toml` can make a tool read-only (`operations = ["list", "preview"]`). Codex approves all three
by name. The tool descriptions and the prompt guidance (`CorePrompt.cs`) tell agents to prefer them over hand-editing
for semantic changes.

- `lsp_code_actions`, operations `list` (default), `preview`, `apply`. `list` takes `path` and either a range
  (`line`, `column`, optional `endLine`, `endColumn`), nothing (line 0, column 0 and no end means the whole file), or
  `query`, a diagnostic code or message of the file (exactly one must match, else `notFound` or `ambiguous` with
  candidates). `kinds` filters by LSP kind prefix and is also sent as `only`. The server gets the published or freshly
  pulled diagnostics that overlap the range. Each action has `id`, `title`, `kind`, `preferred`, `carries` (`edit`,
  `command` or `resolve`: the edit is computed on preview) and, for an eager edit, `files`. Disabled actions, commands
  the server did not declare and actions with neither an edit nor resolve support are hidden; preferred and
  `quickfix` come first, at most 50. `preview` and `apply` take the `id` alone.
- `lsp_rename`, operations `preview` (default) and `apply`: symbol `query` (resolved like `lsp_navigate`, ambiguous names
  list candidates) or `path` with position, and `newName` (1 to 200 characters, no control characters or surrounding
  spaces). It runs `textDocument/prepareRename` when the server offers it (no result means `notApplicable`) and then
  `textDocument/rename`. With `path` and `newPath` instead, it moves a file or directory (below).
- `lsp_format`, operations `preview` (default) and `apply`: `path`; `textDocument/formatting` with four spaces.

Ids are `ca<n>.<index>`: the listing number is host-wide and maps to the listed file, so applying needs no path. A
session keeps its last 16 listings and 16 prepared plans; the host remembers the files of its last 64 listings.

Result: `state` (`ready`, `ambiguous`, `notFound`, `unsupported`, `notApplicable`, `stale`, `conflict`, `failed`,
`error`, `initializing`), `detail`, `applied`, `totals`, `changes` (per file: `path`, `change` of `edited`, `created`,
`deleted` or `renamed` with `newPath`, `edits`, and for a preview the edits with old and new text, 20 per file) and, after
`apply`, `diagnostics` with `added`, `removed`, `unchanged` for at most 20 touched files, matched by file, severity,
code and message. The delta is `freshness: partial` when the scan before was not current.

Flow: the session operations `agentCodeActions`, `agentRename` and `agentFormat` list or plan; `agentPrepare` resolves a
listed action (`codeAction/resolve`, then `workspace/executeCommand` for a declared command) and plans its edit; a plan
holds the bytes it was built from. `agentCommit` writes a plan. These session operations are refused unless the request
has the agent origin. `apply` is prepare, a diagnostics scan of the edited files, commit, and a scan of the touched
files.

### File and directory moves

`lsp_rename` with `path` and `newPath` (and no `line`, `column`, `query` or `newName`) moves a file or directory. Both
paths must stay inside the workspace; an identical path, a missing source, an existing destination or a directory moved
into itself is refused, and a directory holds at most 1000 files. The owners of the moved files are started and their
project graphs awaited first, so an import list is never partial. Every running server whose declared
`workspace.fileOperations.willRename` filters cover the paths is asked with `workspace/willRenameFiles`; a server that
fails with anything but method-not-found ends the call before anything is written. The returned edits are validated as
one plan. `apply` writes the edits, moves the path, rolls the edits back when the move fails, then closes or refreshes
the moved documents and sends `workspace/didRenameFiles` where a server asked for it. With no server taking part only
the path moves, and the result says so.

## Safety

All checks run before the first byte is written:

- The file must be unchanged since the listing: the text hash of the listed file is compared on prepare, and every
  touched file is compared byte for byte on commit. Otherwise `stale`. A text edit carrying a document version that
  differs from the version the session last sent is `stale` too.
- A path outside the workspace root, a virtual source (`jar:`, `jrt:`), a symbolic link escape, `.git`, or a directory
  rename or delete inside a code action's edit is refused (`ProjectServices.Contain` with write). The whole edit is
  refused, never part of it.
- A file with unsaved editor changes is refused (`conflict`). A file open in an editor and clean is written on disk;
  editors reload it like any external change, and the language session sends `didChange` or `didClose` itself.
- Limits: 500 files, 1 MiB per file, 5 MiB of edit text; files must be valid UTF-8. BOM and the file's dominant line
  ending are kept. Overlapping edits fail the edit. Snippet edits are refused.
- Create, rename and delete (`documentChanges` resource operations) apply. A rename is applied as create and delete.
- Files are written through a temporary file and an atomic move. A write failure restores the files already written
  and says whether restoring failed for any.
- `workspace/applyEdit` from a server is answered applied only while a chosen action's command runs (its edit joins
  that action's plan) and is refused with a reason at any other time.
- The raw request of `lsp_navigate` refuses every method that writes or executes and names the tool to use (see the
  comparison below).

Git is the undo: there is no undo token or `lsp_undo`.

## Not built, with reasons

- An editor UI for code actions, rename, Optimize Imports or a Refactor menu: code actions are for agents only.
- `lsp_organize_imports`: list with `kinds: "source.organizeImports"`.
- `lsp_refactor` with typed inputs, normalized refactoring ids and a plugin `Refactorings` hook (`KindAliases`,
  `Commands`, `Unsupported`) on `LanguageServerSpec`: servers name their actions themselves, and a generic code action
  covers them.
- A per-server `refactorings` summary in `lsp_status` `servers`: operation `capabilities` shows the declared
  capabilities.
- Undo tokens and dry-run flags: Git is the undo, and the operation says whether a call writes.

## Comparison with OMP and the JetBrains MCP

Compared on 2026-11-08 with the language-server-agnostic functions of OMP's builtin LSP tool (documented in the
oh-my-pi repository) and the JetBrains IDE MCP server. Rule: only what works with any language server through standard LSP is
offered, each operation gated on the capability the server declared; a server without it gets a result that says so
(`unsupported`), never an emulation. Nothing that needs IntelliJ's engine is added.

| Reference | Ours |
|---|---|
| OMP `diagnostics` | `lsp_diagnostics` with `paths` (globs, 20 files at most), `scope=workspace`, `minSeverity`, `timeout` (5..300 s, default 12, per server, for diagnostics a server pushes late); errors first; each file says whether `workspace/diagnostic`, `textDocument/diagnostic` or `publishDiagnostics` produced it |
| OMP `definition` | `lsp_navigate` `definition` (by symbol name or position) |
| OMP `references` | `lsp_navigate` `references` |
| OMP `hover` | `lsp_navigate` `hover` |
| OMP `symbols` | `lsp_navigate` `symbols` (file outline) and `workspaceSymbols` |
| OMP `rename` | `lsp_rename` (preview, then apply) |
| OMP `rename_file` | `lsp_rename` with `path` and `newPath`: `workspace/willRenameFiles` to every running server whose declared filters cover the paths, edits validated whole, path moved, edits rolled back if the move fails, then `workspace/didRenameFiles` |
| OMP `code_actions` | `lsp_code_actions` (list, preview, apply) |
| OMP `type_definition` | `lsp_navigate` `typeDefinition` |
| OMP `implementation` | `lsp_navigate` `implementation` |
| OMP `status` | `lsp_status` `status` and `servers` |
| OMP `reload` | `lsp_status` `restart` and `retry` |
| OMP `capabilities` | `lsp_status` `capabilities`: the declared server capabilities and the methods registered later, per running server or for one `server` or `path` |
| OMP `request` | `lsp_navigate` `request`: one read-only query by `method`, with `path`, `line`/`column` or `query`, and a JSON `payload` |
| JetBrains `analyze_calls` | `lsp_navigate` `incomingCalls` and `outgoingCalls` with `depth` (3), `maxChildren` (20) and `maxNodes` (100); gated on `callHierarchyProvider` |
| JetBrains `get_file_problems` | `lsp_diagnostics` with `path` or `paths` |
| JetBrains `lint_files` | `lsp_diagnostics` with `paths` or globs and `minSeverity` |
| JetBrains `get_symbol_info` | `lsp_navigate` `hover` and `definition` |
| JetBrains `rename_refactoring` | `lsp_rename` |
| JetBrains `reformat_file` | `lsp_format` |
| JetBrains `search_symbol` (`include_external`) | `lsp_navigate` `workspaceSymbols`; `scope=dependencies` includes the library symbols the server returns, so no extra parameter |
| JetBrains `read_file` (decompile) | not applicable: IntelliJ-engine only (dependency sources are read with `lsp_navigate` `source`) |
| JetBrains `get_project_modules`, `get_project_dependencies` | not applicable: IntelliJ-engine only (`lsp_status` `projects` lists detected roots) |
| JetBrains `build_project`, run configurations | not applicable: IntelliJ-engine only |
| JetBrains database tools | not applicable: IntelliJ-engine only |
| JetBrains `execute_terminal_command` | not applicable: not language-server work |
| JetBrains `git_status`, `get_repositories` | not applicable: not language-server work |
| JetBrains `open_file_in_editor`, `get_all_open_file_paths` | not applicable: not language-server work |
| JetBrains `apply_patch`, `create_new_file` | not applicable: not language-server work |
| JetBrains `list_directory_tree`, `search_file`, `search_text`, `search_regex` | not applicable: not language-server work |
| JetBrains `execute_tool`, `skill_search` | not applicable: not language-server work |

Deliberate differences:
- Writes preview first and apply only on request, refuse stale listings, edits outside the workspace and files with
  unsaved editor changes, and report the diagnostics before and after. The reference tools apply directly.
- Paths are relative to the workspace (the server root of the call); positions are zero-based UTF-16. Names are
  resolved through workspace symbols, so `query` replaces a position.
- The raw request is read-only: an allowlist of query methods (`textDocument/*` queries, `workspace/symbol`,
  `workspace/diagnostic`, `callHierarchy/*`, `typeHierarchy/*` and the `*/resolve` queries). `workspace/executeCommand`,
  document notifications, `workspace/applyEdit`, rename, formatting, code actions and file-operation requests are
  refused, and the refusal names the tool to use (`lsp_code_actions`, `lsp_rename`, `lsp_format`), so the write
  approval of those tools cannot be bypassed. A payload may not carry `textDocument` or `uri`.
- Codex and headless approve and switch the same six tool names; every addition is an operation or parameter of an
  existing tool, so `.tereditor/mcp.toml` operation narrowing covers them.
- `symbolBody` and dependency source (`source`) have no counterpart in either reference.
- A file or directory rename is capped at 1000 files; an identical path, a missing source or an existing destination
  is refused, and a server that fails `workspace/willRenameFiles` with anything but method-not-found ends the call
  before anything is written.

## Capability matrix

Cells: N native LSP request (rename, prepareRename), A code action (kind in the title row of the key below),
C custom command or custom request reached through a code action's `command`, - not available. `?` marks a claim
not checked against a document; verify it against the pinned server version before relying on it.

| Refactoring | Roslyn (csharp) | typescript-language-server | clangd | gopls | pyright | bash-language-server | Kotlin LSP | IntelliJ LSP | jdtls (java) |
|---|---|---|---|---|---|---|---|---|---|
| Rename + prepareRename | N | N ? | N (no comments/macros/templates [1]) | N | N | N ? | N [2] | N ? | N |
| Optional strings/comments | - | - | - | - | - | - | - | ? | - |
| Change signature | A/C ? | A `refactor.rewrite` via tsserver ? | - | A `refactor.rewrite.moveParam*`/`removeUnusedParam` plus rename-on-func [3] | - | - | - ? | ? | A ? |
| Extract method/function | A `refactor.extract` ? | A via `_typescript.applyRefactoring` [4] | A `ExtractFunction` tweak ? | A `refactor.extract.function`/`.method` [3] | - | - | - ? | ? | A `refactor.extract.function` ? |
| Extract variable/constant | A ? | A [4] | A `ExtractVariable` ? | A `.variable`, `.variable-all`, `.constant` [3] | - | - | - ? | ? | A ? |
| Inline method/variable | A ? | - ? | A `DefineInline` (different meaning) ? | A `refactor.inline.call`/`.variable` [3] | - | - | - ? | ? | A `refactor.inline` ? |
| Pull up / push down / extract superclass / interface | A ? | - | - | - (planned extract interface [3]) | - | - | - ? | ? | A ? (jdtls pull-up/push-down/extract interface via commands) |
| Change visibility, make static | A ? | - | - | - | - | - | - ? | ? | A ? |
| Safe delete / find unused | diagnostics + A "remove unused" ? | A `source.removeUnused.ts` [4] | - (clang-tidy only) | A `quickfix` unused param/var [3] | - | - | - | ? | - |
| Type migration / change type | - | - | `ExpandAutoType` | - | - | - | - | ? | - |
| Convert anonymous class/lambda, param object, ctor to factory, encapsulate field | A for some ? | - | - | - (param struct planned [3]) | - | - | - ? | ? | A some ? |
| Organize imports | A `source.organizeImports` ? | A `source.organizeImports.ts` and `_typescript.organizeImports` [4] | A include cleaner ? | A `source.organizeImports` [3] | A `source.organizeImports` ? | - | Supported [2] | ? | A `source.organizeImports` |
| Move file / update imports (`willRenameFiles`) | - ? | C `_typescript.applyRenameFile` [4] | - | N ? | - | - | - | ? | N ? |

Sources: [1] clangd features, https://clangd.llvm.org/features ; [2] Kotlin LSP README,
https://github.com/Kotlin/kotlin-lsp (lists rename and organize imports; says nothing on other refactorings or
`executeCommand`); [3] gopls transformation doc,
https://github.com/golang/tools/blob/master/gopls/doc/features/transformation.md (fetched; kinds
`source.organizeImports`, `refactor.extract.function|method|variable|variable-all|constant|toNewFile`,
`refactor.inline.call|variable`, `refactor.rewrite.*` incl. `moveParamLeft|Right`, `removeUnusedParam`, `fillStruct`,
`implementInterface`; rename on a `func` token reorders parameters); [4] typescript-language-server README,
https://github.com/typescript-language-server/typescript-language-server (fetched; kinds `source.organizeImports.ts`,
`source.removeUnused.ts`, `source.addMissingImports.ts`, `source.fixAll.ts`; commands `_typescript.applyRefactoring`,
`_typescript.organizeImports`, `_typescript.applyRenameFile`). tsserver refactor names (Extract Symbol, Move to file,
Convert function/arrow/parameters to object, Inline variable) reach the client as `refactor.extract.*`,
`refactor.move.*`, `refactor.rewrite.*`, `refactor.inline.*` actions: unverified for the pinned 6.0.2.
Roslyn, IntelliJ standalone LSP and jdtls rows are entirely unverified: no Roslyn LSP document was found, and the
IntelliJ server's published capabilities were not fetched. No server was probed; `lsp_status` operation
`capabilities` shows what a running server declares. Rust (rust-analyzer),
Dart, Swift (sourcekit-lsp), Scala (Metals), PHP, Ruby, R, PowerShell and CSS plugins are not researched; they
are discovered at runtime only.

The matrix is documentation, not behavior: the host never reads it. Availability at runtime comes only from the
live server.
