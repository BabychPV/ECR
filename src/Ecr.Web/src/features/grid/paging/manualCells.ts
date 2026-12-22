import type { QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { ManualIndex } from '../manualIndex';
import type { SliceAddress } from './pageCache';

export type ManualCellsDto = components['schemas']['ManualCellsDto'];
type ManualCellRef = ManualIndex['cells'][number];
/** Where the reader stands among the manual cells: the last cell a step went to. */
export type ManualCell = ManualCellRef & { readonly index: number; readonly position?: number };

/** Lazy: the counter of a long table is read when the «View» menu opens or the filter is on. */
export function readManualCells(documentId: number, at: SliceAddress, signal: AbortSignal | null, step: -1 | 0 | 1 = 0, from: ManualCell | null = null): Promise<ManualCellsDto> {
  const query = new URLSearchParams({ step: String(step) });
  if (from !== null) {
    query.set('rowKey', from.rowKey);
    query.set('columnCode', from.columnCode);
    query.set('index', String(from.index));
  }

  return apiFetch<ManualCellsDto>(`/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}/manual-cells?${query.toString()}`, { signal });
}

/**
 * One ‹ › step of a long table: the server finds the cell from the place the reader stands on, so a set that changed meanwhile gives the
 * nearest cell; the counter takes the new count (and an active filter its rows, `useServerQuery`) from the same answer.
 */
export async function stepManual(client: QueryClient, documentId: number, at: SliceAddress, step: -1 | 1, from: ManualCell | null): Promise<ManualCell | null> {
  const dto = await readManualCells(documentId, at, null, step, from);
  client.setQueryData<ManualCellsDto>(queryKeys.slices.manual(at.tableInstanceId, at.periodKey), { ...dto, cell: null });

  return dto.cell ?? null;
}

/** The same step in a table of one page: its cells are all here. */
export function stepLocal(cells: readonly ManualCellRef[], step: -1 | 1, from: ManualCell | null): ManualCell | null {
  const index = (((from === null ? (step < 0 ? 0 : -1) : from.index) + step) % cells.length + cells.length) % cells.length;
  const cell = cells[index];

  return cell === undefined ? null : { ...cell, index };
}
