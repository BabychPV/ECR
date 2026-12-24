import { QueryClient } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import type { CompactRowsPageDto } from '@/api/types';
import type { SliceFrame } from '../pageFetch';
import { storeOpened } from '../pageCache';

/** Synthetic table: `total` rows `r0…`, one numeric column `amount` = row position × `scale`. */
export const At = { tableInstanceId: 7, periodKey: 202601 } as const;

export function frameOf(total: number, pageRows: number, rowsetToken = 't1'): SliceFrame {
  return {
    slice: {
      tableInstanceId: At.tableInstanceId,
      periodKey: At.periodKey,
      columns: [{ id: 1, code: 'amount' }],
      rows: [],
      cellPermissions: {},
      cellConfirmations: {},
    } as unknown as TableSliceDto,
    cellColumns: ['amount'],
    totalRows: total,
    rowsetToken,
    pageRows,
  };
}

export function pageDto(from: number, count: number, total: number, opts: { token?: string; scale?: number; changed?: boolean; keys?: string[] } = {}): CompactRowsPageDto {
  const rows = [];
  for (let i = from; i < Math.min(total, from + count); i += 1) {
    const k = opts.keys?.[i] ?? `r${String(i)}`;
    rows.push({ k, v: `v${String(i)}`, c: [0, String(i * (opts.scale ?? 1))], t: 'Data' });
  }

  // PR 1 contract: the rows as a compact slice of their own (no columns), with their own `cellColumns`.
  const page = {
    slice: { tableInstanceId: At.tableInstanceId, periodKey: At.periodKey, columns: [], rows: [], cellPermissions: {}, cellConfirmations: {} },
    cellColumns: ['amount'],
    rows,
  } as unknown as CompactRowsPageDto['page'];

  return { from, page, totalRows: total, rowsetToken: opts.token ?? 't1', rowsetChanged: opts.changed ?? false };
}

export function client(): QueryClient {
  return new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: Infinity } } });
}

/**
 * A whole table in the paged cache, as the grid's open of a table that fits one page leaves it: frame (length, columns, maps) +
 * page 0 with every row. For tests that used to seed `['table-slice', inst, period]` with a whole slice.
 */
export function seedSlice(c: QueryClient, slice: TableSliceDto, rowsetToken = ''): void {
  const frame: SliceFrame = {
    slice: { ...slice, rows: [] },
    cellColumns: [],
    totalRows: slice.rows.length,
    rowsetToken,
    pageRows: Math.max(1, slice.rows.length),
  };
  storeOpened(c, { tableInstanceId: slice.tableInstanceId, periodKey: slice.periodKey }, frame, { from: 0, rowsetToken, slice });
}
