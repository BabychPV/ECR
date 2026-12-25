import { useEffect, type RefObject } from 'react';

/**
 * ✎ doc-head-a2 (coordinator, full e2e 49869269413: issuesGoToNoPageScroll + sourceChangedAfterApproval): "Go to" / "Show rows"
 * NEVER scroll the page, and the target cell must be visible. A `70vh` grid under the tall A" header went past the bottom of the window, and
 * the last rows (R40) after scrolling the grid's OWN viewport stayed below the window edge. So the grid height comes from the available space:
 * the whole slot of the first table (header, panel, grid, status bar - `SlotChrome`) fits into the window under the header, but not above 70vh
 * and not below `GridMinHeight`. The value is the CSS variable `--ecr-grid-h` on the slots' parent: it is read by the grid (`DocumentGrid`) and
 * the reserved slot height (`TableSlotMinHeight`) - both stay equal.
 */
export const GridHeightVar = '--ecr-grid-h';

/** Grid height: a variable from the available space; without it (stand, tests) - 70vh, as before. */
export const GridHeight = `var(${GridHeightVar}, 70vh)`;

/** What a slot has beyond the grid itself (header, panel, status bar, gaps) - the same as `+ 160px` in `TableSlotMinHeight`. */
const SlotChrome = 160;
/** Reserve under the slot down to the bottom of the window. */
const BottomGap = 8;
/**
 * The smallest grid height - so that the grid does not vanish in a low window, and in a tall one keeps its rows under an open document
 * header: the page scrolls then, the table is not squeezed to five rows.
 */
const GridMinRem = 12;
const GridMinShare = 30;
const GridMinHeight = `max(${String(GridMinRem)}rem, ${String(GridMinShare)}dvh)`;

/** The largest correction for the wrapper that `SlotChrome` does not know about (page margins, panel frame, bottom tab row). */
const MaxExtra = 240;
/** The most the grid can be enlarged relative to `SlotChrome` (when the slot wrapper is smaller than assumed). */
const MaxGrow = 80;
/** Empty space under the content that remains when the page no longer scrolls. */
const TargetSlack = 12;

/**
 * The variable value for a slot starting `slotTop` px from the top of the page. `extra` is the measured correction: by how much the
 * page overflowed the window at `extra = 0` (✎ fx-b82-ui-meds: at 1366x768 the slot wrapper was ~45 px bigger than `SlotChrome`).
 */
export function gridHeightFor(slotTop: number, extra = 0): string {
  const top = Math.max(0, Math.round(slotTop));
  const more = Math.min(MaxExtra, Math.max(-MaxGrow, Math.round(extra)));

  return `max(${GridMinHeight}, min(70vh, calc(100dvh - ${String(top + SlotChrome + BottomGap + more)}px)))`;
}

/**
 * Sets `--ecr-grid-h` on the slots' parent by the top of the FIRST slot in page coordinates (not window: scrolling does not
 * change the value). Re-measured on page resize (header grew/shrank) and window resize; the variable is written only when it changed.
 */
export function useGridFitHeight(firstSlot: () => HTMLElement | null, enabled: boolean, host?: RefObject<HTMLElement | null>): void {
  useEffect(() => {
    if (!enabled) return undefined;
    let frame = 0;
    let applied: { parent: HTMLElement; value: string } | null = null;
    // A correction for the wrapper that the fixed `SlotChrome` does not cover: found by measuring the real page scroll.
    let extra = 0;
    const apply = (): void => {
      const slot = firstSlot();
      const parent = host?.current ?? slot?.parentElement ?? null;
      if (slot === null || parent === null) return;
      // The "full screen" mode (`body[data-sheet-full]`) sets the grid height itself: the variable for the normal view is not needed there.
      if (document.body.hasAttribute('data-sheet-full')) return;
      const value = gridHeightFor(slot.getBoundingClientRect().top + window.scrollY, extra);
      if (applied !== null && applied.parent === parent && applied.value === value) return;
      if (applied !== null && applied.parent !== parent) applied.parent.style.removeProperty(GridHeightVar);
      parent.style.setProperty(GridHeightVar, value);
      applied = { parent, value };
    };
    // The page is still taller than the window, and the grid is taller than `GridMinHeight` (so scrolling is unavoidable) - we trim the excess. The slot
    // and tree height is linear in the variable, so one step is usually enough; no more than three steps per measurement.
    const correct = (): void => {
      // Only for a page with one visible table (`host` passed): a stack of many slots scrolls by design.
      if (host === undefined) return;
      const root = document.documentElement;
      // ⚠ Does not depend on whether the grid is mounted: a placeholder slot and a mounted slot reserve the same height (`TableSlotMinHeight`),
      // so the correction is found BEFORE the grid appears and the slot height does not change on mount (`lazyTables.spec.ts`).
      const floor = Math.max(parseFloat(getComputedStyle(root).fontSize) * GridMinRem, (root.clientHeight * GridMinShare) / 100) + SlotChrome;
      for (let step = 0; step < 3; step += 1) {
        const overflow = root.scrollHeight - root.clientHeight;
        const slot = firstSlot();
        if (slot === null) return;
        if (overflow > 0) {
          if (extra >= MaxExtra || slot.getBoundingClientRect().height <= floor + 1) return;
          extra = Math.min(MaxExtra, extra + overflow);
          apply();
          continue;
        }
        // The page does not scroll, but more empty space remains under the content than `TargetSlack` (✎ fx-grid-fill-bottom: the grid
        // must reach the bottom of the window) - we return the excess to the grid. Content - down to the bottom of the page's last block.
        const content = document.getElementById('main-content')?.lastElementChild;
        if (content === null || content === undefined) return;
        const slack = root.clientHeight - content.getBoundingClientRect().bottom - TargetSlack;
        if (slack <= 8 || extra <= -MaxGrow) return;
        extra = Math.max(-MaxGrow, extra - slack);
        apply();
      }
    };
    const measure = (): void => {
      frame = 0;
      apply();
      correct();
    };
    const schedule = (): void => {
      if (frame === 0) frame = window.requestAnimationFrame(measure);
    };
    measure();
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(schedule);
    observer?.observe(document.body);
    // The page height can grow without a change to body (the shell keeps the window height): we also watch the content and the first slot.
    const main = document.getElementById('main-content');
    if (main !== null) observer?.observe(main);
    const first = firstSlot();
    if (first !== null) observer?.observe(first);
    // The header, grid and tree arrive late - repeated measurements after mount.
    const late = [600, 1800, 4000].map((delay) => window.setTimeout(schedule, delay));
    window.addEventListener('resize', schedule);

    return () => {
      if (frame !== 0) window.cancelAnimationFrame(frame);
      late.forEach((timer) => window.clearTimeout(timer));
      observer?.disconnect();
      window.removeEventListener('resize', schedule);
      applied?.parent.style.removeProperty(GridHeightVar);
    };
  }, [firstSlot, enabled, host]);
}
