import { type Topic, zooms } from "../model.ts";

/**
 * Pinching zooms the topic under the pointer or between the fingers, and so does the wheel with Ctrl or ⌘, which is also how
 * Chrome and Firefox report a pinch on a trackpad. Safari on a Mac reports it as gesture events instead. A scroll never zooms:
 * a wheel without a key stays the browser's, and a key that goes down during a scroll (Cmd+Tab while momentum goes on) does
 * not turn the rest of it into a zoom. An enlarged picture keeps its gestures to itself.
 */
export function watchGestures(element: HTMLElement, topics: ReadonlyMap<string, { topic: Topic; path: Topic[] }>, open: { readonly current: ReadonlySet<string> }, zoom: (topic: Topic, open: boolean) => void): () => void {
  let kind: "zoom" | "scroll" | undefined, topic: Topic | undefined, turned = 0, last = 0;
  /** A pinch that Safari reports: where it began and how far the fingers were apart at its last step. */
  let pinched: { from: Element; scale: number } | undefined;
  const pause = 180, step = 24;

  // The innermost topic at a point that can still move that way, or one of the topics around it.
  const at = (from: Element, by: number): Topic | undefined => {
    const id = from.closest<HTMLElement>("[data-topic]")?.dataset.topic;
    const found = id ? topics.get(id) : undefined;
    return found && [found.topic, ...found.path.toReversed()].find(item => zooms(item) && open.current.has(item.id) === by < 0);
  };
  /** Zooms one step once two fingers have moved far enough apart or together, and says whether they have. */
  const spread = (from: Element, ratio: number) => {
    if (ratio > 0.75 && ratio < 1.35) return false;
    const by = ratio > 1 ? 1 : -1, now = at(from, by);
    if (now) zoom(now, by > 0);
    return true;
  };
  const enlarged = (event: Event) => (event.target as Element).closest("dialog") !== null;
  const wheel = (event: WheelEvent) => {
    const key = event.ctrlKey || event.metaKey;
    // Safari's own events count its pinch.
    if (pinched && key) { event.preventDefault(); return; }
    // Its end got lost if a plain wheel arrives.
    pinched = undefined;
    if (enlarged(event) || Math.abs(event.deltaX) > Math.abs(event.deltaY) || event.deltaY === 0) return;
    if (event.timeStamp - last > pause) kind = undefined;
    last = event.timeStamp;
    if (!key) { kind = "scroll"; return; }
    if (kind === "scroll") return;
    const by = -event.deltaY, target = event.target as Element;
    if (!kind) { kind = "zoom"; topic = at(target, by); turned = 0; }
    event.preventDefault();
    const before = turned;
    turned += by;
    const count = (distance: number) => { const far = Math.abs(distance); return far < step ? 0 : 1 + Math.floor((far - step) / (step * 2)); };
    if (count(turned) > count(before)) {
      const now = at(target, by) ?? topic;
      if (now) zoom(now, by > 0);
    }
  };
  // A finger on a touch screen raises these too: there `between` is set and the touch events do the work.
  const gesture = (event: Event) => {
    const { scale, type } = event as Event & { scale: number };
    if (type === "gestureend") pinched = undefined;
    if (enlarged(event)) return;
    // Or Safari magnifies the page.
    event.preventDefault();
    if (between) pinched = undefined;
    else if (type === "gesturestart") pinched = { from: event.target as Element, scale: 1 };
    else if (pinched && spread(pinched.from, scale / pinched.scale)) pinched.scale = scale;
  };
  let apart = 0, between: Element | undefined;
  const distance = (event: TouchEvent) => Math.hypot(event.touches[0]!.clientX - event.touches[1]!.clientX, event.touches[0]!.clientY - event.touches[1]!.clientY);
  const start = (event: TouchEvent) => {
    if (event.touches.length !== 2 || enlarged(event)) return;
    event.preventDefault();
    apart = distance(event);
    between = document.elementFromPoint((event.touches[0]!.clientX + event.touches[1]!.clientX) / 2, (event.touches[0]!.clientY + event.touches[1]!.clientY) / 2) ?? undefined;
  };
  const move = (event: TouchEvent) => {
    if (event.touches.length !== 2 || !between) return;
    event.preventDefault();
    if (spread(between, distance(event) / apart)) apart = distance(event);
  };
  const end = () => { between = undefined; };
  element.addEventListener("wheel", wheel, { passive: false });
  element.addEventListener("touchstart", start, { passive: false });
  element.addEventListener("touchmove", move, { passive: false });
  element.addEventListener("touchend", end);
  element.addEventListener("touchcancel", end);
  const gestures = ["gesturestart", "gesturechange", "gestureend"];
  for (const type of gestures) element.addEventListener(type, gesture, { passive: false });
  return () => {
    element.removeEventListener("wheel", wheel);
    element.removeEventListener("touchstart", start);
    element.removeEventListener("touchmove", move);
    element.removeEventListener("touchend", end);
    element.removeEventListener("touchcancel", end);
    for (const type of gestures) element.removeEventListener(type, gesture);
  };
}
