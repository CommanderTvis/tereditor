---
id: submodule-host-specs
type: submodule-design
status: active
title: Specs — Core's read-only spec index and the MCP server
parent: module-host-core
references: [module-plugin-spec-dialect, module-host-remote]
---

Core keeps two pieces that touch specs. Everything else belongs to the builtin
[spec dialect plugin](../Tereditor.Plugins.SpecDialect/SPEC.md): the spec graph agents use, the Specs
panel, `spec:<id>` links and all seven `spec_*` MCP tools. The plugin has its own index and does not
call Core's.

1. A read-only spec index behind `IProjectServices` (`ProjectSpecs.cs`), which the Welcome suggestion
   uses.
2. `McpServer`, the MCP protocol that serves whatever tools the caller hands it.

## Spec index

- `ListSpecsAsync` returns the specs of the session's root as `SpecDocument` records (`Id`, `Title`,
  `Path`, `Parent`, `Type`, `Status`). `GetSpecGraphAsync` returns the whole `SpecGraph` with its
  validation. `HasDurableSpecsAsync` is true when any spec's type is not the ephemeral `task-spec`. It
  is false, not an error, when the folder cannot be read. Remote clients reach all three over the
  project and spec RPC services.
- Welcome asks `HasDurableSpecsAsync` lazily, off the UI thread, for the one project it shows. It
  re-asks after workspace file changes.
- Files: `SpecIndex` (traversal, is-a-spec rule, per-file cache, graph and validation),
  `SpecFrontmatter` (the frontmatter dialect), `SpecCatalog` (one index per root, evicted when
  `WorkspaceRegistry` removes the worktree) and `SpecAuthoring` (create, update, delete and the path
  rule). No host operation, RPC or tool calls `SpecAuthoring`. Only the `--specs` check uses it.
- Forbidden: depending on an agent or tool package.

## Rules

- A Markdown file is a spec when its frontmatter carries `id`, or when it is named `SPEC.md`. Frontmatter
  is the block between a first line of `---` and the next `---`, tolerating a leading byte order mark and
  CRLF. It holds top-level `key: value` scalars (plain or quoted, with trailing comments dropped), flow
  lists (`[a, b]`) and block lists (`- a`); nested maps are not interpreted. `parent` written as a list
  means its first item.
- A spec without `id` takes its relative path as id. Without `title` it takes a first-line `# ` heading,
  else its path. `type` defaults to `spec`.
- The traversal never follows symbolic links and skips `.git`, `.tools`, `.bench`, `.tereditor`,
  `node_modules`, `bin`, `obj`, `dist`, `build`, `artifacts`, `vendor`, `target` and `.next`, plus files over
  512 KiB. In each directory the candidates are filtered first and then sorted by NFC-normalized name with
  a code-unit tie-break, directories and files in one list, so the walk is the same on every filesystem.
- On a duplicate id the first spec in that walk wins. The result is ordered by title.
- The graph has one `SpecEdge(From, To, Kind)` per `parent`, `depends-on`, `references` and `implements`
  link of each winning spec. Validation rides on the graph: links whose target is no spec, ids claimed
  by several files (all paths, winner first) and rings of specs that reach themselves through `parent`.
- A read walks the tree, revalidates each Markdown file by modification time and size, parses only
  changed files and rebuilds the graph only when a file was parsed or left. An unchanged workspace
  returns the same graph object. An unreadable folder below the root hides only its own specs; an
  unreadable root fails the read. Reads run off the caller's thread and are cancellable.

## Authoring (Core API only)

- One path rule (`SpecAuthoring.ResolvePath`): root-relative, ending in `.md`, no `..`, no component in
  an ignored directory, no symbolic link on the way, not a directory. Everything it accepts the traversal
  can see.
- Create writes `id`, `type`, `status`, `title`, `parent` and inline lists in that order, and refuses an
  existing file or an id the index already knows. Delete and update find the file by id.
- Update edits the frontmatter block only: set or remove scalars, add to or take from the list fields
  (`depends-on`, `references`, `implements`, `covers`, `tags`). Untouched keys, comments, the body, the
  line ending and a byte order mark survive byte for byte. `id` cannot be set, `id` and `type` cannot be
  removed, and a list field is never set as a scalar.

## MCP server

`McpServer.HandleAsync(message, tools, cancellationToken, instructions, resources)` is a minimal,
stateless MCP server over one JSON-RPC request object. It serves exactly the tools and resources its
caller passes. The callers are the loopback terminal route (`McpRoute.cs`, which authenticates the
terminal token and picks its workspace), the remote host's host-authenticated `POST /mcp` and the
headless stdio host: see the [Remote spec](../Tereditor.Host.Remote/SPEC.md).

- `initialize` echoes `2024-11-05`, `2025-03-26` or `2025-06-18`, else answers `2025-06-18`. It
  advertises tools and resources, both without `listChanged`. Its default instructions are
  plugin-neutral and never require a spec workflow; a caller may pass its own.
- `ping`, `tools/list` and `tools/call`. A listed tool carries its `Source` (the host's group or the
  plugin's label) as `_meta["tereditor/source"]` when the source is not empty.
- `resources/list`, `resources/read` and an empty `resources/templates/list`. `McpResources.Create`
  builds the resources from the tool table: each reads a tool's data (`lsp_status` servers,
  `processes_status`), so it is listed only while that tool is.
- A notification gets 202 and no body. A batch or a non-JSON-RPC frame is `-32600`, an unknown method
  `-32601`, an unknown tool or a read without a URI `-32602`, an unknown resource `-32002` and a failed
  read `-32603`. A tool that throws becomes an `isError` result, never a protocol error. Each tool
  validates its own arguments.

## Not built

- Core's index does not skip the assistant scratch directories (`.claude`, `.superpowers`, `.gsd`,
  `.mockups`, `.playwright-mcp`) that the plugin's index skips.
- A full YAML parser for frontmatter (anchors, nested maps, multi-line scalars).
- Case-folded path matching in the path rule for case-insensitive filesystems.
