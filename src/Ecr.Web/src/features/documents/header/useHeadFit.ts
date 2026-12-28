import { useLayoutEffect, useRef, type RefObject } from 'react';

/** The most a status row gives up: 1 - the author's name, 2 - dates and explanations, 3 - the word of Issues, 4 - the other words
 * become icons with a hint, 5 - «Recalculate» (F9 and the mark stay) and the empty space kept for the actions, 6 - the name of the sheet (its tab names it), 7 - History (a tab of the inspector).
 * The month always stays. */
const MaxFit = 7;

/** From here on a word is lost that is nowhere else in the head. The month of «Approve» and «Return» is: it stands beside the name of the sheet. */
const WordsLostFrom = 3;

/**
 * ✎ fx-doc-discussion-history-placement: what the status row drops when there is no room (`data-fit`, `docHead.css`).
 *
 * ⛔ Measured on the content, not by a window width: the texts differ by language and state. The row was simply cut at its edge, and at
 * 1366 px with a panel open «Results are out of date» was gone, while the author's name stood there cut in the middle. Never dropped: the
 * state, the «out of date» mark, Issues and the actions. Runs before the paint, so nothing flickers; the row's height never changes.
 *
 * The buttons of a decision name their month (`data-short` is the label without it). With a panel open two such buttons left no room for the state:
 * the actions went to a row of their own and the table 38 px down. The month goes from the buttons first (`data-actions`), and only when it helps:
 * on a narrow page the actions have their own row anyway, and there it stays.
 */
export function useHeadFit(): RefObject<HTMLDivElement | null> {
  const ref = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    const part = ref.current;
    const texts = part?.querySelector<HTMLElement>('.ecr-doc-status');
    if (part === null || texts === null || texts === undefined) return undefined;

    const actions = part.nextElementSibling;
    const oneRow = (): boolean =>
      !(actions instanceof HTMLElement) || actions.offsetTop < part.offsetTop + part.offsetHeight;

    const shorten = (): number => {
      for (let level = 0; level <= MaxFit; level += 1) {
        part.dataset['fit'] = String(level);
        // The sheet's name gives way (with an ellipsis) only after the author, the dates and the word of Issues, but before the other words become icons.
        const name = level < 3 ? texts.querySelector('.ecr-head-sheet') : null;
        const nameCut = name !== null && name.scrollWidth > name.clientWidth + 1;
        // The month is cut by its own ellipsis, so the row itself never tells it.
        const month = texts.querySelector('.ecr-head-month');
        const monthCut = month !== null && month.scrollWidth > month.clientWidth + 1;
        if (!nameCut && !monthCut && texts.scrollWidth <= texts.clientWidth) return level;
      }

      return MaxFit;
    };
    const measure = (): void => {
      delete part.dataset['actions'];
      const level = shorten();
      const together = oneRow();
      if ((together && level < WordsLostFrom) || !(actions?.querySelector('[data-short]') instanceof HTMLElement)) return;

      part.dataset['actions'] = 'short';
      const shorter = shorten();
      if (oneRow() && (!together || shorter < level)) return;

      delete part.dataset['actions'];
      shorten();
    };
    measure();
    // A level can make the left part wider (5: the empty space of the actions); measured again from 0 it comes to the same level, so it ends there.
    const size = new ResizeObserver(measure);
    size.observe(part);
    const content = new MutationObserver(measure);
    content.observe(part, { childList: true, characterData: true, subtree: true });
    // Another month or another action: the left part keeps its width when the actions stand on a row of their own.
    if (actions !== null) content.observe(actions, { childList: true, characterData: true, subtree: true });

    return () => {
      size.disconnect();
      content.disconnect();
    };
  }, []);

  return ref;
}
