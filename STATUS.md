# tereditor status

Work that is still open. The linked specs hold the details.

## Missing

- The "Close this terminal?" question stays open when another client closes the same terminal.
  [Terminal spec](src/Tereditor.UI/Terminal/SPEC.md#shared-terminals)
- Keymaps cannot be imported, exported or set per workspace, and a shortcut cannot have several steps.
  [UI spec](src/Tereditor.UI/SPEC.md#not-built)
- The browser client runs on one thread until dotnet/runtime#137903 is fixed.
  [Browser spec](src/Tereditor.Browser/SPEC.md#build-and-startup-on-net-11)
- The browser tab's Pi cannot use a custom provider, has no Google key row and has no place to enter a JetBrains AI
  token, though the Playground guide names Google and JetBrains AI. [Browser spec](src/Tereditor.Browser/SPEC.md#pi-in-the-tab)
- Runtime async is off, because .NET 11.0.0 has defects in it: a possible heap corruption, memory leaks and a lost
  local. Turn it back on after .NET 11.0.1, once that release's notes show the fixes.
  [Building](docs/develop/building.md#runtime-async)
- External plugins run only in Developer Mode, unsandboxed. They cannot use most of the host API yet (terminals,
  workspaces, Git, language servers, routes), the packages do not ship the plugin runner, and the browser and Android
  apps do not show an external plugin's UI half. [Plugin API spec](src/Tereditor.Plugins.Api/SPEC.md#where-the-isolated-runtime-stands)

## Missing tests

- External plugin views on a real Mac and Windows: frame pacing on a real display, sharp text on a Retina and a 125%/150%
  screen and while moving a window between screens, live resize, drag out into the app, and the full collections a stream
  of plugin frames causes in the headless checks (about four a second, source not found). Shared GPU textures (IOSurface,
  D3D11) are not built; remote clients take no copy or drag out of a plugin. [Plugin API spec](src/Tereditor.Plugins.Api/SPEC.md#ui-halves)
- Closing a view while it still loads: [Visualize drawings](src/Tereditor.Plugins.Visualize/SPEC.md#remaining-verification),
  [PDF files](src/Tereditor.UI/Resources/Pdf/SPEC.md#remaining-port-gates) and
  [Git Graph](src/Tereditor.Plugins.BranchGraph/SPEC.md#checks-and-remaining-gates).
- One terminal's drawing in [two windows](src/Tereditor.Plugins.Visualize/SPEC.md#remaining-verification), and focus after a
  switch between workspaces that reuse a tab ID. [Docking spec](src/Tereditor.UI/Docking/SPEC.md)
- Claude Code IDE actions and failures, settings dialogs, account views and review over MCP.
  [Claude Code spec](src/Tereditor.Plugins.ClaudeCode/SPEC.md#verification-and-remaining-gates)

## Failing checks

- With `TEREDITOR_TEST_GIT_SOURCE` set, `--branch-graph` never shows the switch-back panel again and `--git-host`
  gets the workspace badge total wrong. Both fail on the base too; the cause is not found.
  [Git Graph spec](src/Tereditor.Plugins.BranchGraph/SPEC.md#checks-and-remaining-gates)

## Not tried yet

Nobody has recorded a run of these on the real system. Automated checks cover parts of some.

- macOS: clicking an away notification in the signed app to reach the right terminal.
  [UI spec](src/Tereditor.UI/SPEC.md#away-notifications)
- macOS: several windows with the real menu bar, and their order after a restart. [UI spec](src/Tereditor.UI/SPEC.md#windows)
- Trackpad pinch zoom on [PDF files](src/Tereditor.UI/Resources/Pdf/SPEC.md#remaining-port-gates) and
  [diagrams](src/Tereditor.Plugins.UI.Kit/SPEC.md#agent-visualizations).
- The Windows app in a real window: typing with an input method (IME), clipboard, editor and connecting to a host. CI runs only
  windowless checks. [Terminals spec](src/Tereditor.Host.Core/Terminals.SPEC.md#windows-verification-scope)
- The Linux app on a real desktop, x64 or ARM64: AppImage start, window managers, HiDPI, Wayland, IME, clipboard, file drops,
  notifications, opening and trashing files, and workspace copies on btrfs or XFS. [UI spec](src/Tereditor.UI/SPEC.md)
- The browser client in Safari and Firefox, with keyboards outside macOS, on a Retina screen, with the notification permission
  prompt and behind an HTTPS proxy. [Browser spec](src/Tereditor.Browser/SPEC.md)
- The browser checks since their latest changes. CI runs them only when started by hand.
  [Check reference](docs/develop/agent-reference.md)
- Android beyond a short try on one phone: a full pass, QR scanning, other keyboards, TalkBack, plugin panels and HTTPS hosts.
  [Android spec](src/Tereditor.Android/SPEC.md#validation)
- Tailscale pairing between real devices, from Android and the browser: sign-in, approval, reconnect and revoke.
  [Tailscale spec](src/Tereditor.Plugins.Tailscale/SPEC.md#verification)
  Whether pairing should keep a listener of its own beside the shared one is still open.
- Google Antigravity in a terminal with a signed-in `agy`: its prompt box, its states during a turn, and whether it asks to trust
  tereditor's folder. [Antigravity spec](src/Tereditor.Plugins.Antigravity/SPEC.md#terminal)
- Long sessions with real [Claude Code](src/Tereditor.Plugins.ClaudeCode/SPEC.md#verification-and-remaining-gates) and
  [Codex](src/Tereditor.Plugins.Codex/SPEC.md#current-implementation-and-remaining-gates): typing during output, interrupts,
  restarts, sign-in or model changes and remote reconnects.
- A [Blueprint](src/Tereditor.Plugins.Blueprint/SPEC.md) written by a real agent, and presence in a real
  [Discord](src/Tereditor.Plugins.Discord/SPEC.md#checks) app.
