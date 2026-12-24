import type { QueryClient } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError, showWarning } from '@/shared/ui/notify';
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
