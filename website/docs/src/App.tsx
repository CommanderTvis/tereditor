import { type ReactNode, createContext, memo, useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { type Arrow, type Block, type Inline, parts, plain, type Topic, zooms } from "../model.ts";
import { MapView } from "./Map.tsx";
import { Meaning } from "./Meaning.tsx";

/** The topics that show what is under their sentence. */
type Open = ReadonlySet<string>;

interface Actions { zoom(topic: Topic, open: boolean): void; reveal(id: string): void }
const Zoom = createContext<{ open: Open; actions: Actions } | undefined>(undefined);
const useZoom = () => useContext(Zoom)!;

const storage = "tereditor-docs";

type Topics = ReturnType<typeof index>;

/** The topics by id, each with the path that leads to it from the root. */
function index(root: Topic) {
  const all = new Map<string, { topic: Topic; path: Topic[] }>();
  const visit = (topic: Topic, path: Topic[]) => {
    all.set(topic.id, { topic, path });
    for (const part of parts(topic)) visit(part, [...path, topic]);
  };
  visit(root, []);
  return all;
}

/** The page as it is at a level: 0 is the root's sentence alone, and every topic opens one level more. */
const upTo = (open: Open, topics: Topics, level: number): Open => new Set([...open].filter(id => topics.get(id)!.path.length < level));

/** `agents` is the address of the plain text for agents. */
export function App({ root, terms, agents }: { root: Topic; terms: Record<string, string>; agents: string }) {
  const topics = useMemo(() => index(root), [root]);
  const [opened, setOpened] = useState<Open>(new Set<string>());
  /** The level under the slider while it is held. Letting go makes that the deepest one, so the right end moves there. */
  const [held, setHeld] = useState<number>();
  const deep = useMemo(() => Math.max(0, ...[...opened].map(id => topics.get(id)!.path.length + 1)), [opened, topics]);
  const open = useMemo(() => held === undefined ? opened : upTo(opened, topics, held), [opened, topics, held]);
  /** The topic zoomed last: its way from the root names the marks. */
  const [recent, setRecent] = useState(root.id);
  const page = useRef<HTMLElement>(null);
  const [target, setTarget] = useState<{ id: string }>();
  const latest = useRef(open);
  latest.current = open;

  const zoom = useCallback((topic: Topic, to: boolean) => {
    if (!zooms(topic) || latest.current.has(topic.id) === to) return;
    // Closing a topic also closes what was open inside.
    setOpened(now => { const inside = index(topic); return to ? new Set([...now, topic.id]) : new Set([...now].filter(id => !inside.has(id))); });
    setRecent(topic.id);
    history.replaceState(null, "", topic.id === root.id ? location.pathname : "#" + topic.id);
  }, [root]);

  const reveal = useCallback((id: string) => {
    const found = topics.get(id);
    if (!found) return;
    setOpened(now => new Set([...now, ...[...found.path, found.topic].filter(zooms).map(topic => topic.id)]));
    setRecent(id);
    if (location.hash !== "#" + id) history.pushState(null, "", "#" + id);
    setTarget({ id });
  }, [topics]);

  const actions = useMemo<Actions>(() => ({ zoom, reveal }), [zoom, reveal]);

  // The first render is the static page's: everything a reader had open comes back after it.
  useEffect(() => {
    const follow = () => { const id = decodeURIComponent(location.hash.slice(1)); if (id) reveal(id); };
    try {
      const saved = JSON.parse(sessionStorage.getItem(storage) ?? "[]") as string[];
      setOpened(new Set(saved.filter(id => { const found = topics.get(id); return found && zooms(found.topic); })));
    } catch { /* An unreadable state starts the page fresh. */ }
    if (performance.getEntriesByType("navigation").some(entry => (entry as PerformanceNavigationTiming).type !== "reload")) follow();
    addEventListener("popstate", follow);
    return () => removeEventListener("popstate", follow);
  }, [reveal, topics]);
  useEffect(() => { try { sessionStorage.setItem(storage, JSON.stringify([...opened])); } catch { /* Private windows may refuse. */ } }, [opened]);

  useEffect(() => {
    if (!target) return;
    const line = document.getElementById(target.id);
    line?.scrollIntoView({ block: "center" });
    line?.classList.add("found");
    const timer = setTimeout(() => line?.classList.remove("found"), 1600);
    return () => clearTimeout(timer);
  }, [target]);

  useGestures(page, topics, latest, zoom);

  const context = useMemo(() => ({ open, actions }), [open, actions]);
  return (
    <Zoom.Provider value={context}>
      <header>
        <h1><a href="../">tereditor</a></h1>
        <p className="subtitle">Zoom in or click on anything to learn more.</p>
        <p className="subtitle ask">Any question, or want to search? Ask your agent and give it this URL: <a href={agents}>{agents}</a></p>
      </header>
      <div className="tools">{deep > 0 && <>
        <Slider names={names(topics, opened, recent, deep)} at={held ?? deep} hold={setHeld} release={level => { setHeld(undefined); setOpened(now => upTo(now, topics, level)); }} />
        {held === undefined && <Place page={page} topics={topics} open={open} />}
      </>}</div>
      <main ref={page} id="main-content" tabIndex={-1}><TopicView topic={root} root /></main>
      <Meaning page={page} terms={terms} />
    </Zoom.Provider>
  );
}

const TopicView = memo(function TopicView({ topic, root }: { topic: Topic; root?: boolean }) {
  const { open: all, actions } = useZoom();
  const more = zooms(topic), open = more && all.has(topic.id);
  return (
    <div className="topic" data-topic={topic.id}>
      <p id={topic.id} data-line className={more ? "zooms" : undefined}
        onClick={more ? event => {
          if ((event.target as Element).closest("a, button") || String(getSelection())) return;
          // A finger cannot hover: its tap on a term shows the meaning.
          if ((event.nativeEvent as PointerEvent).pointerType === "touch" && (event.target as Element).closest(".term")) return;
          actions.zoom(topic, !open);
        } : undefined}>
        {topic.name && <b className="name">{topic.name}</b>}
        <span className="say"><Words inline={topic.say} /></span>
        {more && <span className="end">{"\xa0"}<button type="button" aria-expanded={open} aria-label={(open ? "Less about: " : "More about: ") + (topic.name ?? plain(topic.say))}
          onClick={() => actions.zoom(topic, !open)}
          onKeyDown={event => {
            if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
            event.preventDefault();
            actions.zoom(topic, event.key === "ArrowRight");
          }}>{open ? "−" : "+"}</button></span>}
      </p>
      <Unfold open={open}>
        {root || <button type="button" className="rail" tabIndex={-1} aria-hidden="true" title="Zoom out" onClick={() => actions.zoom(topic, false)} />}
        <Body blocks={topic.body} />
      </Unfold>
    </div>
  );
});

/** Shows its content only while open and lets the height grow and shrink, so the page seems to move closer and away. */
function Unfold({ open, children }: { open: boolean; children: ReactNode }) {
  const [shown, setShown] = useState(open);
  const box = useRef<HTMLDivElement>(null);
  const was = useRef(open);
  if (open && !shown) setShown(true);
  useLayoutEffect(() => {
    const element = box.current;
    if (!element || was.current === open) return;
    was.current = open;
    if (matchMedia("(prefers-reduced-motion: reduce)").matches) { if (!open) setShown(false); return; }
    const height = element.scrollHeight + "px";
    const frames = [{ height: "0px", marginBottom: "0px", opacity: 0, transform: "scale(.97)" }, { height, marginBottom: getComputedStyle(element).marginBottom, opacity: 1, transform: "none" }];
    const motion = element.animate(open ? frames : frames.toReversed(), {
      duration: 220, easing: "cubic-bezier(.2,.7,.3,1)",
      // Stays closed until React removes it: otherwise the content is back at full height for one frame.
      fill: open ? "none" : "forwards",
    });
    if (!open) motion.onfinish = () => setShown(false);
    return () => { motion.onfinish = null; motion.cancel(); };
  }, [open, shown]);
  return shown ? <div ref={box} className="inside">{children}</div> : null;
}

function Body({ blocks }: { blocks: Block[] }) {
  const draw = (block: Block, at: number) => {
    switch (block.kind) {
      case "topic": return <TopicView key={block.topic.id} topic={block.topic} />;
      case "steps": return <ol key={at}>{block.topics.map(topic => <li key={topic.id}><TopicView topic={topic} /></li>)}</ol>;
      case "code": return <Code key={at} text={block.text} label={block.label} html={block.html} />;
      case "image": return <Figure key={at} alt={block.alt}><img src={block.src} alt={block.alt} width={block.width} height={block.height} loading="lazy"
        style={{ "--shown": `${Math.round(Math.min(block.width, 400, 240 * block.width / block.height))}px` } as React.CSSProperties} /></Figure>;
      case "map": return <Boxes key={at} rows={block.rows} arrows={block.arrows} />;
      case "diagram": return <Figure key={at} alt={block.alt}><Drawing svg={block.svg} alt={block.alt} /></Figure>;
      case "table": return <div key={at} className="table"><table>
        <thead><tr>{block.head.map((cell, column) => <th key={column} scope="col"><Words inline={cell} /></th>)}</tr></thead>
        <tbody>{block.rows.map((row, line) => <tr key={line}>{row.map((cell, column) => <td key={column}><Words inline={cell} /></td>)}</tr>)}</tbody>
      </table></div>;
    }
  };
  return blocks.map((block, at) => <div key={block.kind === "topic" ? block.topic.id : at} className="part" data-kind={block.kind}>{draw(block, at)}</div>);
}

/** A small picture. A click opens it as large as the window allows, another click or Escape closes it. */
function Figure({ alt, children }: { alt: string; children: ReactNode }) {
  const [large, setLarge] = useState(false);
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => { if (large) dialog.current?.showModal(); }, [large]);
  return <>
    <button type="button" className="figure" aria-label={"Enlarge: " + alt} onClick={() => setLarge(true)}>{children}</button>
    {large && <dialog ref={dialog} className="large" aria-label={alt} onClick={() => dialog.current?.close()} onClose={() => setLarge(false)} onWheel={event => event.stopPropagation()}>
      <button type="button" aria-label="Close">×</button>
      {children}
    </dialog>}
  </>;
}

