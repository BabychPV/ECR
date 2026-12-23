import type { SplitCellValue } from './splitModel';
import { shortDecimal, wireDecimal } from './splitModel';

/**
 * fx-permit-split-lost-update: the parts of a month are saved as a whole, so a dialog remembers what it showed when the
 * person began to type. Other parts in the history since then are somebody else's: they are shown next to the typed ones and
 * the person chooses. Nothing typed is dropped and nothing saved is overwritten without that choice.
 */
export interface SeenCell {
  /** The cell as the dialog showed it; `null` — the server listed no value. */
  readonly cell: SplitCellValue | null;
  /** The raw month value of the grid (`expected` of the save); `null` — the slice was not loaded then. */
  readonly total: { readonly value: unknown } | null;
}

/**
 * What is on screen now. The month value comes from the history together with the parts, not from the grid: the two are read by
 * different requests, and after a conflict the grid's one may arrive later - «Keep mine» would send the old value again and be
 * refused again. The grid's value is taken only for a cell the history does not list.
 */
export function seenNow(cell: SplitCellValue | null, raw: SeenCell['total']): SeenCell {
  return { cell, total: cell === null ? raw : { value: cell.total ?? null } };
}

function text(value: unknown): string | null {
  return shortDecimal(wireDecimal(value));
}

/** The stored parts A, B, … of a cell as canonical text; a part that is not entered is `null`. */
export function storedParts(cell: SplitCellValue | null, count: number): readonly (string | null)[] {
  return Array.from({ length: count }, (_, index) => text(cell?.parts[index]));
}

/** Whether somebody has saved other parts, or another value of a month that is not split, since the dialog showed them. */
export function changedSince(seen: SplitCellValue | null, now: SplitCellValue | null, count: number): boolean {
  const before = storedParts(seen, count);

  return storedParts(now, count).some((part, index) => part !== before[index]) || text(seen?.total) !== text(now?.total);
}
