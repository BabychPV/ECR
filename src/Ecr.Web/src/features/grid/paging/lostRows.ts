import type { QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { LostReferenceRowsDto, TableSliceDto } from '@/api/types';
import { settledRead } from './byKeys';
import { syncFrame, type SliceAddress } from './pageCache';
import { notedRows, pageOf } from './pageFetch';
import { isPlaceholderRow } from './pagedSource';

/** A long table with the rows of a lost reference in it, loaded or not, and how many such rows the whole table has. */
export interface KnownRows {
  readonly slice: TableSliceDto;
  readonly total: number;
  /** The last read failed: rows that are not loaded are not checked. */
  readonly unread?: boolean;
}

/**
 * The rows with a lost reference of the WHOLE table: the list of problems must not depend on how far the reader has scrolled. Only for
 * what is said about the table: ⛔ the rows never reach the grid or the page cache. The answer is a function of the loaded slice, because
 * a loaded row is the truth (it may have been corrected here) and fills its own place.
 */
export async function readLostRows(client: QueryClient, documentId: number, at: SliceAddress, signal: AbortSignal): Promise<{ readonly known: (slice: TableSliceDto) => KnownRows }> {
  let positions: readonly number[] = [];
  let total = 0;
  const dto = await settledRead(client, at, () => notedRows(async () => {
    const lost = await apiFetch<LostReferenceRowsDto>(`/api/v1/documents/${String(documentId)}/tables/${String(at.tableInstanceId)}/rows/lost-references`, { signal });
    ({ positions, total } = lost);

    return lost.page;
  }));
  const frame = syncFrame(client, at, dto);
  if (frame === undefined || total === 0) return { known: (slice) => ({ slice, total: 0 }) };
  const page = pageOf(frame, dto).slice;

  return {
    known: (slice) => {
      const rows = [...slice.rows];
      const added = new Set<string>();
      let corrected = 0;
      page.rows.forEach((row, i) => {
        const place = positions[i] ?? -1;
        const shown = rows[place];
        if (isPlaceholderRow(shown)) {
          rows[place] = row;
          added.add(row.rowKey);
        } else if (shown?.rowKey === row.rowKey && shown.isOrphaned !== true) corrected += 1;
      });
      const locks = Object.entries(page.cellPermissions).filter(([key]) => added.has(key.slice(0, key.indexOf(':'))));

      return { slice: added.size === 0 ? slice : { ...slice, rows, cellPermissions: { ...slice.cellPermissions, ...Object.fromEntries(locks) } }, total: total - corrected };
    },
  };
}
