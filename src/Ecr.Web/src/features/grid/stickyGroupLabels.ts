import { HeaderGroupLabelClass } from './headerGroups';

/** Label inset from the edges of the cell's visible part, px. */
const LabelGap = 6;
/** Minimum width of the visible part at which the label is still shown, px. */
const MinVisibleLabelWidth = 28;

/**
 * "Sticky" group label: centres the label over the VISIBLE part of the group cell, not over the whole one (a group
 * wider than the scroll window does not lose its label when its first column went past the edge). CSS `sticky`
 * does not work here — `.header-content` has `overflow: hidden`. The label does not leave the cell.
 *
 * @returns function that removes the listeners.
 */
export function attachStickyGroupLabels(grid: HTMLElement): () => void {
  let frame = 0;
  let scroller: Element | null = null;

  const update = (): void => {
    frame = 0;
    const viewport = (scroller ?? grid.querySelector('revogr-viewport-scroll.rgCol'))?.getBoundingClientRect();

    if (viewport === undefined) return;

    for (const label of grid.querySelectorAll<HTMLElement>(`.${HeaderGroupLabelClass}`)) {
      const cell = label.closest('.rgHeaderCell');

      if (cell === null) continue;

      const box = cell.getBoundingClientRect();
      const visibleLeft = Math.max(box.left, viewport.left);
      const visibleRight = Math.min(box.right, viewport.right);
      // The label naturally sits at the cell's centre (`margin: 0 auto`), so the offset is counted from the cell's centre.
      // `scrollWidth` — the full text width regardless of the current `max-width`.
      const full = label.scrollWidth;
      const available = Math.max(0, Math.min(visibleRight - visibleLeft, box.width) - 2 * LabelGap);
      // The visible part is narrower than the minimum — the label is hidden (we don't show a fragment like "eb"); otherwise it is shrunk with "…".
      const hidden = available < MinVisibleLabelWidth;
      const width = Math.min(full, available);
      const maxWidth = hidden || width >= full ? '' : `${Math.floor(width)}px`;
      const wanted = (visibleLeft + visibleRight) / 2 - (box.left + box.right) / 2;
      // The label does not go beyond the group cell.
      const room = Math.max(0, (box.width - Math.min(full, width)) / 2);
      const shift = Math.round(Math.max(-room, Math.min(room, wanted)));
      const value = shift === 0 ? '' : `translateX(${shift}px)`;

      if (label.style.transform !== value) label.style.transform = value;
      if (label.style.maxWidth !== maxWidth) label.style.maxWidth = maxWidth;
      const visibility = hidden ? 'hidden' : '';
      if (label.style.visibility !== visibility) label.style.visibility = visibility;
    }
  };

  const schedule = (): void => {
    if (frame === 0) frame = requestAnimationFrame(update);
  };

  const bind = (): void => {
    const next = grid.querySelector('revogr-viewport-scroll.rgCol');

    if (next === scroller) return;
    scroller?.removeEventListener('scroll', schedule);
    scroller = next;
    scroller?.addEventListener('scroll', schedule, { passive: true });
  };

  // RevoGrid shifts the header AFTER the scroll event (a style transform), so we also listen to `style`;
  // we ignore the labels' own changes (`transform`, `max-width`, `visibility`) to avoid looping.
  const observer = new MutationObserver((records) => {
    const foreign = records.some(
      (record) => record.type === 'childList' || !(record.target instanceof HTMLElement && record.target.classList.contains(HeaderGroupLabelClass)),
    );

    if (!foreign) return;
    bind();
    schedule();
  });

  observer.observe(grid, { childList: true, subtree: true, attributes: true, attributeFilter: ['style'] });
  window.addEventListener('resize', schedule);
  bind();
  schedule();

  return () => {
    observer.disconnect();
    window.removeEventListener('resize', schedule);
    scroller?.removeEventListener('scroll', schedule);
    if (frame !== 0) cancelAnimationFrame(frame);
  };
}