const Drawing = ({ svg, alt }: { svg: string; alt: string }) => <span className="drawing" role="img" aria-label={alt} dangerouslySetInnerHTML={{ __html: svg }} />;

function Boxes({ rows, arrows }: { rows: Topic[][]; arrows: Arrow[] }) {
  const { open } = useZoom();
  return <MapView rows={rows} arrows={arrows} wide={topic => open.has(topic.id)}>
    {topic => <TopicView topic={topic} />}
  </MapView>;
}

function Code({ text, label, html }: { text: string; label?: string | undefined; html?: string | undefined }) {
  const [copied, setCopied] = useState(false);
  return <div className="code">
    <div className="copy-bar"><span>{label}</span><button type="button" onClick={() => {
      void navigator.clipboard.writeText(text).then(() => { setCopied(true); setTimeout(() => setCopied(false), 1500); });
    }}>{copied ? "Copied" : "Copy"}</button></div>
    <pre tabIndex={0}>{html ? <code dangerouslySetInnerHTML={{ __html: html }} /> : <code>{text}</code>}</pre>
  </div>;
}

function Words({ inline }: { inline: Inline[] }): ReactNode {
  const { actions } = useZoom();
  return inline.map((part, at) => typeof part === "string" ? part
    : "code" in part ? <code key={at} className={part.code.length < 20 ? "short" : undefined}>{part.code}</code>
    : "key" in part ? <Key key={at} shortcut={part} />
    : "strong" in part ? <strong key={at}><Words inline={part.strong} /></strong>
    : "term" in part ? <span key={at} className="term" data-term={part.term} tabIndex={0}>{part.text[0]}</span>
    : "see" in part ? <a key={at} href={"#" + part.see} onClick={event => { event.preventDefault(); actions.reveal(part.see); }}><Words inline={part.text} /></a>
    : <a key={at} href={part.href}><Words inline={part.text} /></a>);
}

