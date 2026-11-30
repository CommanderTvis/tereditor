# Components under weak-copyleft licenses

None of these affects tereditor's own code. They are unmodified, separately identifiable components.

## libfuse (LGPL-2.1), in the Linux AppImage

The AppImage starts through the AppImage type 2 runtime 20251108
(https://github.com/AppImage/type2-runtime, MIT), which statically links libfuse (LGPL-2.1,
https://github.com/libfuse/libfuse), squashfuse (BSD-2-Clause), zstd, zlib and musl. The LGPL-2.1 text is
in `LGPL-2.1.txt`. The runtime is unmodified; its source is at the URL above. The image is a SquashFS
archive that `./tereditor-*.AppImage --appimage-extract` unpacks, and it can be repacked with a different
runtime, which satisfies the LGPL's replace-the-library requirement.

## Rust crates under MPL-2.0, inside Merman

`cssparser` 0.38.0, `cssparser-macros` 0.7.1 and `dtoa-short` 0.3.5 are used, unmodified, by Merman's
`merman-ffi` (libTereditorMermaid on macOS, Linux and Android, TereditorMermaid.dll on Windows, and the
browser's WASM renderer). The MPL-2.0 text is in `MPL-2.0.txt`. Source: https://crates.io/crates/cssparser,
https://crates.io/crates/cssparser-macros and https://crates.io/crates/dtoa-short; the versions are listed in
`Merman-Crates.txt`.

## Eclipse Layout Kernel (EPL-2.0), in the browser client only

The browser client renders Mermaid with Merman's WASM package `@mermanjs/web-render` 0.11.0, which contains
Merman's Rust translation of the Eclipse Layout Kernel (`merman-elk-layered`, EPL-2.0, selected from
EPL-2.0 OR GPL-3.0-or-later). It is unmodified. The package's notices and the EPL text ship in the browser
bundle under `vendor/Merman-THIRD-PARTY-NOTICES.md` and `vendor/licenses/merman-web/`. Source:
https://github.com/Latias94/merman at commit 2ce0fa4589f13c6c80c4e0be9d3292eedfbc4471
(`crates/merman-elk-layered`). The desktop and Android libraries do not contain it.

## FreeType (FreeType License or GPL-2.0), inside the Ghostty libraries

FreeType is dual-licensed under the FreeType License (FTL) and GPL-2.0. tereditor uses it under the FTL.
The text is in `FreeType-FTL.txt`. This product includes software developed by the FreeType Project
(https://freetype.org). Portions of this software are copyright The FreeType Project (www.freetype.org).
All rights reserved.
