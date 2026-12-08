---
id: group-plugins
type: architecture-design
status: active
title: Plugins — the contract and the builtin plugins
parent: architecture
---

# Plugins

The plugin contract and the builtin plugins, grouped by what they do.

- [Plugin API](../../src/Tereditor.Plugins.Api/SPEC.md): the contract between the host, the app and a plugin, with its
  host and UI entries (`Tereditor.Plugins.Api.Host`, `Tereditor.Plugins.Api.UI`). Under it sit
  [plugin security](../../src/Tereditor.Plugins.Api/Security.SPEC.md) (the [isolation channel](../../src/Tereditor.Plugins.Isolation/SPEC.md),
  its [generator](../../src/Tereditor.Plugins.Isolation.Generator/SPEC.md) and [UI half](../../src/Tereditor.Plugins.Isolation.UI/SPEC.md),
  and the [runner](../../src/Tereditor.Plugins.Runner/SPEC.md)) and the [UI kit](../../src/Tereditor.Plugins.UI.Kit/SPEC.md).
- [Agents](group-plugins-agents.md), [source control](group-plugins-source-control.md),
  [content viewers](group-plugins-viewers.md), [environments](group-plugins-environment.md),
  [code intelligence](group-plugins-code-intelligence.md) and [workbench tools](group-plugins-workbench.md).