/** A shortcut on the reader's own system, or both forms on a phone, which says nothing about the reader's computer. The page's head says which that is before anything is drawn, so nothing changes later. */
function Key({ shortcut: { key, mac } }: { shortcut: { key: string; mac?: string } }) {
  return mac ? <kbd title={`macOS: ${mac}. Windows and Linux: ${key}`}><span className="mac">{mac}</span><span className="other">{key}</span></kbd> : <kbd>{key}</kbd>;
}

/** The open topics with a headline that the top of the window is in, each a way back to its sentence. */
function Place({ page, topics, open }: { page: React.RefObject<HTMLElement | null>; topics: Topics; open: Open }) {
  const [way, setWay] = useState<Topic[]>([]);
  useEffect(() => {
    let frame = 0;
    const look = () => {
      frame = 0;
      const area = page.current!.getBoundingClientRect(), line = 112;
      const id = area.top < 52 ? document.elementFromPoint(area.left + Math.min(area.width / 3, 200), line)?.closest<HTMLElement>("[data-topic]")?.dataset.topic : undefined;
      const found = id ? topics.get(id) : undefined;
      const now = found ? [...found.path, found.topic].filter(topic => topic.name && open.has(topic.id)) : [];
      setWay(last => last.length === now.length && last.every((topic, at) => topic === now[at]) ? last : now);
    };
    const later = () => { frame ||= requestAnimationFrame(look); };
    later();
    addEventListener("scroll", later, { passive: true });
    addEventListener("resize", later);
    return () => { cancelAnimationFrame(frame); removeEventListener("scroll", later); removeEventListener("resize", later); };
  }, [page, topics, open]);
  return way.length > 0 ? <nav className="place" aria-label="Where you are">{way.map(topic => <button key={topic.id} type="button" onClick={() =>
    // At once: pictures that load on the way would move the end of a smooth scroll.
    document.getElementById(topic.id)?.scrollIntoView({ block: "start" })}>{topic.name}</button>)}</nav> : null;
}

