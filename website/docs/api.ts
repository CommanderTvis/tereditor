// Turns the plugin API's C# declarations and their doc comments into topics, so the reference always says what the code says.
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { SaxesParser } from "saxes";
import { type Block, type Inline, plain, type Topic } from "./model.ts";
import { code } from "./highlight.ts";

interface Doc { summary: Inline[]; remarks: Inline[]; returns: Inline[]; params: [string, Inline[]][]; throws: [string, Inline[]][]; example: string }
interface Member { name: string; declaration: string; doc: Doc }
interface Type extends Member { members: Member[] }

/** The name a reader looks for in a cref: `Tereditor.X.IFoo.Bar(System.String)` is `Bar`. */
const short = (cref: string) => cref.replace(/^[A-Z]:/, "").replace(/\(.*$/, "").replace(/\{.*$/, "").split(".").at(-1)!;

function parseDoc(lines: string[]): Doc {
  const doc: Doc = { summary: [], remarks: [], returns: [], params: [], throws: [], example: "" };
  const parser = new SaxesParser({ fragment: true });
  let into: Inline[] | undefined, code: string | undefined, raw = "";
  parser.on("opentag", tag => {
    const at = tag.attributes as Record<string, string>;
    switch (tag.name) {
      case "summary": into = doc.summary; break;
      case "remarks": into = doc.remarks; break;
      case "returns": into = doc.returns; break;
      case "param": case "typeparam": doc.params.push([at.name ?? "", into = []]); break;
      case "exception": doc.throws.push([short(at.cref ?? ""), into = []]); break;
      case "example": into = undefined; break;
      case "code": raw = ""; into = undefined; break;
      case "c": code = ""; break;
      case "see": case "seealso": into?.push({ code: at.langword ?? short(at.cref ?? at.href ?? "") }); break;
      case "paramref": case "typeparamref": into?.push({ code: at.name ?? "" }); break;
    }
  });
  parser.on("text", text => { if (code !== undefined) code += text; else { raw += text; into?.push(text.replace(/\s+/g, " ")); } });
  parser.on("closetag", tag => {
    if (tag.name === "c") { into?.push({ code: code!.trim() }); code = undefined; }
    if (tag.name === "code") doc.example = raw.replace(/^\n+|\s+$/g, "");
  });
  try { parser.write(lines.join("\n")).close(); } catch { /* The compiler checks doc comments; what could be read is shown. */ }
  return doc;
}

/** Drops the numbers other comments cite, such as "(H14)", and the space around the text. */
function tidy(inline: Inline[]): Inline[] {
  const clean = inline.map(part => typeof part === "string" ? part.replace(/ ?\((?:H|U)\d+(?:, (?:H|U)\d+)*\)/g, "") : part);
  if (typeof clean[0] === "string") clean[0] = clean[0].trimStart();
  const last = clean.length - 1;
  if (typeof clean[last] === "string") clean[last] = (clean[last] as string).trimEnd();
  return clean.filter(part => part !== "");
}

/** Public types with their documented public members, read line by line: the repository's formatter keeps one shape. */
export function readTypes(source: string): Type[] {
  const types: Type[] = [];
  let doc: string[] = [], declaration = "", current: Type | undefined, isInterface = false, isEnum = false;
  for (const line of source.split("\n")) {
    const text = line.trim(), indent = line.length - line.trimStart().length;
    if (declaration === "") {
      if (text.startsWith("///")) { doc.push(text.slice(3).replace(/^ /, "")); continue; }
      if (doc.length === 0 && !(/^public /.test(text) && (indent === 0 || (indent === 4 && current)))) continue;
      if (/^\[.*\]$/.test(text) || text.startsWith("#") || text.startsWith("//")) continue;
      if (text === "") { doc = []; continue; }
    }
    declaration += (declaration ? "\n" : "") + line;
    const flat = declaration.replace(/\[(?:property: )?[A-Z]\w*(?:\([^\]]*\))?(?:, [A-Z]\w*(?:\([^\]]*\))?)*\] ?/g, "");
    let depth = 0, end = -1;
    for (let at = 0; at < flat.length; at++) {
      const letter = flat[at]!;
      if ("(<".includes(letter) && flat[at - 1] !== "=") depth++;
      else if (letter === ")" || (letter === ">" && flat[at - 1] !== "=")) depth--;
      else if (depth <= 0 && (letter === ";" || letter === "{" || (letter === "=" && (flat[at + 1] === ">" || flat[at + 1] === " ")) || (isEnum && letter === ","))) { end = at; break; }
    }
    const typeStart = /^(?:public )(?:(?:sealed|static|abstract|partial|readonly) )*(class|interface|record|enum|struct)(?: struct)? (\w+)/.exec(flat.trim());
    // A type's own body, and an enum's last value, start on the next line.
    if (end < 0) { if (typeStart && indent === 0 && /[\w>)]$/.test(text) && depth <= 0) end = flat.length; else if (isEnum && depth <= 0 && /^\w+$/.test(text)) end = flat.length; else continue; }
    const accessors = flat[end] === "{" ? /^\{[^}]*\}/.exec(flat.slice(end))?.[0] ?? "" : "";
    const lines = (flat.slice(0, end).trimEnd() + (accessors.includes("get") ? " " + accessors : "")).split("\n");
    const shown = lines.map((item, at) => at === 0 ? item.trim() : item.slice(Math.min(indent, 4))).join("\n");
    const member = { declaration: shown, doc: parseDoc(doc) };
    doc = []; declaration = "";
    if (typeStart && indent === 0) {
      isInterface = typeStart[1] === "interface"; isEnum = typeStart[1] === "enum";
      current = { ...member, name: typeStart[2]!, members: [] };
      types.push(current);
    } else if (current && indent === 4 && (isInterface || isEnum || /^(public|protected)\b/.test(shown))) {
      const name = /(\w+)(?:<[^(]*>)?\s*\(/.exec(shown)?.[1] ?? /(\w+)\s*(?:\{|$)/.exec(shown)?.[1];
      if (name) current.members.push({ ...member, name });
    }
  }
  return types;
}

const kebab = (name: string) => name.replace(/([a-z0-9])([A-Z])/g, "$1-$2").replace(/[^A-Za-z0-9]+/g, "-").toLowerCase();

export interface ApiOptions { repository: string; source: string; only?: string[] }

/** The members external plugins cannot call yet, as the isolated runtime itself lists them. */
export const pendingFile = "src/Tereditor.Plugins.Api/isolation-pending.txt";

export function apiTopics({ repository, source, only }: ApiOptions): Topic[] {
  const pending = new Set(readFileSync(join(repository, pendingFile), "utf8").split("\n").filter(line => /^[A-Z]:/.test(line))
    .map(line => line.slice(2).replace(/\(.*$/, "").split(".").slice(-2).join(".")));
  const types = readTypes(readFileSync(join(repository, source), "utf8"));
  const missing = only?.filter(name => !types.some(type => type.name === name)) ?? [];
  if (missing.length > 0) throw new Error(`${source} has no documented public type ${missing.join(", ")}.`);
  const fact = (id: string, inline: Inline[]): Block => ({ kind: "topic", topic: { id, say: inline, body: [] } });

  function describe(member: Member, id: string, more: Block[]): Topic {
    const summary = tidy(member.doc.summary);
    // The first sentence names the member; the rest waits one zoom deeper.
    const first: Inline[] = [];
    for (const part of summary) {
      const stop = typeof part === "string" ? /[.:;](?= |$)/.exec(part) : null;
      if (stop) { first.push((part as string).slice(0, stop.index) + "."); break; }
      first.push(part);
    }
    const whole = plain(first) === plain(summary);
    const body: Block[] = [code(member.declaration, "C#", "csharp")];
    if (!whole) body.push(fact(id + ":summary", summary));
    const remarks = tidy(member.doc.remarks);
    if (remarks.length > 0) body.push(fact(id + ":remarks", remarks));
    const named = [...member.doc.params.map(([name, text]): [string, Inline[]] => [name, tidy(text)]),
      ...(member.doc.returns.length > 0 ? [["Returns", tidy(member.doc.returns)] as [string, Inline[]]] : []),
      ...member.doc.throws.map(([name, text]): [string, Inline[]] => ["Throws " + name, tidy(text)])];
    if (named.length > 0) body.push({ kind: "table", head: [["Name"], ["Meaning"]], rows: named.map(([name, text]) => [[/^(Returns|Throws)/.test(name) ? name : { code: name }], text.length > 0 ? text : ["-"]]) });
    if (member.doc.example) body.push(code(member.doc.example, "Example", "csharp"));
    return { id, say: [{ code: member.name }, ...(plain(first).length > 0 ? [": ", ...lower(first)] : [])], body: [...body, ...more] };
  }

  return types.filter(type => !only || only.includes(type.name)).map(type => {
    const id = "api-" + kebab(type.name), used = new Set<string>();
    const topics = type.members.map(member => {
      let own = id + "-" + kebab(member.name);
      for (let number = 2; used.has(own); number++) own = id + "-" + kebab(member.name) + "-" + number;
      used.add(own);
      return { topic: describe(member, own, []), waits: pending.has(type.name + "." + member.name) };
    });
    const ready = topics.filter(item => !item.waits).map((item): Block => ({ kind: "topic", topic: item.topic }));
    const waits = topics.filter(item => item.waits).map((item): Block => ({ kind: "topic", topic: item.topic }));
    if (waits.length > 0) ready.push({ kind: "topic", topic: { id: id + "-pending", say: ["Not available to your own plugins yet. ", `Calling one of these ${waits.length} members throws `, { code: "NotSupportedException" }, "."], body: waits } });
    return describe(type, id, ready);
  });
}

/** After "Name: " a sentence goes on in lowercase, unless it starts with a name or an abbreviation. */
function lower(inline: Inline[]): Inline[] {
  const [head, ...rest] = inline;
  return typeof head === "string" && /^[A-Z][a-z]* /.test(head) ? [head[0]!.toLowerCase() + head.slice(1), ...rest] : inline;
}
