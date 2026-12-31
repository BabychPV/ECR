import type { QueryClient } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError, showWarning } from '@/shared/ui/notify';
import { sameColumnValue } from '../cellValue';
import { coerce, type EditSignal } from '../edits';
import { decide } from '../permissions';
import { columnIndexOf } from '../rowIndex';
import type { SeenCell } from '../seenBasis';
import type { SliceAddress } from './pageCache';
import { ensureRows, loadedSliceOf } from './pagedRows';

/**
 * A value typed while the pages were read again and its row is not back yet: the row is read, then the value applied. Deleted meanwhile
 * (or the table is gone): said, with the value - never another round.
 */
export async function applyLate(
  client: QueryClient, documentId: number, at: SliceAddress, edit: { readonly rowKey: string; readonly raw: string }, alive: () => boolean, apply: (table: TableSliceDto) => void,
): Promise<void> {
  try {
    await ensureRows(client, documentId, at, [edit.rowKey]);
    if (!alive()) return;
    const loaded = loadedSliceOf(client, at);
    if (loaded === undefined || !loaded.rows.some((row) => row.rowKey === edit.rowKey)) showWarning(t('grid.editRowGone', { value: edit.raw }));
    else apply(loaded);
  } catch (error) {
    showApiError(error);
  }
}

/**
 * F381: nothing was taken from an editor. When the column it was opened in is gone or closed for editing since (the table was read anew under it),
 * the typed value is said with the name of that column; a value left as it was is no loss.
 */
export function sayColumnGone(table: TableSliceDto, { rowKey, columnCode, raw, seen }: EditSignal & { readonly seen?: SeenCell | undefined }): void {
  if (seen?.column === undefined || seen.rowKey !== rowKey || seen.columnCode !== columnCode) return;
  const now = columnIndexOf(table).get(columnCode);
  if (now !== undefined && decide(table, rowKey, now).editable) return;
  const { dataType, header } = seen.column;
  if (sameColumnValue(dataType, coerce(raw, dataType), seen.shown)) return;

  showWarning(t('grid.typedColumnGone', { value: raw === '' ? t('document.unmatchedRows.emptyValue') : raw, column: header }));
}

/** An undo/redo step over rows whose page has left the cache: they are read first; when they cannot be, the step goes back (`undoStep`). */
export async function stepLate(
  client: QueryClient, documentId: number, at: SliceAddress, rowKeys: readonly string[], alive: () => boolean, apply: (table: TableSliceDto | undefined) => void, undoStep: () => void,
): Promise<void> {
  try {
    await ensureRows(client, documentId, at, rowKeys);
  } catch (error) {
    undoStep();
    showApiError(error);
    return;
  }
  // The grid may have been left meanwhile: nothing is written into a table nobody sees.
  if (alive()) apply(loadedSliceOf(client, at));
}
