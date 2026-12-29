# tereditor status

Work that is still open.

## Missing

- The "Close this terminal?" question stays open when another client closes the same terminal.
- Keymaps cannot be imported, exported or set per workspace, and a shortcut cannot have several steps.
- Diagrams: titles of timeline and journey diagrams, and stacked event text in timelines, draw wrongly in Svg.Skia.
- The browser client runs on one thread until dotnet/runtime#137903 is fixed.
- The browser tab's Pi cannot use a custom provider, has no Google key row and has no place to enter a JetBrains AI
  token, though the Playground guide names Google and JetBrains AI.
- Runtime async is off, because .NET 11.0.0 has defects in it: a possible heap corruption, memory leaks and a lost
  local. Turn it back on after .NET 11.0.1, once that release's notes show the fixes.
  [Runtime async](website/docs/content/develop/platform.xml)
- External plugins run only in Developer Mode, in a sandbox. On macOS it needs `sandbox-exec`, which Apple calls
  deprecated. On Windows a plugin cannot reach `localhost`. Plugins cannot use most of the host API yet (terminals,
  workspaces, Git, language servers, routes), and the browser and Android apps do not show an external plugin's UI half.

## Missing tests

- The plugin sandbox outside Linux x64: only CI runs it on macOS, Windows and ARM64. Nobody tried it in a container or on a
  system that turns Landlock off, where external plugins must refuse to start.
- External plugin views on a real Mac and Windows: frame pacing on a real display, sharp text on a Retina and a 125%/150%
  screen and while moving a window between screens, live resize, drag out into the app, and the full collections a stream
  of plugin frames causes in the headless checks (about four a second, source not found). Shared GPU textures (IOSurface,
  D3D11) are not built; remote clients take no copy or drag out of a plugin.
- Closing a view while it still loads: Visualize drawings, PDF files and Git Graph. The native look of Git Graph.
- One terminal's drawing in two windows, and focus after a switch between workspaces that reuse a tab ID.
- Layout: a workspace switch during a tab drag or a side resize, and drops into a folded side pane.
- The checks' own cleanup on Windows: an interrupted run can leave child processes behind.
- Claude Code IDE actions and failures, settings dialogs, account views and review over MCP.

## Not tried yet

Nobody has recorded a run of these on the real system. Automated checks cover parts of some.

- macOS: clicking an away notification in the signed app to reach the right terminal.
- macOS: several windows with the real menu bar, and their order after a restart.
- Trackpad pinch zoom on PDF files and diagrams.
- The Windows app in a real window: typing with an input method (IME), clipboard, editor and connecting to a host. CI runs only
  windowless checks.
- The Linux app on a real desktop, x64 or ARM64: AppImage start, window managers, HiDPI, Wayland, IME, clipboard, file drops,
  notifications, opening and trashing files, and workspace copies on btrfs or XFS.
- The browser client in Safari and Firefox, with keyboards outside macOS, on a Retina screen, with the notification permission
  prompt and behind an HTTPS proxy.
- The browser checks since their latest changes. CI runs them only when started by hand.
  [Check reference](website/docs/content/develop/checks.xml)
- Android beyond a short try on one phone: a full pass, QR scanning, other keyboards, TalkBack, plugin panels and HTTPS hosts.
- Tailscale pairing between real devices, from Android and the browser: sign-in, approval, reconnect and revoke.
  Whether pairing should keep a listener of its own beside the shared one is still open.
- Google Antigravity in a terminal with a signed-in `agy`: its prompt box, its states during a turn, and whether it asks to trust
  tereditor's folder.
- Antigravity's Bypass permissions with a signed-in account: a real turn in a terminal, and a chat that switches it off and on.
- Long sessions with real Claude Code and Codex: typing during output, interrupts, restarts, sign-in or model
  changes and remote reconnects.
- A Blueprint written by a real agent, and presence in a real Discord app.
