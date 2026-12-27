import type { RowsLeftOutDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showWarning } from '@/shared/ui/notify';

/** How many rows the message names; the true number stands beside them (as on the server). */
const MaxNamed = 5;

/** What the open message of a table says so far. ⚠ No longer than the message itself: closed, it is forgotten. */
const told = new Map<string, RowsLeftOutDto>();

/**
 * F13: an approved month does not change by itself, so rows added later are not in it. Tells the person who has added them which rows, which
 * months (as far as their role sees them) and what to do. It stays until it is closed: the numbers will differ from what was typed.
 * One message for a table, however many rows are added one by one: its text names all of them so far.
 *
 * @param table The table the rows were added to.
 */
export function tellRowsLeftOut(leftOut: RowsLeftOutDto | null | undefined, table: number): void {
  if (leftOut == null) return;

  const id = `rows-left-out:${String(table)}`;
  const before = told.get(id);
  const all: RowsLeftOutDto =
    before === undefined
      ? leftOut
      : { ...leftOut, rowNames: [...before.rowNames, ...leftOut.rowNames].slice(0, MaxNamed), rows: before.rows + leftOut.rows };
  told.set(id, all);
  showWarning(textOf(all), id, () => told.delete(id));
}

function textOf({ months, hiddenMonths, rowNames, rows: count }: RowsLeftOutDto): string {
  const named = rowNames.join(', ');
  const rows = count > rowNames.length ? t('grid.rowsLeftOutMore', { rows: named, count: count - rowNames.length }) : named;

  return months === null
    ? t('grid.rowsLeftOutHidden', { rows })
    : t(hiddenMonths ? 'grid.rowsLeftOutAndHidden' : 'grid.rowsLeftOut', { months, rows });
}
