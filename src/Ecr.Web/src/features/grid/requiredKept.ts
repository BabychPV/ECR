import type { TableSliceDto } from '@/api/types';
import { rowDisplayName } from '@/features/permits/history/rowName';
import { t } from '@/shared/i18n';
import type { usePendingRejections } from './pendingStore';
import { SaveErrorReasonsLimit, type RejectedCellReason } from './saveErrors';

type Rejections = ReturnType<typeof usePendingRejections>;
type Cell = Pick<RejectedCellReason, 'rowKey' | 'columnCode'>;

const blank = (value: unknown): boolean =>
  value === null || value === undefined || (typeof value === 'string' && value.trim() === '');

export const isAmong = (cells: readonly Cell[], cell: Cell): boolean =>
  cells.some((one) => one.rowKey === cell.rowKey && one.columnCode === cell.columnCode);

/**
 * fx-clear-required-cell: refused cells of required columns that were cleared while a value is saved. The saved value is still
 * in the slice, so it can be restored by dropping the edit. Only the check of the required value counts: for an approved month, a
 * missing right or a conflict the advice «type a new one» would lead to the next refusal and hide the real reason.
 */
export function clearedRequired(slice: TableSliceDto | undefined, rejections: Rejections): readonly Cell[] {
  if (slice === undefined || rejections.size === 0) return [];

  const required = new Set(slice.columns.filter((column) => column.isRequired).map((column) => column.code));

  return [...rejections.values()]
    .filter(
      ({ edit, requiredValue }) =>
        requiredValue === true &&
        required.has(edit.columnCode) &&
        (edit.isEmpty || blank(edit.value)) &&
        !blank(slice.rows.find((row) => row.rowKey === edit.rowKey)?.cells[edit.columnCode]),
    )
    .map(({ edit }) => ({ rowKey: edit.rowKey, columnCode: edit.columnCode }));
}

/** One message for all these cells: which, that nothing was lost, and what to do. */
export function requiredKeptText(slice: TableSliceDto | undefined, cells: readonly Cell[]): string {
  const header = (cell: Cell): string => slice?.columns.find((column) => column.code === cell.columnCode)?.header ?? cell.columnCode;
  const row = (cell: Cell): string => rowDisplayName(slice, cell.rowKey);
  const [first] = cells;
  if (first === undefined) return '';
  if (cells.length === 1) return t('grid.requiredKept.single', { column: header(first), row: row(first) });

  const named = cells.slice(0, SaveErrorReasonsLimit).map((cell) => `${header(cell)} · ${row(cell)}`);
  if (cells.length > SaveErrorReasonsLimit) named.push('…');

  return t('grid.requiredKept.several', { count: cells.length, cells: named.join('; ') });
}

export const restoreLabel = (count: number): string =>
  count === 1 ? t('grid.requiredKept.restore') : t('grid.requiredKept.restoreAll', { count });
