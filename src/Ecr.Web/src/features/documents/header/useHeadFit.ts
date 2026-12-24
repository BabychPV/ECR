import { useLayoutEffect, useRef, type RefObject } from 'react';

/** The most a status row gives up: 1 - the author's name, 2 - dates and explanations, 3 - the word of Issues, 4 - the other words
 * become icons with a hint, 5 - «Recalculate» (F9 and the mark stay), 6 - the name of the sheet (its tab names it). The month always stays. */
const MaxFit = 6;

/**
 * ✎ fx-doc-discussion-history-placement: what the status row drops when there is no room (`data-fit`, `docHead.css`).
 *
 * ⛔ Measured on the content, not by a window width: the texts differ by language and state. The row was simply cut at its edge, and at
 * 1366 px with a panel open «Results are out of date» was gone, while the author's name stood there cut in the middle. Never dropped: the
 * state, the «out of date» mark, Issues and the actions. Runs before the paint, so nothing flickers; the row's height never changes.
 */
export function useHeadFit(): RefObject<HTMLDivElement | null> {
  const ref = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    const part = ref.current;
    const texts = part?.querySelector<HTMLElement>('.ecr-doc-status');
    if (part === null || texts === null || texts === undefined) return undefined;

    const measure = (): void => {
      for (let level = 0; level <= MaxFit; level += 1) {
        part.dataset['fit'] = String(level);
        // The sheet's name gives way (with an ellipsis) only after the author, the dates and the word of Issues, but before the other words become icons.
        const name = level < 3 ? texts.querySelector('.ecr-head-sheet') : null;
        const nameCut = name !== null && name.scrollWidth > name.clientWidth + 1;
        if (!nameCut && texts.scrollWidth <= texts.clientWidth) return;
      }
    };
    measure();
    // The width of the left part does not depend on its content, so setting a level cannot start the observer again.
    const size = new ResizeObserver(measure);
    size.observe(part);
    const content = new MutationObserver(measure);
    content.observe(part, { childList: true, characterData: true, subtree: true });

    return () => {
      size.disconnect();
      content.disconnect();
    };
  }, []);

  return ref;
}
