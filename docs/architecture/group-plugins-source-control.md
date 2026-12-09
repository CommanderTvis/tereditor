---
id: group-plugins-source-control
type: architecture-design
status: active
title: Source control plugins — hosting and branch history
parent: group-plugins
---

# Source control plugins

Plugins around Git work:

- [Forge](../../src/Tereditor.Plugins.Forge/SPEC.md): one pane for every forge (issues, change requests, CI runs, shared
  screens), in `Tereditor.Plugins.Forge`, `Tereditor.Plugins.Forge.Host` and `Tereditor.Plugins.Forge.UI`.
- [GitHub](../../src/Tereditor.Plugins.GitHub/SPEC.md): pull requests and sign-in with GitHub, the first forge.
- [Gitea and Forgejo](../../src/Tereditor.Plugins.Gitea/SPEC.md): issues, pull requests, Actions, releases and more on servers
  `tea` has a login for, the second forge.
- [Review](../../src/Tereditor.Plugins.Review/SPEC.md): the Review tool window.
- [Git Graph](../../src/Tereditor.Plugins.BranchGraph/SPEC.md): the branch graph.
