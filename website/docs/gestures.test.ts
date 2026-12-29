// The wheel, gesture and touch events the page gets, played to its gesture code: what changes the level of detail and what does
// not. The events are made by hand, so this needs no browser.
import { beforeEach, expect, test } from "bun:test";
import type { Topic } from "./model.ts";
import { watchGestures } from "./src/gestures.ts";

const topic = (id: string, ...inner: Topic[]): Topic => ({ id, say: [id], body: inner.length ? inner.map(part => ({ kind: "topic", topic: part })) : [{ kind: "code", text: id }] });
const child = topic("child"), root = topic("root", child);
const topics = new Map([["root", { topic: root, path: [] as Topic[] }], ["child", { topic: child, path: [root] }]]);

/** An element of the page: the sentence of a topic, or something else inside it. */
const inTopic = (id: string, ...also: string[]) => ({
  closest(selector: string) {
    return selector === "[data-topic]" ? { dataset: { topic: id } } : selector === "[data-line]" || also.includes(selector) ? this : null;
  },
}) as unknown as Element;

let page: EventTarget, open: Set<string>, changes: string[], clock: number;
beforeEach(() => {
  page = new EventTarget(); open = new Set(); changes = []; clock = 1000;
  // Where the page is at its top, where scrolling up once zoomed out.
  Object.assign(globalThis, { scrollY: 0 });
  watchGestures(page as HTMLElement, topics, { get current() { return open; } }, (item, to) => {
    changes.push((to ? "open " : "close ") + item.id);
    if (to) open.add(item.id); else open.delete(item.id);
  });
});

/** Sends one event and says whether the page kept the browser from scrolling or magnifying. */
function send(type: string, target: Element, fields: object = {}, after = 16) {
  const event = new Event(type, { cancelable: true });
  for (const [name, value] of Object.entries({ target, timeStamp: clock += after, ...fields })) Object.defineProperty(event, name, { value });
  page.dispatchEvent(event);
  return event.defaultPrevented;
}
const wheel = (target: Element, deltaY: number, fields: object = {}, after?: number) => send("wheel", target, { deltaX: 0, deltaY, ctrlKey: false, metaKey: false, ...fields }, after);
/** A trackpad swipe and the momentum after it. */
const swipe = (target: Element, direction: 1 | -1, fields: object = {}) =>
  [4, 12, 30, 60, 90, 90, 70, 50, 34, 22, 14, 8, 4, 2, 1].map((by, at) => wheel(target, direction * by, fields, at ? 16 : 1000));

test("scrolling down over a sentence opens nothing", () => {
  expect(swipe(inTopic("root"), 1)).not.toContain(true);
  expect(changes).toEqual([]);
});

test("scrolling up at the top of the page closes nothing", () => {
  open = new Set(["root", "child"]);
  expect(swipe(inTopic("child"), -1)).not.toContain(true);
  expect(changes).toEqual([]);
});

test("a mouse wheel notch changes nothing", () => {
  expect(wheel(inTopic("root"), 120)).toBe(false);
  expect(changes).toEqual([]);
});

for (const key of ["ctrlKey", "metaKey"]) test(`the wheel with ${key} zooms in and out`, () => {
  expect(wheel(inTopic("root"), -30, { [key]: true })).toBe(true);
  expect(changes).toEqual(["open root"]);
  wheel(inTopic("root"), 30, { [key]: true }, 1000);
  expect(changes).toEqual(["open root", "close root"]);
});

test("momentum that goes on after the key is let go is a scroll", () => {
  wheel(inTopic("root"), -30, { ctrlKey: true });
  changes.length = 0;
  const kept = [90, 90, 70, 50, 34].map(by => wheel(inTopic("root"), by));
  expect(kept).not.toContain(true);
  expect(changes).toEqual([]);
});

test("a key that goes down in the middle of a scroll, as with Cmd+Tab, does not make it a zoom", () => {
  wheel(inTopic("root"), -30);
  for (let at = 0; at < 6; at++) wheel(inTopic("root"), -60, { metaKey: true });
  expect(changes).toEqual([]);
});

test("Safari's pinch zooms in and out, and the page is not magnified", () => {
  expect(send("gesturestart", inTopic("root"), { scale: 1 })).toBe(true);
  expect(send("gesturechange", inTopic("root"), { scale: 1.1 })).toBe(true);
  expect(changes).toEqual([]);
  send("gesturechange", inTopic("root"), { scale: 1.5 });
  send("gestureend", inTopic("root"), { scale: 1.5 });
  expect(changes).toEqual(["open root"]);
  send("gesturestart", inTopic("root"), { scale: 1 });
  send("gesturechange", inTopic("root"), { scale: 0.6 });
  expect(changes).toEqual(["open root", "close root"]);
});

test("a wheel event of the same pinch does not count twice", () => {
  send("gesturestart", inTopic("root"), { scale: 1 });
  expect(wheel(inTopic("root"), -90, { ctrlKey: true })).toBe(true);
  expect(changes).toEqual([]);
});

test("a pinch whose end got lost holds back no scroll and no later zoom", () => {
  send("gesturestart", inTopic("root"), { scale: 1 });
  expect(wheel(inTopic("root"), 60, {}, 1000)).toBe(false);
  wheel(inTopic("root"), -30, { ctrlKey: true }, 1000);
  expect(changes).toEqual(["open root"]);
});

test("two fingers on a touch screen count once, though Safari also reports a gesture", () => {
  const fingers = (apart: number) => ({ touches: [{ clientX: 0, clientY: 0 }, { clientX: apart, clientY: 0 }] });
  Object.assign(globalThis, { document: { elementFromPoint: () => inTopic("root") } });
  send("touchstart", inTopic("root"), fingers(100));
  send("gesturestart", inTopic("root"), { scale: 1 });
  send("touchmove", inTopic("root"), fingers(150));
  send("gesturechange", inTopic("root"), { scale: 1.5 });
  expect(changes).toEqual(["open root"]);
  send("touchend", inTopic("root"), { touches: [] });
});

test("an enlarged picture keeps its pinch to itself", () => {
  open = new Set(["root"]);
  const picture = inTopic("root", "dialog");
  expect(wheel(picture, 90, { ctrlKey: true })).toBe(false);
  expect(send("gesturestart", picture, { scale: 1 })).toBe(false);
  send("gesturechange", picture, { scale: 0.5 });
  expect(changes).toEqual([]);
});
