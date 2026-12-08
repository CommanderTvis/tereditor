---
id: group-clients
type: architecture-design
status: active
title: Workbench and clients — the apps that show the host's work
parent: architecture
---

# Workbench and clients

The apps that present the host's work. The desktop workbench calls its embedded host directly or a remote host over
WebSocket RPC; the Android and browser clients use the remote path only.

- [The workbench](../../src/Tereditor.UI/SPEC.md) (`Tereditor.UI`): windows, docking, panels, settings, state, rendering,
  themes, terminal tabs and the app-side plugin runtime, each in its own submodule spec.
- [PDF preview](../../src/Tereditor.UI/Resources/Pdf/SPEC.md): the core PDF resource viewer.
- [Android](../../src/Tereditor.Android/SPEC.md) (`Tereditor.Android`).
- [Browser](../../src/Tereditor.Browser/SPEC.md) (`Tereditor.Browser`), including the Playground, where the tab is its own host.

The reusable controls have READMEs, not specs: `Ghostty.Avalonia` (terminal rendering, described for tereditor in the
[terminal spec](../../src/Tereditor.UI/Terminal/SPEC.md)) and `Tereditor.Scintilla` (the code editor control).
