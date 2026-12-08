---
id: group-plugins-environment
type: architecture-design
status: active
title: Environment plugins — what every shell starts with
parent: group-plugins
---

# Environment plugins

The [environment pipeline policy](../../src/Tereditor.Plugins.Env/SPEC.md) and the plugins that contribute to it:
[direnv](../../src/Tereditor.Plugins.EnvDirenv/SPEC.md), [mise](../../src/Tereditor.Plugins.EnvMise/SPEC.md),
[JVM](../../src/Tereditor.Plugins.EnvJvm/SPEC.md), [JavaScript](../../src/Tereditor.Plugins.EnvJavaScript/SPEC.md) and
[Python](../../src/Tereditor.Plugins.EnvPython/SPEC.md). The policy plugin is the parent of the contributors.