/** What each level shows last: the sentence on the way to the topic zoomed most recently, or another one that is open there. */
function names(topics: Topics, opened: Open, recent: string, deep: number): string[] {
  const found = topics.get(recent);
  const way = found ? [...found.path, found.topic].map(topic => topic.id) : [];
  const open = [...way, ...opened].filter(id => opened.has(id)).map(id => topics.get(id)!);
  return ["One sentence", ...Array.from({ length: deep }, (_, level) => { const topic = open.find(({ path }) => path.length === level)?.topic; return topic?.name ?? plain(topic?.say ?? []); })];
}

function Slider({ names, at, hold, release }: { names: string[]; at: number; hold(level: number): void; release(level: number): void }) {
  const input = useRef<HTMLInputElement>(null);
  const done = useRef(release);
  done.current = release;
  const [moving, setMoving] = useState(false);
  const deep = names.length - 1;
  // React's onChange follows every move; the browser's own change event comes once, when the slider is let go.
  useEffect(() => {
    const element = input.current!, commit = () => { setMoving(false); done.current(Number(element.value)); };
    element.addEventListener("change", commit);
    return () => element.removeEventListener("change", commit);
  }, []);
  return <>
    <div className="slider" style={{ "--at": at, "--deep": deep } as React.CSSProperties}>
      {names.map((name, level) => <i key={level} style={{ "--level": level } as React.CSSProperties} data-passed={level <= at || undefined} title={name} />)}
      <input ref={input} type="range" aria-label="Level of detail" min={0} max={deep} step={1} value={at} aria-valuetext={names[at]}
        onChange={event => { setMoving(true); hold(Number(event.target.value)); }} />
    </div>
    {moving && <span className="level">{names[at]}</span>}
  </>;
}

/**
 * Turning the wheel over a sentence zooms it, pinching zooms the topic under the pointer or between the fingers. A gesture is
 * either a zoom or a scroll from its start to its end, so scrolling never opens what happens to pass under the pointer.
 */
