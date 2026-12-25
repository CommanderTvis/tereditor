---
id: submodule-host-mcp
type: submodule-design
status: active
title: The MCP server Core hands its callers
parent: module-host-core
references: [module-host-remote]
---

# MCP server

`McpServer.HandleAsync(message, tools, cancellationToken, instructions, resources)` is a minimal,
stateless MCP server over one JSON-RPC request object. It serves exactly the tools and resources its
caller passes. The callers are the loopback terminal route (`McpRoute.cs`, which authenticates the
terminal token and picks its workspace), the remote host's host-authenticated `POST /mcp` and the
headless stdio host: see the [Remote spec](../Tereditor.Host.Remote/SPEC.md).

- `initialize` echoes `2024-11-05`, `2025-03-26` or `2025-06-18`, else answers `2025-06-18`. It
  advertises tools and resources, both without `listChanged`. Its default instructions are
  plugin-neutral; a caller may pass its own.
- `ping`, `tools/list` and `tools/call`. A tool whose `Off` gives a reason is not listed, has no resource and
  answers a call with that reason as an `isError` result (the `lsp_*` tools while Enable LSP is off). A listed tool carries its `Source` (the host's group or the
  plugin's label) as `_meta["tereditor/source"]` when the source is not empty.
- `resources/list`, `resources/read` and an empty `resources/templates/list`. `McpResources.Create`
  builds the resources from the tool table: each reads a tool's data (`lsp_status` servers,
  `processes_status`), so it is listed only while that tool is.
- A notification gets 202 and no body. A batch or a non-JSON-RPC frame is `-32600`, an unknown method
  `-32601`, an unknown tool or a read without a URI `-32602`, an unknown resource `-32002` and a failed
  read `-32603`. A tool that throws becomes an `isError` result, never a protocol error. Each tool
  validates its own arguments.

Forbidden: depending on an agent or tool package.
