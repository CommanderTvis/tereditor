// Serves the documentation on this computer and rebuilds it when a file changes. The page reloads by itself and keeps its zoom.
import { watch } from "node:fs";
import { join } from "node:path";
import { output } from "./build.ts";

const port = Number(process.env.PORT ?? 4400);
const pages = new Set<ReadableStreamDefaultController<string>>();

async function rebuild() {
  // A process of its own: this one would keep the page's code as it was when the server started.
  const run = Bun.spawn(["bun", join(import.meta.dir, "build.ts"), "--reload"], { stdout: "inherit", stderr: "inherit" });
  // The last good page stays up while a file is being written.
  if (await run.exited === 0) for (const page of pages) page.enqueue("data: \n\n");
}
await rebuild();

let timer: Timer | undefined;
for (const folder of ["content", "src"])
  watch(join(import.meta.dir, folder), { recursive: true }, () => { clearTimeout(timer); timer = setTimeout(() => void rebuild(), 150); });

Bun.serve({
  hostname: "127.0.0.1", port, idleTimeout: 0,
  async fetch(request) {
    const path = decodeURIComponent(new URL(request.url).pathname);
    if (path === "/~reload") {
      let own: ReadableStreamDefaultController<string>;
      return new Response(new ReadableStream<string>({
        start(controller) { own = controller; pages.add(own); },
        cancel() { pages.delete(own); },
      }), { headers: { "content-type": "text/event-stream", "cache-control": "no-store" } });
    }
    if (path.includes("..")) return new Response("Not found", { status: 404 });
    const file = Bun.file(join(output, path.endsWith("/") ? path + "index.html" : path));
    return await file.exists() ? new Response(file, { headers: { "cache-control": "no-store" } }) : new Response("Not found", { status: 404 });
  },
});
console.log(`http://localhost:${port}/`);
