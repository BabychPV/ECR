import { describe, expect, it } from 'vitest';
import { QueryClient } from '@tanstack/react-query';
import type { DocumentTableDto, TableSliceDto } from '@/api/types';
import { seedSlice } from '@/features/grid/paging/__tests__/paging.fixtures';
import { namesFrom } from '../useDocumentIssues';

/**
 * ✎ fx-live-leftovers AC-3 (integ-row-label-messages AC-2): «Where exactly» називає рядок і номером, і назвою —
 * «Row 1 (назва)», а не лише «Row 1» чи лише назвою. Ключ рядка (GUID) не показується ніколи.
 */
const Period = 202601;
const Guid = 'adc95dc2bdb84fa0bce2d80e0defc581';

function names(rows: { rowKey: string; label: string | null }[]) {
  const queryClient = new QueryClient();
  // Paging: the rows the grid has loaded (frame + page), not a whole-slice entry.
  seedSlice(queryClient, { tableInstanceId: 7, periodKey: Period, columns: [], rows, cellPermissions: {}, cellConfirmations: {} } as unknown as TableSliceDto);

  return namesFrom(queryClient, Period, new Map(), [{ tableInstanceId: 7, tableDefId: 70 } as unknown as DocumentTableDto]);
}

describe('namesFrom.rowName', () => {
  it('рядок із назвою — «row N (назва)»', () => {
    const named = names([{ rowKey: 'A', label: null }, { rowKey: Guid, label: 'B12 diesel generator DG-1' }]);

    expect(named.rowName(7, Guid, null)).toBe('⟦permits.history.rowPosition (n=2)⟧ (B12 diesel generator DG-1)');
    expect(named.rowName(7, Guid, null)).not.toContain(Guid);
  });

  it('рядок без назви — лише «row N», без сирого ключа', () => {
    const named = names([{ rowKey: Guid, label: null }]);

    expect(named.rowName(7, Guid, null)).toBe('⟦permits.history.rowPosition (n=1)⟧');
  });

  it('зрізу немає, номер знає сервер — «row N»; нічого не знаємо — не ключ', () => {
    const named = names([]);

    expect(named.rowName(7, Guid, 3)).toBe('⟦permits.history.rowPosition (n=3)⟧');
    expect(named.rowName(7, Guid, null)).not.toContain(Guid);
  });
});
