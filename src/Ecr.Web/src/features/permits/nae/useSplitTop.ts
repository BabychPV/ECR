import { useEffect, useLayoutEffect, type RefObject } from 'react';

/** CSS variable: the distance from the top of the document to the "tree + node panel" block (px). Read by `naeStructure.css`. */
export const SplitTopVar = '--nae-split-top';

/**
 * The height of the "tree + node panel" block on the NAE structure page equals the window height minus what stands above it
 * (app header, title, submenu, import buttons). This differs between screens and will change when the import
 * panel expands, so the offset is MEASURED, not guessed with a constant: then the page itself does not scroll, while the tree and
 * the node panel each have their own scroll (human 05.11: "the window jumps when I scroll to the selected node's attributes").
 *
 * Offset = the block's `top` + the window scroll, i.e. it does not depend on where the window is now. Measured after every render
 * (idempotently) and on window or content-above-the-block resize.
 */
export function useSplitTop(ref: RefObject<HTMLElement | null>): void {
  const measure = (): void => {
    const element = ref.current;
    if (element === null) return;
    const top = Math.max(0, Math.round(element.getBoundingClientRect().top + window.scrollY));
    element.style.setProperty(SplitTopVar, `${String(top)}px`);
  };

  useLayoutEffect(measure);

  useEffect(() => {
    window.addEventListener('resize', measure);
    const parent = ref.current?.parentElement;
    const observer = typeof ResizeObserver === 'undefined' || !parent ? null : new ResizeObserver(measure);
    if (parent) observer?.observe(parent);

    return () => {
      window.removeEventListener('resize', measure);
      observer?.disconnect();
    };
    // `measure` reads only a ref: it does not change behaviour between renders.
  }, []);
}
