import { useEffect, useRef } from "react";

/** The meaning of the term under the pointer, with the focus, or tapped. One box serves the whole page. */
export function Meaning({ page, terms }: { page: React.RefObject<HTMLElement | null>; terms: Record<string, string> }) {
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const element = page.current!, meaning = box.current!;
    let shown: HTMLElement | undefined, timer: ReturnType<typeof setTimeout> | undefined;
    const hide = () => {
      clearTimeout(timer);
      shown?.removeAttribute("aria-describedby");
      shown = undefined;
      if (meaning.matches(":popover-open")) meaning.hidePopover();
    };
    const show = (term: HTMLElement) => {
      if (term === shown) return;
      hide();
      shown = term;
      meaning.textContent = terms[term.dataset.term!] ?? "";
      term.setAttribute("aria-describedby", meaning.id);
      meaning.showPopover();
      // A term that wraps has two boxes: the meaning belongs to the first.
      const at = term.getClientRects()[0]!, space = 8;
      const above = at.bottom + space + meaning.offsetHeight > innerHeight && at.top > meaning.offsetHeight + space;
      meaning.style.left = Math.max(space, Math.min(at.left, document.documentElement.clientWidth - meaning.offsetWidth - space)) + "px";
      meaning.style.top = (above ? at.top - meaning.offsetHeight - space : at.bottom + space) + "px";
    };
    const term = (event: Event) => (event.target as Element).closest<HTMLElement>(".term") ?? undefined;
    const over = (event: PointerEvent) => {
      const found = term(event);
      if (event.pointerType === "touch" || !found) return;
      clearTimeout(timer);
      timer = setTimeout(() => show(found), 120);
    };
    const out = (event: PointerEvent) => { if (event.pointerType !== "touch" && term(event)) hide(); };
    const click = (event: MouseEvent) => {
      const found = term(event);
      if ((event as PointerEvent).pointerType === "touch" && found && found !== shown) show(found); else hide();
    };
    const focus = (event: FocusEvent) => { const found = term(event); if (found?.matches(":focus-visible")) show(found); };
    const key = (event: KeyboardEvent) => { if (event.key === "Escape") hide(); };
    element.addEventListener("pointerover", over);
    element.addEventListener("pointerout", out);
    element.addEventListener("focusin", focus);
    element.addEventListener("focusout", hide);
    document.addEventListener("click", click);
    document.addEventListener("keydown", key);
    addEventListener("scroll", hide, { passive: true });
    return () => {
      hide();
      element.removeEventListener("pointerover", over);
      element.removeEventListener("pointerout", out);
      element.removeEventListener("focusin", focus);
      element.removeEventListener("focusout", hide);
      document.removeEventListener("click", click);
      document.removeEventListener("keydown", key);
      removeEventListener("scroll", hide);
    };
  }, [page, terms]);
  return <div ref={box} id="meaning" className="meaning" role="tooltip" popover="manual" />;
}
