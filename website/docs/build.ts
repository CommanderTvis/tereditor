// Builds the documentation into artifacts/docs-site: one static page that shows the first sentence without JavaScript, the
// script that zooms, and the images the XML names. `--check` only reads the XML and reports what is wrong with it.
import { cpSync, mkdirSync, rmSync } from "node:fs";
import { join, resolve } from "node:path";
import { createElement } from "react";
import { renderToStaticMarkup, renderToString } from "react-dom/server";
import { type Library, read } from "./read.ts";
import { parts, plain, type Topic } from "./model.ts";
import { App, Everything } from "./src/App.tsx";
import { agentFiles } from "./text.ts";

const here = import.meta.dir;
const repository = resolve(here, "../..");
export const output = join(repository, "artifacts", "docs-site");

export async function build(extra = "", lenient = false): Promise<Library> {
  const library = read(join(here, "content", "index.xml"), here, repository, lenient);
  const bundle = await Bun.build({ entrypoints: [join(here, "src/client.tsx")], minify: true, target: "browser", define: { "process.env.NODE_ENV": '"production"' }, naming: "docs-[hash].js" });
  if (!bundle.success) throw new Error(bundle.logs.join("\n"));
  rmSync(output, { recursive: true, force: true });
  mkdirSync(join(output, "images"), { recursive: true });
  const script = bundle.outputs[0]!, name = script.path.replace(/^.*\//, "");
  await Bun.write(join(output, name), script);
  const site = join(repository, "src/Tereditor.Browser/pages/site");
  await Bun.write(join(output, "docs.css"), await Bun.file(join(site, "site.css")).text() + await Bun.file(join(here, "src/docs.css")).text());
  cpSync(join(site, "fonts"), join(output, "fonts"), { recursive: true });
  cpSync(join(repository, "licenses/IBMPlexSans-OFL.txt"), join(output, "fonts/ibm-plex-sans/OFL.txt"));
  cpSync(join(repository, "src/Tereditor.Browser/wwwroot/favicon.png"), join(output, "favicon.png"));
  // The bundle carries React; its license travels with it.
  await Bun.write(join(output, "licenses.txt"), (await Promise.all(["react", "react-dom", "scheduler"].map(async name => `${name}\n\n${await Bun.file(join(here, "node_modules", name, "LICENSE")).text()}`))).join("\n\n"));
  for (const [target, source] of library.images) cpSync(source, join(output, target));
  const base = lenient ? `http://localhost:${process.env.PORT ?? 4400}/` : "https://commandertvis.github.io/tereditor/docs/";
  for (const [target, text] of agentFiles(library.root, base)) await Bun.write(join(output, target), text + "\n");
  const agents = `${base}${library.root.id}.md`;
  const about = plain(library.root.say);
  // "<" cannot end the script element early.
  const data = JSON.stringify({ root: library.root, terms: library.terms }).replaceAll("<", "\\u003c");
  await Bun.write(join(output, "index.html"), `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>tereditor documentation</title>
<meta name="description" content="${Bun.escapeHTML(about)}">
<link rel="canonical" href="https://commandertvis.github.io/tereditor/docs/">
<link rel="icon" type="image/png" href="favicon.png">
<link rel="preload" href="fonts/ibm-plex-sans/IBMPlexSans-Regular.woff2" as="font" type="font/woff2" crossorigin>
<link rel="stylesheet" href="docs.css">
<script>/Android|iPhone|iPad|iPod/.test(navigator.userAgent)||(document.documentElement.dataset.keys=/Mac/.test(navigator.platform)?"mac":"other")</script>
</head>
<body>
<div id="page">${renderToString(createElement(App, { root: library.root, terms: library.terms, agents }))}</div>
<noscript><style>main{display:none}</style><ul>${renderToStaticMarkup(createElement(Everything, { topic: library.root }))}</ul></noscript>
<script type="application/json" id="docs" data-agents="${agents}">${data}</script>
<script type="module" src="${name}"></script>${extra}
</body>
</html>
`);
  return library;
}

export const count = (topic: Topic): number => 1 + parts(topic).reduce((sum, part) => sum + count(part), 0);

if (import.meta.main) {
  try {
    const library = process.argv.includes("--check") ? read(join(here, "content", "index.xml"), here, repository) : await build(process.argv.includes("--reload") ? '<script>new EventSource("/~reload").onmessage=()=>location.reload()</script>' : "", process.argv.includes("--reload"));
    console.log(`${count(library.root)} statements in ${library.files.length} files` + (process.argv.includes("--check") ? "." : `, written to ${output}`));
  } catch (error) { console.error((error as Error).message); process.exit(1); }
}
