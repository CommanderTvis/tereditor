// Writes a topic and everything inside it as Markdown at its most detailed: what an agent reads instead of the page.
import { type Block, type Inline, type Topic } from "./model.ts";

const words = (inline: Inline[]): string => inline.map(part => typeof part === "string" ? part
  : "code" in part ? "`" + part.code + "`"
  : "key" in part ? part.mac ? `${part.mac} (${part.key} on Windows and Linux)` : part.key
  : "strong" in part ? words(part.strong)
  : "href" in part ? `[${words(part.text)}](${part.href})`
  : words(part.text)).join("");

const indent = (text: string, by: string) => text.split("\n").map(line => line && by + line).join("\n");

function block(item: Block, level: number): string {
  switch (item.kind) {
    case "topic": return topicText(item.topic, level);
    case "steps": return item.topics.map((step, at) => `${at + 1}. ` + indent(inside(step), "   ").trimStart()).join("\n");
    case "code": return (item.label ? item.label + ":\n\n" : "") + "```\n" + item.text + "\n```";
    case "map": return [...item.rows.flat().map(box => topicText(box, level)), ...item.arrows.map(arrow => {
      const name = (id: string) => words(item.rows.flat().find(box => box.id === id)!.say).replace(/\.$/, "");
      return `- ${name(arrow.from)} → ${name(arrow.to)}` + (arrow.label ? ": " + arrow.label : "");
    })].join("\n\n");
    case "image": return "";
    case "diagram": return "```mermaid\n" + item.source + "\n```";
    case "table": return [item.head, item.head.map((): Inline[] => ["---"]), ...item.rows].map(row => "| " + row.map(cell => words(cell).replaceAll("|", "\\|")).join(" | ") + " |").join("\n");
  }
}

/** A topic's sentence after its headline. */
const line = (topic: Topic) => (topic.name ? topic.name + ": " : "") + words(topic.say);

const inside = (topic: Topic): string => [line(topic), ...topic.body.map(item => item.kind === "topic" ? "- " + indent(inside(item.topic), "  ").trimStart() : block(item, 9))].filter(Boolean).join("\n\n");

export function topicText(topic: Topic, level = 1): string {
  if (topic.body.length === 0) return "- " + words(topic.say);
  // A sentence is no heading: without a headline a topic is an item of the list it stands in.
  if (level > 5 || (!topic.name && level > 1)) return "- " + indent(inside(topic), "  ").trimStart();
  return ["#".repeat(level) + " " + (topic.name ?? words(topic.say)), topic.name ? words(topic.say) : "", ...topic.body.map(item => block(item, level + 1))].filter(Boolean).join("\n\n");
}

/** An agent's fetch cuts long files, so a longer text is split. */
const longest = 40_000;

/**
 * The files for agents, by name. A topic that is too long becomes an index: its own facts, and each topic under it with the
 * address of its file and the sentences it answers. So one address leads to everything in short steps.
 */
export function agentFiles(root: Topic, base: string): Map<string, string> {
  const files = new Map<string, string>();
  const address = (topic: Topic) => base + topic.id + ".md";
  const add = (topic: Topic): void => {
    const whole = topicText(topic);
    if (whole.length <= longest) { files.set(topic.id + ".md", whole); return; }
    files.set(topic.id + ".md", ["# " + (topic.name ?? words(topic.say)), topic.name ? words(topic.say) : "", "This is an index. Open the file of the subject you need.", ...topic.body.map(item => {
      if (item.kind !== "topic" || item.topic.body.length === 0) return block(item, 2);
      add(item.topic);
      const inner = item.topic.body.flatMap(part => part.kind === "topic" && part.topic.body.length > 0 ? [part.topic] : []);
      return [`- ${line(item.topic)} ${address(item.topic)}`, ...inner.map(part => "  - " + line(part) + (files.has(part.id + ".md") ? " " + address(part) : ""))].join("\n");
    })].filter(Boolean).join("\n\n"));
  };
  add(root);
  return files;
}
