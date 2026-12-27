/** What the page needs of the documentation: the XML after reading, checked and with every file joined into one tree. */
export type Inline =
  | string
  | { code: string }
  | { key: string }
  | { strong: Inline[] }
  | { see: string; text: Inline[] }
  /** A word of terms.xml, by its name there. */
  | { term: string; text: [string] }
  | { href: string; text: Inline[] };

export type Block =
  | { kind: "topic"; topic: Topic }
  | { kind: "steps"; topics: Topic[] }
  | { kind: "code"; text: string; label?: string; /** The text with colors. */ html?: string }
  | { kind: "image"; src: string; alt: string; width: number; height: number }
  /** Boxes in rows, each a topic that zooms where it stands, and the arrows between them. */
  | { kind: "map"; rows: Topic[][]; arrows: Arrow[] }
  | { kind: "diagram"; svg: string; source: string; alt: string }
  | { kind: "table"; head: Inline[][]; rows: Inline[][][] };

export interface Arrow { from: string; to: string; label?: string }

export interface Topic {
  id: string;
  /** A headline of a few words above the sentence. */
  name?: string;
  /** One short sentence. It stays where it is. */
  say: Inline[];
  /** What the reader finds under the sentence after zooming in. */
  body: Block[];
}

export const plain = (inline: Inline[]): string =>
  inline.map(part => typeof part === "string" ? part
    : "code" in part ? part.code
    : "key" in part ? part.key
    : "strong" in part ? plain(part.strong)
    : plain(part.text)).join("");

/** The topics directly inside a topic. */
export const parts = (topic: Topic): Topic[] =>
  topic.body.flatMap(block => block.kind === "topic" ? [block.topic] : block.kind === "steps" ? block.topics : block.kind === "map" ? block.rows.flat() : []);

/** Whether there is anything to zoom into. */
export const zooms = (topic: Topic): boolean => topic.body.length > 0;
