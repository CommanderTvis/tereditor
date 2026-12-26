---
id: group-host
type: architecture-design
status: active
title: Host — the machine-side services every client talks to
parent: architecture
---

# Host

The host owns projects, files, Git, shared settings and shells. No host project depends on Avalonia or the UI.
Clients and plugins sit beside the host, not under it.

- [Abstractions](../../src/Tereditor.Host.Abstractions/SPEC.md): the public host surface, operations and domain records.
- [Core](../../src/Tereditor.Host.Core/SPEC.md): host behavior, with its parts [Files](../../src/Tereditor.Host.Core/Files.SPEC.md),
  [Git](../../src/Tereditor.Host.Core/Git.SPEC.md), [Host state](../../src/Tereditor.Host.Core/HostState.SPEC.md),
  [Language](../../src/Tereditor.Host.Core/Language/SPEC.md) (with [Refactoring](../../src/Tereditor.Host.Core/Language/Refactoring.SPEC.md)),
  [Plugins](../../src/Tereditor.Host.Core/Plugins.SPEC.md), [MCP server](../../src/Tereditor.Host.Core/McpServer.SPEC.md),
  [Terminals](../../src/Tereditor.Host.Core/Terminals.SPEC.md), [Workspaces](../../src/Tereditor.Host.Core/Workspaces.SPEC.md), [Submodules](../../src/Tereditor.Host.Core/Submodules.SPEC.md)
  and the [headless host](../../src/Tereditor.Host.Headless/SPEC.md) (stdio MCP for one workspace).
- [Protocol](../../src/Tereditor.Host.Protocol/SPEC.md): the wire contracts and records.
- [Wire](../../src/Tereditor.Wire/SPEC.md): the protobuf writer and reader the generated codecs share.
- [Client](../../src/Tereditor.Host.Client/SPEC.md): the local and remote adapters.
- [Remote](../../src/Tereditor.Host.Remote/SPEC.md): authentication and serving.
