# Asset provenance

tereditor's own code is licensed under the PolyForm Shield License 1.0.0 (`LICENSE.md`; scope and trademark
exclusions in `NOTICE`). This file records everything that is not that: derived, ported, bundled and
interoperability-only material. Files derived from third-party code also carry a `Derived from` comment naming
the upstream, its license and the text in `licenses/`; formats that cannot hold comments (JSON, SVG, binary) are
named here instead.

Material from ThinkRail (Copyright 2026 JetBrains s.r.o., Apache-2.0, `licenses/Thinkrail-Apache-2.0.txt`) stays
under Apache-2.0. Every ThinkRail-derived file named below was modified for tereditor: translated from
TypeScript to C#, renamed, or reworked for its tools. The upstream repository has no `NOTICE` file.


The browser terminal uses [restty](https://github.com/wiedymi/restty) 0.3.0,
Copyright (c) 2026 Wiedy Mi, MIT, and its bundled text-shaper 0.1.28,
Copyright (c) 2025 wiedymi, MIT. Their notices are in `licenses/Restty-MIT.txt` and
`licenses/TextShaper-MIT.txt`. Restty includes Ghostty/libghostty-vt WASM (MIT;
the Ghostty notice is in `src/Ghostty.Avalonia/Licenses`). The browser supplies the
existing bundled JetBrains Mono font and does not fetch restty's CDN font defaults.

The macOS terminal embeds Ghostty 1.2.3 (MIT), pinned to commit
6d2dd585a5d87fa745d48188dd096ca6e63014d0. See licenses/Ghostty-MIT.txt.
The build backports upstream's configuration-file loader via
`src/Ghostty.Avalonia/Native/ConfigFile.patch` to load the host UI theme.
It also applies `src/Ghostty.Avalonia/Native/MetalTexture.patch` to expose completed
IOSurface-backed Metal render targets to Avalonia and wait for external GPU readers
before Ghostty reuses them. The targets also enable shader sampling.
`src/Ghostty.Avalonia/Native/ScrollbackMemory.patch` preserves enlarged scrollback
page allocations when recycling them, fixing unbounded memory growth.
`src/Ghostty.Avalonia/Native/ExternalIo.patch` adds caller-owned in-process I/O
without starting a Ghostty child or transport.
It appends `src/Ghostty.Avalonia/Native/keyboard-mode.zig` to the embedding runtime, which
implements the agent newline fallback while preserving negotiated keyboard protocols.
`src/Ghostty.Avalonia/Native/CommandEnd.patch` marks the command line of a command that
exited non-zero (OSC 133 D), and `prompt-surface.zig`/`prompts.zig` add prompt features
(command output, click to move, failed-command rows) to the embedding runtime.
Its native library is built from https://github.com/ghostty-org/ghostty with
the Metal renderer; Ghostty's source dependency declarations retain their
upstream licenses.

The alternative Skia terminal uses libghostty-vt from the same repository, pinned
to commit 59c2dc032aba42aa5064bf206cc27286add3e9d8 (MIT). Its C shim and Avalonia
controls live in src/Ghostty.Avalonia; the Ghostty license is included there.
The zsh and bash shell-integration scripts the terminal host injects (shell-integration/) are
tereditor's own, written for tereditor, and are not third-party code.
Ghostty's shell-integration scripts (`share/ghostty`, partly GPL-3.0 as derived from kitty) are not
shipped; of Ghostty's resources only its terminfo entries (MIT) are.

The Skia terminal adapts rendering and output-scheduling designs from
[RoyalTerminal](https://github.com/royalapplications/RoyalTerminal/tree/b740171f3d0ff6e97a1fcc1f58cc311f5dd4507f),
Copyright (c) 2026 Royal Apps, MIT. The retained framebuffer, dirty-row updates,
ASCII batching, text-blob caches and bounded UI output slices are implemented
for tereditor's existing Ghostty/host boundary. Pinned source links are in
[src/Ghostty.Avalonia/README.md](src/Ghostty.Avalonia/README.md#skia-rendering-design);
the original notice is in
[src/Ghostty.Avalonia/licenses/RoyalTerminal-MIT.txt](src/Ghostty.Avalonia/licenses/RoyalTerminal-MIT.txt)
and accompanies build/publish outputs.

The visual layout follows Thinkrail's original-workspace.png and current
workspace specification. scripts/window-probe.m was written by tereditor's
author in the fork's `apps/native` prototype (commit 8229ed8c6) and is licensed as tereditor. The custom file-diff icon is ThinkRail's
`apps/web/public/custom-icons/file-diff-line.svg` (Apache-2.0; licenses/Thinkrail-Apache-2.0.txt).

The workflow skills in src/Tereditor.Plugins.Agent.Skills are adapted from Thinkrail's
packages/pi-thinkrail-workflow/skills (Apache 2.0;
licenses/Thinkrail-Apache-2.0.txt): the text was changed to name tereditor and the tools Claude Code and Codex
sessions have, and large parts remain near-verbatim. The question skill comes from ThinkRail at commit be06fb019,
`shipping-a-pr` from the former ThinkRail fork.

The Discord plugin is ported from ThinkRail's `discord` module, itself a fork of
https://github.com/Azn9/JetBrains-Discord-Integration.

The Claude Code plugin's hook scripts and test (`src/Tereditor.Plugins.ClaudeCode/assets/marketplace/claude-plugin/`,
`hooks.json`, `on-*.sh`, `report-status.sh`, `build-payload.sh` and the hook test) are adapted from the fork's
`packages/plugin-claude-code` plugin payload (Apache 2.0): tereditor's endpoints and tool names replace the
originals, and much of the shell remains near-verbatim.

Mermaid diagrams are laid out by Merman 0.11.0 (https://github.com/Latias94/merman,
MIT OR Apache-2.0): the native standard SDK's released macOS merman-ffi static
library is linked into libTereditorMermaid.dylib, the released Linux shared library ships as
libTereditorMermaid.so, and the Windows and Android libraries are built from the same source commit
(2ce0fa4589f13c6c80c4e0be9d3292eedfbc4471) with the SVG features only. Its SVG is drawn with Svg.Skia (MIT) and
Svg.Custom (MS-PL, licenses/MS-PL.txt). The macOS and Linux libraries embed the Cousine fonts (SIL OFL 1.1); every library carries code
ported from Mermaid, Dagre, Cytoscape and other projects; licenses/Merman/THIRD_PARTY_NOTICES.md
records each with its license, and licenses/Merman/ holds the texts. Merman's Rust crate dependencies
retain their licenses; licenses/Merman-Crates.txt lists each crate with its license. Three crates
(cssparser, cssparser-macros, dtoa-short) are MPL-2.0 and used unmodified; see
licenses/Copyleft-Components.md and licenses/MPL-2.0.txt.

The theme manifests in src/Tereditor.UI/Assets/Themes and `theme.schema.json` are adapted from
Thinkrail's apps/web/src/themes/bundled (Apache 2.0; licenses/Thinkrail-Apache-2.0.txt): a few values differ from the
originals.

The 102 core SVG icons in src/Tereditor.Plugins.UI.Kit/Assets/Icons stay under Remix Icon License 1.0 and may not be
extracted as a standalone icon set. They use the original paths from
@remixicon/react 4.9.0, including the server glyph for Host settings and the cloud glyph for the git Remote block. The alias map is
Assets/Icons/sources.json. The custom file-diff SVG comes from ThinkRail's
apps/web/public/custom-icons/file-diff-line.svg (Apache-2.0).
See licenses/RemixIcon.txt for Remix Icon License 1.0.
Branch Graph's bundled commit and code-file SVG menu glyphs use the same 4.9.0 release and license.
The Host block's radio-tower, plug and unplug glyphs are Lucide 0.460.0 icons (lucide-static, ISC; Copyright Lucide
Contributors, portions Cole Bemis as part of Feather), converted from strokes to filled paths. See licenses/Lucide-ISC.txt.

Geist Regular, Medium, SemiBold and Bold came from the reference's bundled assets.
Geist Book uses the reference native prototype's weight-370 NativeText face;
its family metadata was renamed to register alongside the other Geist faces. It is a Modified Version under the
SIL Open Font License; neither OFL declares a Reserved Font Name.
JetBrains Mono Regular came from the reference's bundled font assets.
Their SIL Open Font Licenses are in src/Tereditor.Plugins.UI.Kit/Assets/Fonts and are
included in the published app's Resources directory.

The public website (src/Tereditor.Browser/pages/site, not part of any app) uses IBM Plex Sans Regular, Bold and Italic
as unmodified WOFF2 files, copied from https://commandertvis.github.io/assets/fonts/ibm-plex-sans. Copyright 2017 IBM
Corp., SIL Open Font License 1.1 with the Reserved Font Name "Plex" (licenses/IBMPlexSans-OFL.txt); the site build
puts that license next to the fonts.

Markdown parsing uses Markdig (BSD-2-Clause). The license texts of the shipped NuGet packages are in `licenses/`:
Avalonia (Avalonia-MIT.txt), SkiaSharp and HarfBuzzSharp (SkiaSharp-MIT.txt, HarfBuzzSharp-MIT.txt), Svg.Skia,
Markdig (Markdig-BSD-2-Clause.txt), Avalonia.Angle on Windows
(Avalonia.Angle-BSD-3-Clause.txt) and the rest in Other-MIT-Packages.txt.
The desktop packages carry the .NET 11 runtime (https://github.com/dotnet/runtime, MIT) in the `plugin-runner` folder, for
external plugins; see licenses/DotNet-Runtime-MIT.txt and, for the third-party code in it, licenses/DotNet-Runtime-NOTICES.txt.
The Browser client bundles Pi's agent loop and provider library (@earendil-works/pi-agent-core, pi-ai, pi-schema and
pi-telemetry 1.7.0, https://github.com/earendil-works/pi, MIT, Copyright (c) 2026 Earendil Inc.). See licenses/Pi-MIT.txt.
The Claude Code plugin reads rules' YAML frontmatter and the Blueprint plugin reads a blueprint's YAML block with YamlDotNet 18.1.2 (MIT);
see licenses/YamlDotNet.txt.
The EPUB Reader plugin reads EPUB packages with VersOne.Epub 3.3.6 (Unlicense, https://github.com/vers-one/EpubReader),
which has no further dependencies on .NET Standard 2.0; see licenses/VersOne.Epub-Unlicense.txt.

PDF Preview renders through PDFium 156.0.8076 from bblanchon.PDFium.macOS/Linux, and from
bblanchon.PDFium.Android in the Android client.
The Linux AppImage starts with the AppImage type 2 runtime 20251108 (https://github.com/AppImage/type2-runtime, MIT License,
Copyright (c) 2004-23 probonopd), which links its own libraries statically; appimagetool 1.9.1 (MIT License) writes the image
and is not part of it. Both are fetched at the pinned checksums in mise.toml.
The browser client uses the same chromium/8076 release's official PDFium WASM distribution and
Merman 0.11.0's WASM SVG renderer (@mermanjs/web-render), which also carries ELK (EPL-2.0) and
RaTeX. Their licenses and the project's dependency notices are included in the
browser bundle under `vendor/`; native terminal/editor dependencies retain the licenses listed here.
The PDFium license and the linked libraries' notices from the checksummed
chromium/8076 release archive are collected in licenses/PDFium.txt.

The Claude Code plugin's monochrome `assets/claude.svg` is the fork's recolored
Material Icon Theme Claude mark (MIT; Copyright 2025 Material Extensions).
See licenses/Material-Icon-Theme-MIT.txt and the upstream license at
https://github.com/material-extensions/vscode-material-icon-theme/blob/main/LICENSE.

Side resize projection adapts the constraint and delta-distribution rules from
react-resizable-panels 2.1.9 (Copyright 2023 Brian Vaughn, MIT).
See licenses/React-Resizable-Panels.txt; no JavaScript runtime is bundled.

The code editor is a managed C# port of parts of Scintilla 5.6.7 (Copyright 1998-2021 Neil
Hodgson and contributors; no Lexilla code). See licenses/Scintilla.txt, the same text as
src/Tereditor.Scintilla/licenses/Scintilla.txt. Core/ (SplitVector, Partitioning, RunStyles, CellBuffer, UndoHistory,
ContractionState, Decoration, CharClassify, LineAnnotation, Selection, Document) and Editing/KeyMap are close
translations of the upstream files they name; Editing/Editor and View/EditView, ViewStyle and ScintillaMessage are
trimmed adaptations; tests/Tereditor.Checks/ScintillaCore ports Scintilla's test/unit. Text shaping, bidi and the
Avalonia control are tereditor's own.
The editor's drawing uses SkiaSharp 4.156.3, the version Avalonia’s Skia backend
and Svg.Skia share in this app;
SkiaSharp, Skia, HarfBuzzSharp and HarfBuzz retain their NuGet package licenses. No Cocoa Scintilla view
or Lexilla binary is bundled.

File Icons bundles 1,251 recolored SVGs generated from Material Icon Theme 5.38.1
(MIT; Copyright 2025 Material Extensions). See licenses/Material-Icon-Theme-MIT.txt.
The source archive checksum is pinned in the plugin generator; generated assets are build output.
Settings › Plugins draws the single-color language logos from this set on its category chips.

Codex uses Tomlyn 2.10.1 (BSD-2-Clause; Copyright 2019–2026 Alexandre Mutel).
See licenses/Tomlyn-BSD-2-Clause.txt. Its Codex SVG derives from LobeHub Icons
(MIT; Copyright 2023 LobeHub); see licenses/LobeHub-Icons-MIT.txt. The fallback
OpenAI glyph is covered by the existing Remix Icon notice.

The omp plugin's monochrome `assets/omp.svg` is omp's π mark, taken from the header of
https://omp.sh/ (the site of oh-my-pi, https://github.com/can1357/oh-my-pi, MIT; Copyright 2025 Mario
Zechner, 2025-2026 Can Bölük, 2026 Stencil Labs, Inc.) and redrawn as one `currentColor` path without
its gradient. With colored agent icons the app draws the mark in its colors instead
(`assets/omp-color.svg`): the path of `packages/collab-web/src/components/shell/OmpMark.tsx` and the
gradient colors of `packages/collab-web/src/styles/tokens.css` in that repository, converted from oklch
to sRGB. See licenses/oh-my-pi-MIT.txt. The mark identifies omp only; its name and mark remain its owners'.

The Android client uses Avalonia.Android 12.2.1 (MIT, as Avalonia). Through it the package
includes the .NET bindings Xamarin.AndroidX.AppCompat 1.7.1.3, Xamarin.AndroidX.DocumentFile
1.1.0.3 and Xamarin.AndroidX.Window 1.5.1.2 with their AndroidX, Kotlin, kotlinx, Guava
ListenableFuture, JetBrains Annotations and JSpecify dependencies: the bindings are MIT
(Copyright .NET Foundation Contributors) and the bound libraries Apache-2.0.
See licenses/AndroidX-Bindings.txt. SkiaSharp and HarfBuzzSharp's Android native assets
retain their NuGet package licenses.

The Android terminal
library is libghostty-vt at the commit above and links only the system C library.
Krafs.Publicizer 2.3.2 (MIT) is used while building the Android client and is not
redistributed.

The QR code in Settings › Host is generated with QRCoder 1.8.0 (MIT); see licenses/QRCoder-MIT.txt.
The Android client reads it through Google Play services' code scanner
(Xamarin.GooglePlayServices.Code.Scanner 116.1.0.17 bindings, MIT, over Google's ML Kit code scanner;
the Play services and ML Kit libraries it packages are covered by the Android Software Development Kit License
and the ML Kit terms); the
two QR icons come from the same Remix Icon set as the other SVG glyphs.
Syntax highlighting uses TextMateSharp and TextMateSharp.Grammars 2.0.4 (MIT),
with their Onigwrap 1.0.11 / Oniguruma native dependency. The engine license is
in licenses/TextMateSharp-MIT.txt; native dependency notices and licenses are in
licenses/Onigwrap-MIT.txt and licenses/Onigwrap-NOTICES.txt. Bundled grammars retain their upstream provenance
in the embedded grammar resources. Supplementary grammar files under the UI kit's Editor/Grammars are:

- Kotlin: fwcd/vscode-kotlin, commit 4a7c1538754828c1d22a8bee8ff3400045b4352a,
  syntaxes/kotlin.tmLanguage.json (MIT; licenses/KotlinGrammar.txt).
- Scala: scala/vscode-scala-syntax, commit 6dbe37fdda3610967e28717b31697e9699865641,
  syntaxes/Scala.tmLanguage.json (MIT; licenses/ScalaGrammar.txt).

The Scala grammar descends from the Scala TextMate bundles that scala/vscode-scala-syntax is based on.
`gitattributes.json` is tereditor's own grammar, written for this project.
Git ignore highlighting uses TextMateSharp.Grammars' bundled source.ignore grammar.

- TOML: tamasfe/taplo, commit 08f343be02ce1b20296470396a42f0fa47820449,
  editors/vscode/toml.tmLanguage.json (MIT; licenses/TomlGrammar.txt).
- Fish: bmalehorn/vscode-fish, commit 0741d59ecf3d2aa018543747874eb8f34c655612,
  syntaxes/fish.tmLanguage.json (MIT; licenses/FishGrammar.txt).

The optional IntelliJ language-service adapter uses published catalog metadata and protocol
conventions from [JetBrains/intellij-lsp.nvim](https://github.com/JetBrains/intellij-lsp.nvim),
revision 77dc3e118a381e59f0d0b3e368e4b3a088280ab7, Copyright 2026 JetBrains s.r.o., Apache 2.0.
tereditor independently implements these conventions in C#; no Neovim runtime is included.
The first adaptation used revision 9cfad18005470e4187090013e08f92ec9e437219; the catalog was last checked at the one above.
See `licenses/intellij-lsp.nvim.LICENSE.txt` and `licenses/intellij-lsp.nvim.NOTICE.md`.
The proprietary JetBrains server is a separate product and is not bundled or licensed by this notice.


Optional JetBrains Context uses an unmodified, separately downloaded proprietary CLI.
tereditor ships its adapter only; no Context binary or proprietary source is bundled.
The actual user must accept the selected artifact's applicable CLI EAP and AI terms.
Public integration documentation at https://github.com/JetBrains/context is a protocol
reference, not a license to redistribute the CLI.


The IntelliJ IDEA product icon is an unmodified asset
from https://www.jetbrains.com/company/brand/ and its published downloads. Used to identify
tereditor's integrations under the JetBrains Brand Guidelines, not as tereditor branding.
Copyright © 2026 JetBrains s.r.o. IntelliJ IDEA and the IntelliJ IDEA logo are trademarks of JetBrains s.r.o.

Code Intelligence language icons preserve the original colors of Material Icon Theme v5.38.1
(the same pinned MIT-licensed source as the core file icons).

Provider-specific icons are unmodified assets from the publishers’ repositories; each ships as its
language server plugin's `Icon.png` or `Icon.svg`. Assets/LanguageIcons/SOURCES.json records pinned source revisions and SHA-256 digests;
licenses/lsp-icon-* retain their applicable repository licenses. These identify integrations
and do not imply publisher endorsement.

The Pi plugin's `assets/pi.svg` is Pi's mark from https://pi.dev/press-kit. `assets/pi-color.svg` is the same drawing with
colors measured from the logo on pi.dev. The mark identifies the integration only and remains its owners'.

Freehand (https://github.com/microsoft/FreeHand, PyPI `freehand-ai`, MIT) is not bundled: the user installs or downloads it.
The plugin's `assets/freehand.svg` is a generic pen, not Freehand's mark.

The Discord mark (`Brands/discord.svg`, the Discord plugin's `assets/discord.svg`) is the Simple Icons Discord glyph
(CC0-1.0, https://simpleicons.org); the GitHub and Gitea marks are Simple Icons too and the Tailscale icon is from Tailscale's
press kit (see each plugin's `NOTICE.md`). Discord, GitHub, Gitea, Forgejo, Claude and Tailscale are trademarks of their owners.
Plugins settings reuses the bundled Claude and Discord mark silhouettes with their brand colors.
Their original provenance and licensing remain those of the bundled plugin assets; this
presentation does not imply affiliation with either vendor.

The Android client embeds Tailscale v1.104.1 (`tsnet`, BSD-3-Clause) and its Go
runtime. Source, pinned module checksums and the Tailscale license are under
`src/Tereditor.Android/Tailscale.Native`. The native build stages the Go license
and module license notices into the APK's `assets/licenses/tailscale` directory.
The browser client downloads, on request, a WebAssembly build of Tailscale v1.104.1 (BSD-3-Clause) adapted from
upstream `cmd/tsconnect`, with its Go runtime and Go's `wasm_exec.js`. Source, pinned module checksums and the
Tailscale license are under `src/Tereditor.Browser/Tailscale.Wasm`; the build serves the Go license and the
module license notices beside the module under `tailscale/licenses`.
Tailscale is a trademark of Tailscale Inc.; this integration does not imply endorsement.

Native libraries inside the Ghostty terminal libraries (oniguruma, HarfBuzz, highway, wuffs, spirv-cross, glslang,
sentry, Dear ImGui, utfcpp, libpng, zlib, simdutf, uucode, the Nerd Fonts Symbols and JetBrains Mono fonts) have their
license texts in `licenses/Ghostty-Dependencies.txt`. FreeType is used under the FreeType License
(`licenses/FreeType-FTL.txt`). The Linux AppImage runtime statically links libfuse (LGPL-2.1,
`licenses/LGPL-2.1.txt`); see `licenses/Copyleft-Components.md`.

Interoperability. tereditor talks to tools through their public protocols (Language Server Protocol, MCP, JSON-RPC,
the Claude Code and Codex CLIs' stream and hook formats, the JetBrains Context and intellij-lsp.nvim conventions).
The IDE bridge in `src/Tereditor.Plugins.ClaudeCode/Host/IdeBridge` implements the MCP/JSON-RPC shapes a `claude` CLI
expects from an IDE, which Anthropic does not document; as the source comment states, they were read off the CLI
itself and Anthropic's VS Code and JetBrains extensions, and the checks pin them. The Env plugins' JSON formats come
from the tools' documentation.

The ACP plugin's `assets/acp.svg` is the Agent Client Protocol logomark from its official brand assets
(https://agentclientprotocol.com/brand), recolored to currentColor on a square canvas; see NOTICE.

Bun 1.4.4 (https://github.com/oven-sh/bun, MIT License; its release also carries the notices of the libraries linked into it,
among them JavaScriptCore under the LGPL-2.1) is not bundled. tereditor downloads the official release archive for the platform
on first use into its managed cache, after checking its pinned SHA-256, and starts it as a separate program to run the JavaScript
language servers and the ACP plugin's npx agents.

The A2UI checks vendor material from [a2ui-project/a2ui](https://github.com/a2ui-project/a2ui) at commit
`aaf3b14ece0688a1818bd968cf2991ed85899d8e` (Copyright 2024 Google LLC, Apache-2.0, `licenses/Apache-2.0.txt`):
`tests/Tereditor.Checks/Fixtures/a2ui/catalog.json` and `examples/*.json` (the v1.0 basic catalog and its examples,
copied unchanged), `catalogs/*.json` (conformance test catalogs, unchanged) and `conformance.json` (cases from
`conformance/core/*.yaml`, converted from YAML to JSON and filtered to protocol 1.0). The A2UI engine
(`src/Tereditor.A2ui`) implements the protocol from its published specification; it contains no upstream code.

The A2UI renderer's icons (`src/Tereditor.A2ui.Avalonia/A2uiIcons.cs`) are path data from Remix Icon 4.9.0 under
Remix Icon License 1.0 (`licenses/RemixIcon.txt`). They are drawn inside the app and are not offered as a standalone icon set.
