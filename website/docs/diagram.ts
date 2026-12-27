// Draws Mermaid at build time, so the page needs no diagram code of its own.
import { renderMermaidSVG } from "beautiful-mermaid";

/** The drawing takes its colors and font from the page (docs.css), so it follows light and dark. */
export function diagram(source: string, id: string): string {
  const svg = renderMermaidSVG(source, { transparent: true });
  return svg
    // Its own style sheet loads a font from the web and would apply to the whole page.
    .replace(/<style>[\s\S]*?<\/style>/g, "")
    .replace(/(<svg[^>]*?) style="[^"]*"/, "$1")
    // Arrowheads are found by id, and a page holds many drawings.
    .replace(/\bid="([^"]+)"/g, (_, name: string) => `id="${id}-${name}"`)
    .replace(/url\(#([^)]+)\)/g, (_, name: string) => `url(#${id}-${name})`);
}
