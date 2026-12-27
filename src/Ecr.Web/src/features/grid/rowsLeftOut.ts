import type { RowsLeftOutDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showWarning } from '@/shared/ui/notify';

/**
 * F13: an approved month does not change by itself, so rows added later are not in it. Tells the person who has added them which rows, which
 * months (as far as their role sees them) and what to do. It stays until it is closed: the numbers will differ from what was typed.
 */
export function tellRowsLeftOut(leftOut: RowsLeftOutDto | null | undefined): void {
  if (leftOut == null) return;

  const named = leftOut.rowNames.join(', ');
  const more = leftOut.rows - leftOut.rowNames.length;
  const rows = more > 0 ? t('grid.rowsLeftOutMore', { rows: named, count: more }) : named;
  const text =
    leftOut.months === null
      ? t('grid.rowsLeftOutHidden', { rows })
      : t(leftOut.hiddenMonths ? 'grid.rowsLeftOutAndHidden' : 'grid.rowsLeftOut', { months: leftOut.months, rows });
  showWarning(text, `rows-left-out:${text}`);
}
