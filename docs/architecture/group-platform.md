---
id: group-platform
type: architecture-design
status: active
title: Platform and tooling — performance, checks and packaging
parent: architecture
---

# Platform and tooling

How the product is built, measured and kept honest.

- [Scripts](../../scripts/SPEC.md): the mise tasks for building, checking, formatting and packaging.
- [Checks](../../tests/Tereditor.Checks/SPEC.md): the headless check modes and E2E translations.
- [Threading gates](../../src/Tereditor.Analyzers/SPEC.md): the analyzers that fail a build on blocking waits,
  unscheduled continuations and `async void`.
- [Performance](../../performance/SPEC.md): startup and memory profiling.
