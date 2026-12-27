import { type CSSProperties, type ReactNode, useId, useLayoutEffect, useRef, useState } from "react";
import type { Arrow, Topic } from "../model.ts";

interface Box { left: number; right: number; top: number; bottom: number; band: number }
interface Line { path: string; label?: string | undefined; x: number; y: number; anchor: "middle" | "start" | "end" }

/**
 * Boxes in rows with arrows between them. The boxes are ordinary parts of the page, so a sentence in one zooms like any
 * other and a box can hold a map of its own; the arrows are drawn again whenever a box grows, shrinks or wraps.
 */
export function MapView({ rows, arrows, wide, children }: { rows: Topic[][]; arrows: Arrow[]; wide(topic: Topic): boolean; children(topic: Topic): ReactNode }) {
  const area = useRef<HTMLDivElement>(null);
  const [lines, setLines] = useState<Line[]>([]);
  const [first, setFirst] = useState({ x: 0, y: 0 });
  const head = useId();
  useLayoutEffect(() => {
    const element = area.current!;
    const boxes = [...element.querySelectorAll<HTMLElement>(":scope > .row > .box")];
    const draw = () => {
      setLines(route(measure(boxes), arrows, element.clientWidth));
      const box = boxes[0]!, y = box.offsetTop + Math.min(box.offsetHeight / 2, 24);
      setFirst(last => last.x === box.offsetLeft && last.y === y ? last : { x: box.offsetLeft, y });
    };
    draw();
    const observer = new ResizeObserver(draw);
    for (const item of [element, ...boxes]) observer.observe(item);
    return () => observer.disconnect();
  }, [arrows]);
  const labeled = arrows.some(arrow => arrow.label && rows.some(row => row.some(box => box.id === arrow.from) && row.some(box => box.id === arrow.to)));
  return <div ref={area} className="map" data-labeled={labeled || undefined} style={{ "--first-x": first.x + "px", "--first-y": first.y + "px" } as CSSProperties}>
    {rows.map((row, at) => <div key={at} className="row">
      {row.map(topic => <div key={topic.id} className={wide(topic) ? "box wide" : "box"} data-box={topic.id}>{children(topic)}</div>)}
    </div>)}
    <svg aria-hidden="true">
      <defs><marker id={head} viewBox="0 0 8 8" refX="7" refY="4" markerWidth="8" markerHeight="8" orient="auto"><path d="M0 0 8 4 0 8z" /></marker></defs>
      {lines.map((line, at) => <g key={at}>
        <path className="line" d={line.path} markerEnd={`url(#${head})`} />
        {line.label && <text x={line.x} y={line.y} textAnchor={line.anchor} dominantBaseline="central">{line.label}</text>}
      </g>)}
    </svg>
    <ul className="arrows">{arrows.map((arrow, at) => <li key={at}>{arrow.from} to {arrow.to}{arrow.label && ": " + arrow.label}</li>)}</ul>
  </div>;
}

/** Where the boxes are now. A band is what a row became: on a narrow screen every box has one of its own. */
function measure(elements: HTMLElement[]): Map<string, Box> {
  const result = new Map<string, Box>();
  let band = -1, below = -Infinity;
  for (const element of elements) {
    // Offsets, not the rectangles on screen: those are scaled while the page zooms.
    const left = element.offsetLeft, top = element.offsetTop, right = left + element.offsetWidth, bottom = top + element.offsetHeight;
    if (top >= below - 1) { band++; below = -Infinity; }
    below = Math.max(below, bottom);
    result.set(element.dataset.box!, { left, right, top, bottom, band });
  }
  return result;
}

/**
 * Neighbors in a row are joined side to side. Every other arrow leaves through the gap between two bands, where it has a
 * height of its own, and one that passes a whole band goes around it along the right edge.
 */
