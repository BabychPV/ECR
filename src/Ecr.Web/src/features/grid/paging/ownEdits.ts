import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { ColumnDto, PatchCellsRequest, RowDto, TableSliceDto } from '@/api/types';
import type { SliceAddress } from './pageCache';
import type { SliceFrame } from './pageFetch';

/** An own saved cell of a table longer than one page: the row before and after its PATCH (the row version is the new one). */
export interface OwnEdit {
  readonly column: ColumnDto;
  readonly before: RowDto;
  readonly after: RowDto;
}

/**
 * Own saved edits the server totals may not contain yet (`pagedTotals.ts` turns them into deltas and drops those at or below the
 * watermark). In the grid chunk, because a save must be noted also before that chunk is there. ⛔ Only the cells the user ENTERED (the
 * request's own): a recalculated column has no row version of its own and comes with the re-read after the recalculation.
 */
const byClient = new WeakMap<QueryClient, Map<string, OwnEdit[] | null>>();

const idOf = (at: SliceAddress): string => `${String(at.tableInstanceId)}:${String(at.periodKey)}`;

/**
 * No totals are there to add them to (refused, the grid is gone): the edits leave and new ones are not collected - they keep two rows
 * each - until totals are asked again. Those read the saved values themselves.
 */
export function stopOwnEdits(client: QueryClient, at: SliceAddress): void {
  byClient.get(client)?.set(idOf(at), null);
}

/** Totals are asked: edits saved from now on are collected. */
export function collectOwnEdits(client: QueryClient, at: SliceAddress): void {
  const tables = byClient.get(client);
  if (tables?.get(idOf(at)) === null) tables.delete(idOf(at));
}

export function ownEditsOf(client: QueryClient, at: SliceAddress): OwnEdit[] {
  let tables = byClient.get(client);
  if (tables === undefined) byClient.set(client, (tables = new Map()));
  const id = idOf(at);
  let edits = tables.get(id);
  if (edits === null) return [];
  if (edits === undefined) tables.set(id, (edits = []));

  return edits;
}

/** Notes the cells of `request` that `next` (a page after the PATCH) changed against `slice`; `noted` - cells other pages gave already. */
export function noteOwnEdits(client: QueryClient, at: SliceAddress, request: PatchCellsRequest, slice: TableSliceDto, next: TableSliceDto, noted: Set<string>): void {
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(at.tableInstanceId, at.periodKey));
  if (frame === undefined || frame.totalRows <= frame.pageRows) return;
  const edits = ownEditsOf(client, at);
  for (const patched of request.rows) {
    const index = slice.rows.findIndex((row) => row.rowKey === patched.rowKey);
    const before = slice.rows[index];
    const after = next.rows[index];
    if (before === undefined || after === undefined || before.rowVersion === after.rowVersion) continue;
    for (const cell of patched.cells) {
      const id = `${patched.rowKey}:${cell.columnCode}`;
      const column = slice.columns.find((candidate) => candidate.code === cell.columnCode);
      if (column === undefined || noted.has(id)) continue;
      noted.add(id);
      edits.push({ column, before, after });
    }
  }
}
