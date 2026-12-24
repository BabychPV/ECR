import type { QueryClient } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { showApiError, showWarning } from '@/shared/ui/notify';
import type { SliceAddress } from './pageCache';
import { askRows, settledRead, storeKeyed } from './byKeys';

/**
 * A jump to a row that is not loaded: its place in the table (`from` of a read by one key), and the row itself with it. A row that is no
 * longer there is said, never a jump that does nothing. `long` - `false`: every row is here already, so there is nothing to ask.
 */
export async function locateRow(client: QueryClient, documentId: number, at: SliceAddress, rowKey: string, long: boolean): Promise<number | null> {
  try {
    const dto = long ? await settledRead(client, at, () => askRows(documentId, at, [rowKey])) : null;
    if (dto !== null && dto.from !== null) {
      storeKeyed(client, at, dto);

      return dto.from;
    }
    showWarning(t('grid.jumpRowGone'));
  } catch (error) {
    showApiError(error);
  }

  return null;
}
