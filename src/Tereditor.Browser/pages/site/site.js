// The page works without this file: it adds Copy buttons to code blocks and marks the current section in the outline.
"use strict";

const status = document.createElement("p");
status.className = "visually-hidden";
status.setAttribute("role", "status");
document.body.append(status);

const counts = new Map();
for (const pre of document.querySelectorAll("pre")) {
  let heading = pre.previousElementSibling;
  while (heading && !/^H[1-6]$/.test(heading.tagName)) heading = heading.previousElementSibling ?? heading.parentElement;
  const name = heading?.textContent ?? "these";
  const count = (counts.get(name) ?? 0) + 1;
  counts.set(name, count);

  const box = document.createElement("div");
  box.className = "code";
  const bar = document.createElement("div");
  bar.className = "copy-bar";
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = "Copy";
  button.setAttribute("aria-label", `Copy ${name} commands${count > 1 ? `, block ${count}` : ""}`);
  let reset;
  button.addEventListener("click", async () => {
    status.textContent = "";
    try {
      await navigator.clipboard.writeText(pre.textContent.replace(/\s+$/, ""));
      button.textContent = status.textContent = "Copied";
    } catch {
      // The browser refused the clipboard: select the text, so the reader can copy it.
      getSelection().selectAllChildren(pre);
      button.textContent = "Selected";
      status.textContent = "Could not copy. The text is selected, so copy it yourself.";
    }
    clearTimeout(reset);
    reset = setTimeout(() => { button.textContent = "Copy"; }, 2000);
  });
  pre.before(box);
  bar.append(button);
  box.append(bar, pre);
}

const links = [...document.querySelectorAll(".outline a")];
const targets = links.map(link => document.getElementById(link.hash.slice(1)));
let queued = false;

function mark() {
  queued = false;
  // The current section is the last heading at or above the top quarter of the window.
  let current = targets.findLastIndex(target => target.getBoundingClientRect().top <= innerHeight / 4);
  // A followed link wins while its heading is near the top, or anywhere in view at the end of the page, where the last
  // sections cannot reach the top. Otherwise the end of the page marks the last entry.
  const atEnd = scrollY > 0 && innerHeight + scrollY >= document.documentElement.scrollHeight - 2;
  const linked = targets.findIndex(target => `#${target.id}` === location.hash);
  const top = linked < 0 ? -1 : targets[linked].getBoundingClientRect().top;
  if (top >= 0 && top <= (atEnd ? innerHeight : innerHeight / 4)) current = linked;
  else if (atEnd) current = targets.length - 1;
  links.forEach((link, index) => {
    if (index === current) link.setAttribute("aria-current", "location");
    else link.removeAttribute("aria-current");
  });
}

function queue() {
  if (queued) return;
  queued = true;
  requestAnimationFrame(mark);
}

addEventListener("scroll", queue, { passive: true });
addEventListener("resize", queue);
addEventListener("hashchange", queue);
mark();
