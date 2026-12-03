# Terminal rendering

## How it draws

- The workbench draws on the GPU.
- On macOS, terminals use Ghostty's Metal renderer. Skia is the fallback.
- Mermaid diagrams display as sharp vector images.

## Comparison with Ghostty

Single runs on the same MacBook Pro (October 11, 2026), with a 48 × 93 grid, for 15 seconds at 120 frames per second.

| Metric | tereditor Metal texture | Ghostty |
| --- | ---: | ---: |
| Generated FPS | 108.7 | 109.4 |
| Average draw call | 1.91 ms | 1.22 ms |
| Worst draw call | 56.53 ms | 7.81 ms |

What it shows:

- Both looked smooth, with similar paced output rates.
- Ghostty had shorter draw calls.
- The benchmark measures how fast output is made and written. It does not measure GPU time or frames
  actually shown.

The benchmark sources and commands are in [`benchmarks/ghostty`](../benchmarks/ghostty/README.md).
