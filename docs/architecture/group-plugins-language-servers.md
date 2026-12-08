---
id: group-plugins-language-servers
type: architecture-design
status: active
title: Language server plugins — one builtin plugin per language
parent: group-plugins-code-intelligence
---

# Language server plugins

One plugin per supported language server. They share the [workspace language services](../../src/Tereditor.Host.Core/Language/SPEC.md)
of the host core: [clangd](../../src/Tereditor.Plugins.Lsp.Clangd/SPEC.md), [C#](../../src/Tereditor.Plugins.Lsp.CSharp/SPEC.md),
[CSS](../../src/Tereditor.Plugins.Lsp.Css/SPEC.md), [Dart](../../src/Tereditor.Plugins.Lsp.Dart/SPEC.md),
[Go](../../src/Tereditor.Plugins.Lsp.Go/SPEC.md), [Java and Kotlin through IntelliJ](../../src/Tereditor.Plugins.Lsp.IntelliJ/SPEC.md),
[Java](../../src/Tereditor.Plugins.Lsp.Java/SPEC.md), [Kotlin](../../src/Tereditor.Plugins.Lsp.Kotlin/SPEC.md),
[PHP](../../src/Tereditor.Plugins.Lsp.Php/SPEC.md), [PowerShell](../../src/Tereditor.Plugins.Lsp.PowerShell/SPEC.md),
[Python](../../src/Tereditor.Plugins.Lsp.Python/SPEC.md), [R](../../src/Tereditor.Plugins.Lsp.R/SPEC.md),
[Ruby](../../src/Tereditor.Plugins.Lsp.Ruby/SPEC.md), [Rust](../../src/Tereditor.Plugins.Lsp.Rust/SPEC.md),
[Scala](../../src/Tereditor.Plugins.Lsp.Scala/SPEC.md), [Shell](../../src/Tereditor.Plugins.Lsp.Shell/SPEC.md),
[Swift](../../src/Tereditor.Plugins.Lsp.Swift/SPEC.md) and [TypeScript](../../src/Tereditor.Plugins.Lsp.TypeScript/SPEC.md).
