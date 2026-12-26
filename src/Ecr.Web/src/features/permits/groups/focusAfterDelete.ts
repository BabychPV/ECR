/**
 * Focus after deleting a group (AU13 P3): the row that opened the drawer vanished, and the drawer's focus return fell onto BODY.
 * The target is the neighbouring row (next, otherwise previous), for an empty list — the page heading.
 *
 * ⚠ It is not set immediately: the drawer is still closing (returning focus to the row), and the list is being re-read (the row disappears
 * later). We wait until the deleted group's row is gone from the DOM, and take focus only when it is nowhere (BODY),
 * on the deleted row or in the closing drawer — focus the person has already moved somewhere is left alone.
 */
const Page = '[data-groups-page]';
const Budget = 3000;

/** The row of a group in the list; `null` - it is not there. */
export function rowOf(code: string): HTMLElement | null {
  return document.querySelector<HTMLElement>(`${Page} tr[data-row-key="${CSS.escape(code)}"]`);
}

/** Code of the neighbouring row (next, otherwise previous) - taken BEFORE deletion, while the row is still in the list. */
export function neighbourOf(code: string): string | null {
  const rows = [...document.querySelectorAll<HTMLElement>(`${Page} tr[data-row-key]`)];
  const index = rows.findIndex((row) => row.getAttribute('data-row-key') === code);
  if (index < 0) return null;
  const next = rows[index + 1] ?? rows[index - 1];

  return next?.getAttribute('data-row-key') ?? null;
}

function stray(deleted: HTMLElement | null): boolean {
  const active = document.activeElement;
  if (active === null || active === document.body) return true;
  if (deleted !== null && (active === deleted || !active.isConnected)) return true;

  return active.closest('[role="dialog"]') !== null;
}

/** After deleting group `code` sets focus on the `neighbour` row or on the page heading. */
export function focusAfterDelete(code: string, neighbour: string | null): void {
  const started = Date.now();
  const deleted = rowOf(code);

  const tick = (): void => {
    const gone = rowOf(code) === null;
    const drawerOpen = document.querySelector('[role="dialog"]') !== null;
    if ((!gone || drawerOpen) && Date.now() - started < Budget) {
      window.setTimeout(tick, 50);

      return;
    }
    if (!stray(deleted)) return;

    const row = neighbour === null ? null : rowOf(neighbour);
    if (row !== null) {
      row.focus();

      return;
    }
    const heading = document.querySelector<HTMLElement>(`${Page} h1`);
    if (heading === null) return;
    if (!heading.hasAttribute('tabindex')) heading.setAttribute('tabindex', '-1');
    heading.focus();
  };

  window.setTimeout(tick, 0);
}
