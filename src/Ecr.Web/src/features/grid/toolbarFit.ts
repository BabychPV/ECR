import { useLayoutEffect, useRef, useState, type RefObject } from 'react';

/** Width the toolbar needs for ONE row: the natural widths of the buttons of its zones plus the gaps. */
export function neededWidth(toolbar: HTMLElement): number {
  const gap = Number.parseFloat(getComputedStyle(toolbar).columnGap) || 0;
  let width = 0;
  let items = 0;
  for (const zone of toolbar.children) {
    for (const item of zone.children) {
      const box = item.getBoundingClientRect();
      if (box.width === 0 || getComputedStyle(item).position === 'absolute') continue;
      width += box.width;
      items += 1;
    }
  }

  return width + Math.max(0, items - 1) * gap;
}

/**
 * Whether the buttons do not fit in one row, so the row actions go to «⋯». Measured on the toolbar, not on the window: the same
 * window holds the English buttons and does not hold the Russian ones. The width needed by ALL buttons is remembered from the last
 * layout that had them, so folding does not make them «fit» again and flip back.
 *
 * @param enabled `false` - already folded for another reason, or the toolbar is not on screen yet.
 * @param language Its change makes the remembered width void.
 */
export function useToolbarFit(ref: RefObject<HTMLElement | null>, enabled: boolean, language: string): boolean {
  const [tightFor, setTightFor] = useState<string | null>(null);
  const needed = useRef(0);
  const tight = enabled && tightFor === language;

  useLayoutEffect(() => {
    const toolbar = ref.current;
    if (!enabled || toolbar === null) return;
    const measure = (): void => {
      if (toolbar.clientWidth === 0) return; // a hidden table
      if (!tight) needed.current = neededWidth(toolbar);
      setTightFor(needed.current > toolbar.clientWidth + 0.5 ? language : null);
    };
    measure();
    if (typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(measure);
    observer.observe(toolbar);
    for (const zone of toolbar.children) observer.observe(zone);

    return () => observer.disconnect();
  }, [ref, enabled, language, tight]);

  return tight;
}
