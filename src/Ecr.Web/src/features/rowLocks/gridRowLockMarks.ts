import type { CellProps, CellTemplate, ColumnRegular } from '@revolist/revogrid';
import type { RowLockDto } from '@/features/documents/rowLocks/api';
import { lockHint } from './rowLockModel';
import './rowLocks.css';

/**
 * ✎ B139 (B75): a «row locked» badge in the first grid column — over the columns assembled by `gridColumns`
 * (the same technique as `withPermitMarks`: the grid code is untouched).
 *
 * - the badge is a separate element at the START of the cell (not `::before`/`::after`: those are already taken by cell states in
 *   `shared/theme/cell-states.css`), with the accessible name «Locked by X until DD.MM.YYYY»;
 * - the cell gets `data-row-lock` and the same explanation in `title` (appended to the existing one).
 *
 * ⛔ Display only. Whether a cell of a locked row may be edited is decided by the server (`cellPermissions`, reason
 * `RowLocked`): the lock owner keeps editing, the rest cannot.
 *
 * ⚠ With no locks and for a column it does not concern, the SAME objects are returned — RevoGrid sees no changes.
 */
export function withRowLockMarks(
  columns: readonly ColumnRegular[],
  locksByRow: ReadonlyMap<string, RowLockDto>,
  rowKeyOf: (model: unknown) => string,
): ColumnRegular[] {
  if (locksByRow.size === 0 || columns.length === 0) return columns as ColumnRegular[];

  return columns.map((column, index) => {
    if (index !== 0) return column;

    const original = column.cellTemplate;
    const originalProps = column.cellProperties;

    const cellTemplate: CellTemplate = (h, props, extra) => {
      const base =
        original === undefined ? (props.value === null || props.value === undefined ? '' : String(props.value)) : original(h, props, extra);
      const lock = locksByRow.get(rowKeyOf(props.model));
      if (lock === undefined) return base;

      const hint = lockHint(lock);

      return h('span', { class: 'ecr-row-lock' }, [
        h('span', { class: 'ecr-row-lock-glyph', role: 'img', 'aria-label': hint, title: hint, 'data-row-lock-badge': String(lock.id) }),
        h('span', { class: 'ecr-row-lock-value' }, [base as ReturnType<typeof h>]),
      ]);
    };

    const cellProperties = (props: Parameters<NonNullable<ColumnRegular['cellProperties']>>[0]): CellProps => {
      const own = (originalProps?.(props) ?? {}) as CellProps;
      const lock = locksByRow.get(rowKeyOf(props.model));
      if (lock === undefined) return own;

      const hint = lockHint(lock);
      const title = typeof own['title'] === 'string' && own['title'].length > 0 ? `${own['title']}\n${hint}` : hint;

      return { ...own, title, 'data-row-lock': String(lock.id) } as CellProps;
    };

    return { ...column, cellTemplate, cellProperties };
  });
}
