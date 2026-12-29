import type { ColumnDto } from '@/api/types';
import { periodNameOf, type PeriodName } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';

/** What the head of a column says when approved months do not have it. */
export interface LateColumnMark {
  /** Short text in the head. */
  readonly text: string;
  /** Why the column is empty there and what to do about it. */
  readonly hint: string;
}

/**
 * fx-common-column-added-mid-year: a column the template got after a month was approved. The page of that month shows it empty; the page
 * of the year shows its value and names the approved months. The server decides which months those are.
 */
export function lateColumnMark(
  column: Pick<ColumnDto, 'addedAfterApprovalOf' | 'isLeftOut'>,
  nameOf: PeriodName = periodNameOf,
): LateColumnMark | null {
  const periods = column.addedAfterApprovalOf ?? [];
  if (periods.length === 0) return null;

  const months = periods.map((period) => nameOf(period)).join(', ');
  return {
    text: column.isLeftOut === true ? t('grid.columnAfterApproval') : t('grid.columnAfterApprovalYear', { months }),
    hint: t('grid.columnAfterApprovalHint', { months }),
  };
}
