import { QueryClient } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import type { CompactRowsPageDto, SliceFrame } from '../pageFetch';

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

  return { from, rows: rows as CompactRowsPageDto['rows'], totalRows: total, rowsetToken: opts.token ?? 't1', rowsetChanged: opts.changed ?? false };
}

export function client(): QueryClient {
  return new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: Infinity } } });
}
