// Reads the documentation XML (README.md describes the format) and refuses what would not zoom well: a wall of text at a
// shallow level, a broken reference. Every problem names its file and line.
import { existsSync, readFileSync } from "node:fs";
import { dirname, relative, resolve } from "node:path";
import { SaxesParser } from "saxes";
import { apiTopics, pendingFile } from "./api.ts";
import { diagram } from "./diagram.ts";
import { type Arrow, type Block, type Inline, plain, type Topic } from "./model.ts";
import { code, type Language, languageOf, languages } from "./highlight.ts";

const limits = { first: 150, fact: 560, parts: 14, row: 4, arrow: 28, meaning: 200, name: 26 };

interface Node { name: string; attributes: Record<string, string>; children: (Node | string)[]; file: string; line: number }

export interface Library { root: Topic; files: string[]; images: Map<string, string>; /** What each term means, by its name. */ terms: Record<string, string> }

/** With `lenient`, for the local page while files are being written, problems are only reported. */
export function read(entry: string, base: string, repository: string, lenient = false): Library {
  let diagrams = 0;
  const problems: string[] = [];
  const files: string[] = [];
  const images = new Map<string, string>();
  const ids = new Map<string, Node>();
  const references: [string, Node][] = [];
  const terms = new Map<string, { meaning: string; node: Node; used: boolean }>();
  const forms = new Map<string, string>();
  /** The topic of the file that a <topic src> takes. */
  const opened = new Map<Node, Node>();
  let anyTerm: RegExp | undefined;
  const fail = (node: Pick<Node, "file" | "line">, text: string) => { problems.push(`${relative(base, node.file)}:${node.line}: ${text}`); };

  function parse(file: string, from?: Node): Node | undefined {
    if (!existsSync(file)) { fail(from ?? { file, line: 1 }, `${relative(base, file)} does not exist.`); return; }
    if (files.includes(file)) { fail(from ?? { file, line: 1 }, `${relative(base, file)} is used twice.`); return; }
    files.push(file);
    const parser = new SaxesParser();
    const stack: Node[] = [];
    let root: Node | undefined;
    parser.on("opentag", tag => {
      const node: Node = { name: tag.name, attributes: tag.attributes as Record<string, string>, children: [], file, line: parser.line };
      stack.at(-1)?.children.push(node);
      root ??= node;
      stack.push(node);
    });
    parser.on("closetag", () => { stack.pop(); });
    const text = (value: string) => { stack.at(-1)?.children.push(value); };
    parser.on("text", text);
    parser.on("cdata", text);
    try { parser.write(readFileSync(file, "utf8")).close(); }
    catch (error) { fail({ file, line: parser.line }, (error as Error).message.replace(/^\d+:\d+: /, "")); return; }
    return root;
  }

  const allow = (node: Node, ...names: string[]) => {
    for (const name of Object.keys(node.attributes))
      if (!names.includes(name)) fail(node, `<${node.name}> has no attribute "${name}".`);
  };
  const need = (node: Node, name: string): string => {
    const value = node.attributes[name];
    if (!value) fail(node, `<${node.name}> needs ${name}="…".`);
    return value ?? "";
  };

  /** The terms.xml beside the entry: the words that the page explains. */
  function readTerms(file: string) {
    const root = parse(file);
    for (const node of root ? elements(root) : []) {
      if (node.name !== "term") { fail(node, "This file holds <term>."); continue; }
      allow(node, "name", "also");
      const name = need(node, "name"), meaning = plain(inline(node));
      if (meaning.length > limits.meaning) fail(node, `A meaning has at most ${limits.meaning} characters, this one has ${meaning.length}.`);
      terms.set(name, { meaning, node, used: false });
      for (const form of [name, ...(node.attributes.also?.split(", ") ?? [])]) {
        if (forms.has(form)) fail(node, `"${form}" is explained twice.`);
        forms.set(form, name).set(form + "s", name);
      }
    }
    const words = [...forms.keys()].sort((a, b) => b.length - a.length).map(form => form.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"));
    if (words.length > 0) anyTerm = new RegExp(`(?<![\\w./~-])(?:${words.join("|")})(?![\\w/]|\\.\\w)`, "g");
  }

  /** The text with its terms marked, each once in a sentence. */
  function explained(text: string, seen: Set<string>): Inline[] {
    if (!anyTerm) return [text];
    const result: Inline[] = [];
    let from = 0;
    for (const match of text.matchAll(anyTerm)) {
      const name = forms.get(match[0])!;
      if (seen.has(name)) continue;
      seen.add(name);
      terms.get(name)!.used = true;
      result.push(text.slice(from, match.index), { term: name, text: [match[0]] });
      from = match.index + match[0].length;
    }
    return [...result, text.slice(from)];
  }

  function inline(node: Node, seen = new Set<string>()): Inline[] {
    const result: Inline[] = [];
    for (const child of node.children) {
      if (typeof child === "string") {
        const text = child.replace(/\s+/g, " ");
        // A link has its own meaning, and code is not prose.
        result.push(...["see", "a", "c", "key", "arrow", "term"].includes(node.name) ? [text] : explained(text, seen));
        continue;
      }
      switch (child.name) {
        case "c": allow(child); result.push({ code: plain(inline(child)) }); break;
        case "key": allow(child, "mac"); result.push({ key: plain(inline(child)), ...(child.attributes.mac ? { mac: child.attributes.mac } : {}) }); break;
        case "b": allow(child); result.push({ strong: inline(child, seen) }); break;
        case "see": allow(child, "ref"); references.push([need(child, "ref"), child]); result.push({ see: child.attributes.ref ?? "", text: inline(child) }); break;
        case "a": allow(child, "href"); result.push({ href: need(child, "href"), text: inline(child) }); break;
        default: fail(child, `<${child.name}> cannot stand inside a sentence.`);
      }
    }
    if (typeof result[0] === "string") result[0] = result[0].trimStart();
    const last = result.length - 1;
    if (typeof result[last] === "string") result[last] = (result[last] as string).trimEnd();
    const filled = result.filter(part => part !== "");
    if (filled.length === 0) fail(node, `<${node.name}> is empty.`);
    return filled;
  }

  const elements = (node: Node): Node[] => node.children.filter((child): child is Node => {
    if (typeof child !== "string") return true;
    if (child.trim()) fail(node, `Put the text "${child.trim().slice(0, 40)}" into <say> or <fact>.`);
    return false;
  });

  function topic(node: Node, step = false): Topic {
    if (node.attributes.src) {
      allow(node, "src");
      if (node.children.length > 0) fail(node, "A topic from another file has no content of its own.");
      const other = parse(resolve(dirname(node.file), node.attributes.src), node);
      if (other && other.name !== "topic" && other.name !== "fact") fail(other, "A file holds one <topic>.");
      if (other) opened.set(node, other);
      return other ? topic(other, step) : { id: "", say: ["?"], body: [] };
    }
    if (node.name === "fact") {
      allow(node, "id", "name");
      const name = node.attributes.name;
      if (name && name.length > limits.name) fail(node, `A name has at most ${limits.name} characters.`);
      const id = node.attributes.id ?? `${relative(base, node.file).replace(/^content\/|\.xml$/g, "")}:${node.line}`;
      claim(id, node);
      const say = inline(node);
      if (plain(say).length > limits.fact) fail(node, `A fact has at most ${limits.fact} characters, this one has ${plain(say).length}.`);
      return { id, ...(name ? { name } : {}), say, body: [] };
    }
    allow(node, "id", "name");
    const id = need(node, "id"), name = node.attributes.name;
    if (step && name) fail(node, "A step has its number and needs no name.");
    if (name && name.length > limits.name) fail(node, `A name has at most ${limits.name} characters.`);
    if (id && !/^[a-z0-9]+(-[a-z0-9]+)*$/.test(id)) fail(node, `The id "${id}" may hold lowercase letters, digits and hyphens.`);
    claim(id, node);
    let say: Inline[] | undefined;
    const body: Block[] = [];
    for (const child of elements(node)) {
      if (child.name !== "say") { body.push(...block(child)); continue; }
      allow(child);
      if (say || body.length > 0) { fail(child, "A topic starts with its one <say>. Further sentences are <fact>s: they appear under it."); continue; }
      say = inline(child);
      const length = plain(say).length;
      if (length > limits.first) fail(child, `This sentence has ${length} characters, at most ${limits.first} are allowed: say less here, and the rest in a <fact> under it.`);
    }
    if (!say) { fail(node, `<topic id="${id}"> needs a <say>.`); say = ["?"]; }
    if (body.length === 0) fail(node, "There is nothing to zoom into: make it a <fact>, or add what belongs under it.");
    const count = body.reduce((sum, item) => sum + (item.kind === "topic" ? 1 : 0), 0);
    headlines(node);
    if (count > limits.parts) fail(node, `"${id}" has ${count} parts. Group them: a reader sees at most ${limits.parts} at once.`);
    return { id, ...(name ? { name } : {}), say, body };
  }

  const spoken = (node: Node): string => node.children.map(child => typeof child === "string" ? child : spoken(child)).join("");
  const stems = (text: string) => text.toLowerCase().split(/[^\p{L}\p{N}.]+/u).filter(Boolean).map(word => word.replace(/s$/, ""));

  /**
   * Headlines belong to a list, not to a topic: a reader skims either the headlines or the sentences. "macOS" above "On a Mac, …"
   * and "Linux" above "On Linux, …" tell nobody anything, so a list where most sentences start with their subject has none.
   */
  function headlines(node: Node) {
    const list = elements(node).filter(child => child.name === "topic").map(child => opened.get(child) ?? child);
    const named = list.filter(child => child.attributes.name), without = list.find(child => !child.attributes.name);
    if (without && named.length > 0) fail(without, "Some topics of this list have a headline and this one has none: give one to all or to none.");
    const repeated = named.filter(child => { const start = stems(elements(child).filter(part => part.name === "say").map(spoken).join("")).slice(0, 4); return stems(child.attributes.name!).every(word => start.includes(word)); });
    if (repeated.length > 0 && repeated.length * 2 >= named.length) fail(repeated[0]!, `Most sentences of this list already start with their headline, such as "${repeated[0]!.attributes.name}": leave the headlines out.`);
  }

  function claim(id: string, node: Node) {
    const other = ids.get(id);
    if (other) fail(node, `The id "${id}" is already at ${relative(base, other.file)}:${other.line}.`);
    else ids.set(id, node);
  }

  /** Text as it is written, without the indentation of the XML around it. */
  function verbatim(node: Node): string {
    const lines = node.children.map(child => typeof child === "string" ? child : (fail(child, `<${node.name}> holds text only.`), "")).join("").replace(/^\s*\n|\s+$/g, "").split("\n");
    const indent = Math.min(...lines.filter(line => line.trim()).map(line => line.length - line.trimStart().length));
    return lines.map(line => line.slice(indent)).join("\n");
  }

  function block(node: Node): Block[] {
    switch (node.name) {
      case "topic": case "fact": return [{ kind: "topic", topic: topic(node) }];
      case "steps": allow(node); return [{ kind: "steps", topics: elements(node).map(child => topic(child, true)) }];
      case "code": {
        allow(node, "label", "src", "lang");
        const named = node.attributes.lang as Language | undefined;
        if (named && !languages.includes(named)) { fail(node, `lang is one of ${languages.join(", ")}.`); return []; }
        if (node.attributes.src) {
          const file = resolve(repository, node.attributes.src);
          if (!existsSync(file)) { fail(node, `${node.attributes.src} does not exist in the repository.`); return []; }
          files.push(file);
          return [code(readFileSync(file, "utf8").trim(), node.attributes.label ?? file.split("/").at(-1)!, named ?? languageOf(file))];
        }
        return [code(verbatim(node), node.attributes.label, named ?? languageOf(node.attributes.label ?? ""))];
      }
      case "map": {
        allow(node);
        const rows: Topic[][] = [], arrows: Arrow[] = [];
        for (const child of elements(node)) {
          if (child.name === "row") { allow(child); rows.push(elements(child).map(box => { if (!box.attributes.src) need(box, "name"); return topic(box); })); }
          else if (child.name === "arrow") {
            allow(child, "from", "to");
            const label = child.children.length > 0 ? plain(inline(child)) : "";
            if (label.length > limits.arrow) fail(child, `An arrow says at most ${limits.arrow} characters.`);
            arrows.push({ from: need(child, "from"), to: need(child, "to"), ...(label ? { label } : {}) });
            for (const end of [child.attributes.from, child.attributes.to])
              if (end && !rows.flat().some(box => box.id === end)) fail(child, `This map has no box "${end}". Arrows come after the rows.`);
          } else fail(child, "A map holds <row> and <arrow>.");
        }
        if (arrows.length === 0) fail(node, "Nothing joins these boxes: write them as a list.");
        if (rows.flat().length < 2) fail(node, "A map needs at least two boxes.");
        for (const row of rows) if (row.length === 0 || row.length > limits.row) fail(node, `A row holds one to ${limits.row} boxes.`);
        return [{ kind: "map", rows, arrows }];
      }
      case "mermaid": {
        allow(node, "alt");
        const source = verbatim(node), alt = need(node, "alt");
        try { return [{ kind: "diagram", svg: diagram(source, `d${++diagrams}`), source, alt }]; }
        catch (error) { fail(node, `Mermaid: ${(error as Error).message}`); return []; }
      }
      case "image": {
        allow(node, "src", "alt");
        const file = resolve(dirname(node.file), need(node, "src")), alt = need(node, "alt");
        if (!existsSync(file)) { fail(node, `${relative(base, file)} does not exist.`); return []; }
        const head = readFileSync(file).subarray(0, 24);
        if (head.toString("latin1", 1, 4) !== "PNG") { fail(node, "Images are PNG files."); return []; }
        const name = `images/${file.split("/").at(-1)}`;
        if ((images.get(name) ?? file) !== file) fail(node, `Two different images are named ${name}.`);
        images.set(name, file);
        return [{ kind: "image", src: name, alt, width: head.readUInt32BE(16), height: head.readUInt32BE(20) }];
      }
      case "api": {
        allow(node, "src", "types");
        const source = need(node, "src");
        files.push(resolve(repository, source), resolve(repository, pendingFile));
        try {
          const topics = apiTopics({ repository, source, ...(node.attributes.types ? { only: node.attributes.types.split(" ") } : {}) });
          for (const item of topics) claim(item.id, node);
          return topics.map(item => ({ kind: "topic", topic: item }));
        } catch (error) { fail(node, (error as Error).message); return []; }
      }
      case "table": {
        allow(node);
        const rows = elements(node).map(row => {
          if (row.name !== "row") fail(row, "A table holds <row>.");
          return elements(row).map(cell => { if (cell.name !== "cell") fail(cell, "A row holds <cell>."); return inline(cell); });
        });
        const [head, ...rest] = rows;
        if (!head || rest.length === 0) { fail(node, "A table needs a heading row and one more."); return []; }
        if (rest.some(row => row.length !== head.length)) fail(node, "Every row needs as many cells as the first.");
        return [{ kind: "table", head, rows: rest }];
      }
      default: fail(node, `<${node.name}> is not known here.`); return [];
    }
  }

  readTerms(resolve(dirname(entry), "terms.xml"));
  const first = parse(entry);
  const root = first ? topic(first) : undefined;
  for (const [id, node] of references) if (!ids.has(id)) fail(node, `No topic has the id "${id}".`);
  for (const [name, term] of terms) if (!term.used) fail(term.node, `No sentence uses "${name}".`);
  if (!root || (problems.length > 0 && !lenient)) throw new Error(problems.join("\n"));
  if (problems.length > 0) console.error(problems.join("\n"));
  return { root, files, images, terms: Object.fromEntries([...terms].map(([name, term]) => [name, term.meaning])) };
}
