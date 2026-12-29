import { useEffect, useState, type RefObject } from 'react';

/** On which sides of the strip there is something to scroll to. */
export interface StripEdges {
  readonly left: boolean;
  readonly right: boolean;
}

/** How far a cut edge of the strip fades, in px: the open tab stays clear of it. As in `.ecr-tab-strip` and `.doc-sheet-strip`. */
const Fade = 28;

/**
 * A row of tabs that stays on one line and scrolls sideways when it does not fit (the sheets of a document, the inspector): the wheel
 * scrolls it, the open tab is always in sight. `content` changes with whatever draws the row anew or changes its
 * widths: the number of tabs, their counts.
 */
export function useTabStrip(list: RefObject<HTMLElement | null>, active: string | null | undefined, content: string | number): StripEdges {
  const [edges, setEdges] = useState<StripEdges>({ left: false, right: false });

  useEffect(() => {
    const element = list.current;
    if (element === null) return;

    const measure = (): void => {
      const left = element.scrollLeft > 1;
      const right = element.scrollLeft + element.clientWidth < element.scrollWidth - 1;
      setEdges((current) => (current.left === left && current.right === right ? current : { left, right }));
    };

    measure();
    element.addEventListener('scroll', measure, { passive: true });
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measure);
    observer?.observe(element);

    // The mouse wheel over the strip scrolls it sideways (vertical delta → horizontal).
    const onWheel = (event: WheelEvent): void => {
      if (element.scrollWidth <= element.clientWidth || Math.abs(event.deltaY) <= Math.abs(event.deltaX)) return;
      event.preventDefault();
      element.scrollLeft += event.deltaY;
    };
    element.addEventListener('wheel', onWheel, { passive: false });

    return () => {
      element.removeEventListener('scroll', measure);
      element.removeEventListener('wheel', onWheel);
      observer?.disconnect();
    };
  }, [list, content]);

  // The active tab is always in the visible zone of the strip.
  // ⛔ PERIODNAV: HORIZONTALLY only, within the strip itself. `scrollIntoView` also scrolled the page: after a period change
  // the strip mounts again, and a tab under the screen edge dragged the page scroll down.
  useEffect(() => {
    const strip = list.current;
    const tab = strip?.querySelector<HTMLElement>('[role="tab"][aria-selected="true"]');
    if (strip === null || tab === null || tab === undefined || strip.scrollWidth <= strip.clientWidth) return;

    const tabBox = tab.getBoundingClientRect();
    const tabLeft = tabBox.left - strip.getBoundingClientRect().left + strip.scrollLeft;
    const tabRight = tabLeft + tabBox.width;
    // At either end of the row the browser stops by itself, and that edge does not fade.
    if (tabLeft - Fade < strip.scrollLeft) strip.scrollLeft = Math.max(0, tabLeft - Fade);
    else if (tabRight + Fade > strip.scrollLeft + strip.clientWidth) strip.scrollLeft = tabRight + Fade - strip.clientWidth;
  }, [list, active, content]);

  return edges;
}
