---
id: group-plugins-agents
type: architecture-design
status: active
title: Agent plugins — terminal agents and their shared UI
parent: group-plugins
---

# Agent plugins

Plugins that run or configure coding agents, the code they share and the model providers they run under.

- Agents: [Claude Code](../../src/Tereditor.Plugins.ClaudeCode/SPEC.md) and [Codex](../../src/Tereditor.Plugins.Codex/SPEC.md)
  in terminals (Claude Code also as a chat over stream-json), [Pi](../../src/Tereditor.Plugins.Pi/SPEC.md) (early support,
  a chat over its RPC mode or a terminal), [omp](../../src/Tereditor.Plugins.Omp/SPEC.md) (early support, a terminal) and
  [ACP](../../src/Tereditor.Plugins.Acp/SPEC.md) agents (early support, a chat), with [child plugins](../../src/Tereditor.Plugins.Acp/Children.SPEC.md)
  for one agent's own files: [Google Antigravity](../../src/Tereditor.Plugins.Antigravity/SPEC.md) and [Freehand](../../src/Tereditor.Plugins.Freehand/SPEC.md) (both can also run their agent's own program in a terminal).
- Shared code: the [chat](../../src/Tereditor.Plugins.Chat/SPEC.md) contract and view (with `Tereditor.Plugins.Chat.UI`),
  the [agent host](../../src/Tereditor.Plugins.Agent.Host/SPEC.md) and [agent UI](../../src/Tereditor.Plugins.Agent.UI/SPEC.md)
  libraries, and the workflow skills in `src/Tereditor.Plugins.Agent.Skills` that Claude Code and Codex ship.
- Model providers: [Model providers](../../src/Tereditor.Plugins.Providers/SPEC.md) keeps the keys and each agent's
  model source; [OpenAI](../../src/Tereditor.Plugins.OpenAi/SPEC.md), [Amazon Bedrock](../../src/Tereditor.Plugins.Bedrock/SPEC.md),
  [Google Vertex AI](../../src/Tereditor.Plugins.Vertex/SPEC.md) and [Air Gateway](../../src/Tereditor.Plugins.AirGateway/SPEC.md)
  (JetBrains AI through JetBrains Central) contribute to it.