function route(boxes: Map<string, Box>, arrows: Arrow[], width: number): Line[] {
  const all = [...boxes.values()];
  const bands = Array.from({ length: Math.max(...all.map(box => box.band)) + 1 }, (_, band) => {
    const members = all.filter(box => box.band === band);
    return { top: Math.min(...members.map(box => box.top)), bottom: Math.max(...members.map(box => box.bottom)) };
  });
  const found = arrows.map(arrow => {
    const from = boxes.get(arrow.from)!, to = boxes.get(arrow.to)!;
    const [first, last] = from.left < to.left ? [from, to] : [to, from];
    const beside = from.band === to.band && !all.some(box => box.band === from.band && box.left > first.left && box.left < last.left);
    // A gap is named by the band above it; an arrow back to its own row uses the gap below, or above the last row.
    const down = to.band > from.band || (to.band === from.band && from.band < bands.length - 1);
    const leave = down ? from.band : from.band - 1;
    const enter = to.band > from.band ? to.band - 1 : to.band < from.band ? to.band : leave;
    return { arrow, from, to, beside, down, leave, enter, below: to.band < from.band || (to.band === from.band && down) };
  });
  // Boxes that face each other are joined by a straight line. The others leave from the side's point nearest to the other box,
  // and step aside when an arrow is there already.
  const x = new Map<number, number>(), taken = new Map<string, number[]>();
  const side = (box: Box, bottom: boolean) => `${box.band}:${box.left}:${bottom}`;
  const use = (key: string, at: number) => taken.set(key, [...taken.get(key) ?? [], at]);
  found.forEach((item, of) => {
    if (item.beside || item.leave !== item.enter || item.from.band === item.to.band) return;
    const left = Math.max(item.from.left, item.to.left), right = Math.min(item.from.right, item.to.right);
        const pair = found.filter(other => [other.from, other.to].every(box => box === item.from || box === item.to));
    if (right - left < 24 * pair.length) return;
    const at = left + (right - left) * (pair.indexOf(item) + 1) / (pair.length + 1);
    x.set(of, at); x.set(of + 0.5, at);
    use(side(item.from, item.down), at); use(side(item.to, item.below), at);
  });
  const near = (box: Box, bottom: boolean, other: Box) => {
    const key = side(box, bottom), least = box.left + 22, most = box.right - 22, busy = taken.get(key) ?? [];
    const wish = Math.min(most, Math.max(least, (other.left + other.right) / 2));
    const free = Array.from({ length: 24 }, (_, step) => wish + (step % 2 ? 1 : -1) * Math.ceil(step / 2) * 14)
      .find(at => at >= least && at <= most && busy.every(one => Math.abs(one - at) >= 26)) ?? wish;
    use(key, free);
    return free;
  };
  found.forEach((item, of) => {
    if (item.beside || x.has(of)) return;
    x.set(of, near(item.from, item.down, item.to));
    x.set(of + 0.5, near(item.to, item.below, item.from));
  });
  // Two arrows between the same boxes keep their order at both ends, so they run side by side.
  found.forEach((item, of) => {
    const twins = found.flatMap((other, at) => [other.from, other.to].every(box => box === item.from || box === item.to) && !other.beside ? [at] : []);
    if (twins.length < 2 || twins[0] !== of || item.from === item.to) return;
    for (const box of [item.from, item.to]) {
      const ends = twins.map(at => found[at]!.from === box ? at : at + 0.5);
      const sorted = ends.map(end => x.get(end)!).sort((one, other) => one - other);
      ends.forEach((end, at) => x.set(end, sorted[at]!));
    }
  });
  const straight = (of: number) => found[of]!.leave === found[of]!.enter && Math.abs(x.get(of)! - x.get(of + 0.5)!) < 6;
  // In a gap, arrows that go left are stacked from the left one down and arrows that go right from the right one: then none cuts another.
  const order = (of: number) => {
    const [upper, lower] = found[of]!.down ? [x.get(of)!, x.get(of + 0.5)!] : [x.get(of + 0.5)!, x.get(of)!];
    return lower < upper ? upper : 1e6 - upper;
  };
  const users = bands.map((_, gap) => found.flatMap((item, of) => !item.beside && !straight(of) && (item.leave === gap || item.enter === gap) ? [of] : [])
    .sort((one, other) => order(one) - order(other)));
  const height = (gap: number, of: number) => {
    const top = bands[gap]!.bottom, bottom = bands[gap + 1]?.top ?? top + 40;
    return top + (bottom - top) * (users[gap]!.indexOf(of) + 1) / (users[gap]!.length + 1);
  };
  let lanes = 0;
  return found.map((item, of): Line => {
    const { from, to } = item, label = item.arrow.label;
    if (item.beside) {
      const right = to.left > from.left, start = right ? from.right : from.left, end = right ? to.left : to.right;
      const pairs = found.filter(other => other.beside && [other.from, other.to].every(box => box === from || box === to));
      const y = (Math.max(from.top, to.top) + Math.min(from.bottom, to.bottom)) / 2 + (pairs.indexOf(item) - (pairs.length - 1) / 2) * 28;
      return { path: `M${start} ${y}H${end}`, label, x: (start + end) / 2, y: y - 11, anchor: "middle" };
    }
    const start = x.get(of)!, end = x.get(of + 0.5)!;
    const y0 = item.down ? from.bottom : from.top, y1 = item.below ? to.bottom : to.top;
    const out = height(item.leave, of);
    if (item.leave === item.enter) {
      // Beside its arrow, on the side where the next arrow is farther away.
      const others = [...taken.get(side(from, item.down)) ?? [], ...taken.get(side(to, item.below)) ?? []];
      const room = (at: number, by: number) => Math.min(Infinity, ...others.map(other => (other - at) * by).filter(far => far > 6));
      const least = Math.min(start, end), most = Math.max(start, end), onLeft = room(most, 1) < 110 && room(least, -1) > room(most, 1);
      const beside = { x: onLeft ? least - 8 : most + 8, y: (y0 + y1) / 2, anchor: onLeft ? "end" as const : "start" as const };
      if (straight(of)) return { path: `M${start} ${y0}V${y1}`, label, ...beside };
      const path = `M${start} ${y0}V${out}H${end}V${y1}`;
      // On its line only when the line is longer than the text.
      return most - least > (label?.length ?? 0) * 7 + 24 ? { path, label, x: (start + end) / 2, y: out, anchor: "middle" } : { path, label, ...beside };
    }
    const lane = width - 6 - lanes++ * 10, into = height(item.enter, of);
    return { path: `M${start} ${y0}V${out}H${lane}V${into}H${end}V${y1}`, label, x: (start + lane) / 2, y: out, anchor: "middle" };
  });
}
