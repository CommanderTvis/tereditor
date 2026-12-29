# Zoomable documentation

The page at https://commandertvis.github.io/tereditor/docs/ starts as one sentence. Clicking a sentence, pinching over it, or turning the wheel over it with Ctrl or ⌘, shows its details under it, as a tree. Scrolling alone never changes what is open. The slider at the top leads back, and beside it the page names the chapter that the reader is in.

- `bun install`, then `bun run dev`: http://localhost:4400/, rebuilt at every change.
- `bun run check`: types, gestures and content. `bun run build`: the static site in `artifacts/docs-site`.
- `content/`: the documentation. `images/`: PNG screenshots. `read.ts`: the format. `src/`: the page.

## The format

One XML file holds one `<topic>`. A topic is a short sentence and what a reader finds under it after zooming in:

```xml
<topic id="memory-guard">
  <say>A memory guard can stop runaway programs.</say>
  <fact>Turn it on in Settings › Processes. It warns at 80% of the limit, and above it asks the biggest program to stop.</fact>
  <fact>It never ends your shell.</fact>
  <topic id="memory-guard-limit">…</topic>
</topic>
```

- `<say>` is one sentence of at most 150 characters. It stays on the page when the topic opens, so nothing under it repeats it: every level adds. It is a complete statement that tells the reader something even if they never open it, never only a heading: not "Find where things live." but "The app is in `src/`, one project for each part, and the checks are in `tests/`."
- Under it, in the order they appear: `<topic>`, `<fact>` (a sentence or a short paragraph with nothing under it, at most 560 characters), `<steps>` (numbered topics and facts), `<image src alt>`, `<mermaid alt>` (a diagram, drawn at build time), `<code label lang>` (`lang` is needed only when the label is not a file name), `<table>` with `<row>` and `<cell>` (the first row is the heading).
- `<topic src="use/install.xml"/>` takes a topic from another file. `<code src="samples/…"/>` shows a file of the repository. `<api src="src/….cs" types="A B"/>` makes topics from C# declarations and their doc comments.
- `<map>` is a diagram whose boxes zoom where they stand: each `<row>` holds one to four topics or facts, then `<arrow from="id" to="id">label</arrow>` joins them. Without an arrow it is a list, and the build says so. A box can hold a map of its own. Use it when a statement is best explained by how its parts relate; use `<mermaid>` for a picture with nothing to zoom into. `content/architecture.xml` is an example.
- One `<fact>` holds one thought. Sentences that belong together go in one fact: three facts of six words each are harder to read than one paragraph of three sentences.
- In a sentence: `<c>` code, `<key>` a key, `<b>`, `<a href>` a web link, `<see ref="id">` a link to another topic. `<key mac="⌘J">Ctrl+J</key>` is a shortcut that differs on macOS: a reader sees the one of their own system, and both on a phone, without JavaScript and in the Markdown. Never write "or Ctrl+J on Windows and Linux" beside it.
- `content/terms.xml` explains words a programmer may not know. The page underlines each one with dots, once in a sentence, and shows its meaning under the pointer, with the focus or on a tap. Write the word as usual; the build finds it.
- `name="…"` is a headline of at most 26 characters above the sentence. Most topics have none, because a good sentence starts with its subject: "On a Mac with Apple silicon, install…" needs no "macOS" above it. Cover the headlines of a list with your hand: if the first words of the sentences still tell the topics apart, leave the headlines out. Give them to a long list that readers skim for a place to go, such as the chapters and the sections of a big chapter.
- Headlines belong to a list, not to a topic: either all topics of a list that open have one, or none has. The build refuses a mix, and a list where at least half of the headlines repeat the start of their sentences. Steps never have one. Every box of a map needs one, a fact too.
- The bar at the top names the open topics with a headline that the reader is in, so a chapter needs one.
- A topic has at most 14 parts. A sentence with nothing under it is a `<fact>`, not a topic.

The build refuses anything else and names the file and line. `tereditor.md` beside the page is the same documentation as plain Markdown for agents; the page shows its address. A topic without a headline is an item of a list there, not a heading. A topic longer than 40,000 characters becomes an index that links one `{id}.md` for each topic under it.

A sentence speaks about tereditor, never about the page: no "zoom in", "the table below" or "see the picture".

A diagram is the exception. Steps are `<steps>`, choices and "if this, then that" are a list whose sentences name the condition, and parts are a list. Use `<map>` only where the connections themselves are what the reader has to understand, such as how tereditor is built. In the part for users a screenshot nearly always says more.