function useGestures(page: React.RefObject<HTMLElement | null>, topics: Map<string, { topic: Topic; path: Topic[] }>, open: React.RefObject<Open>, zoom: (topic: Topic, open: boolean) => void) {
  useEffect(() => {
    const element = page.current!;
    let kind: "zoom" | "scroll" | undefined, topic: Topic | undefined, turned = 0, last = 0;
    const pause = 180, first = 24, next = 420, pinchStep = 24;

    // The innermost topic at a point that can still move that way; zooming out goes on with the topics around it.
    const at = (from: Element, by: number, inside: boolean): Topic | undefined => {
      const id = from.closest<HTMLElement>("[data-topic]")?.dataset.topic;
      const found = id ? topics.get(id) : undefined;
      if (!found) return;
      const chain = by < 0 || inside ? [found.topic, ...found.path.toReversed()] : [found.topic];
      return chain.find(item => zooms(item) && open.current.has(item.id) === by < 0);
    };
    const wheel = (event: WheelEvent) => {
      const pinch = event.ctrlKey || event.metaKey;
      const by = pinch ? -event.deltaY : event.deltaY;
      if (Math.abs(event.deltaX) > Math.abs(event.deltaY) || event.deltaY === 0) return;
      if (event.timeStamp - last > pause) { kind = undefined; turned = 0; }
      last = event.timeStamp;
      const target = event.target as Element;
      if (!kind) {
        const line = target.closest("[data-line]");
        // Turning back over the page's text scrolls up first and zooms out once the page is at its top.
        const free = pinch || (line !== null && (by > 0 || scrollY <= 0));
        topic = free ? at(target, by, pinch) : undefined;
        kind = pinch || topic ? "zoom" : "scroll";
        turned = 0;
      }
      if (kind === "scroll") return;
      event.preventDefault();
      const before = turned;
      turned += by;
      const count = (distance: number) => { const far = Math.abs(distance), one = pinch ? pinchStep : first, more = pinch ? pinchStep * 2 : next; return far < one ? 0 : 1 + Math.floor((far - one) / more); };
      if (count(turned) > count(before)) {
        const now = at(target, by, pinch) ?? topic;
        if (now) zoom(now, by > 0);
      }
    };
    let apart = 0, between: Element | undefined;
    const distance = (event: TouchEvent) => Math.hypot(event.touches[0]!.clientX - event.touches[1]!.clientX, event.touches[0]!.clientY - event.touches[1]!.clientY);
    const start = (event: TouchEvent) => {
      if (event.touches.length !== 2) return;
      event.preventDefault();
      apart = distance(event);
      between = document.elementFromPoint((event.touches[0]!.clientX + event.touches[1]!.clientX) / 2, (event.touches[0]!.clientY + event.touches[1]!.clientY) / 2) ?? undefined;
    };
    const move = (event: TouchEvent) => {
      if (event.touches.length !== 2 || !between) return;
      event.preventDefault();
      const ratio = distance(event) / apart;
      if (ratio > 0.75 && ratio < 1.35) return;
      const by = ratio > 1 ? 1 : -1, now = at(between, by, true);
      if (now) zoom(now, by > 0);
      apart = distance(event);
    };
    const end = () => { between = undefined; };
    element.addEventListener("wheel", wheel, { passive: false });
    element.addEventListener("touchstart", start, { passive: false });
    element.addEventListener("touchmove", move, { passive: false });
    element.addEventListener("touchend", end);
    return () => {
      element.removeEventListener("wheel", wheel);
      element.removeEventListener("touchstart", start);
      element.removeEventListener("touchmove", move);
      element.removeEventListener("touchend", end);
    };
  }, [page, topics, open, zoom]);
}

/** Every sentence at its most detailed, for readers without JavaScript and for search engines. */
export function Everything({ topic }: { topic: Topic }) {
  const words = (inline: Inline[]): ReactNode => inline.map((part, at) => typeof part === "string" ? part
    : "code" in part ? <code key={at} className={part.code.length < 20 ? "short" : undefined}>{part.code}</code>
    : "key" in part ? <kbd key={at}>{part.mac ? `${part.mac} / ${part.key}` : part.key}</kbd>
    : "strong" in part ? <strong key={at}>{words(part.strong)}</strong>
    : "term" in part ? part.text[0]
    : <a key={at} href={"see" in part ? "#all-" + part.see : part.href}>{words(part.text)}</a>);
  return <li id={"all-" + topic.id}>{topic.name && <><b>{topic.name}</b><br /></>}{words(topic.say)}
    {topic.body.length > 0 && <ul>{topic.body.map((block, at) => block.kind === "topic" ? <Everything key={at} topic={block.topic} />
      : block.kind === "map" ? <li key={at}><ul>{block.rows.flat().map(box => <Everything key={box.id} topic={box} />)}</ul></li>
      : block.kind === "steps" ? <li key={at}><ol>{block.topics.map(step => <Everything key={step.id} topic={step} />)}</ol></li>
      : block.kind === "code" ? <li key={at}><pre><code>{block.text}</code></pre></li>
      : block.kind === "image" ? <li key={at}><img src={block.src} alt={block.alt} width={block.width} height={block.height} loading="lazy" /></li>
      : block.kind === "diagram" ? <li key={at}>{block.alt}</li>
      : <li key={at}><table><tbody>{[block.head, ...block.rows].map((row, line) => <tr key={line}>{row.map((cell, column) => <td key={column}>{words(cell)}</td>)}</tr>)}</tbody></table></li>)}</ul>}
  </li>;
}
