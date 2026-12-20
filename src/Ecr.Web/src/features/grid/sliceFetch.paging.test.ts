import { afterEach, describe, expect, it, vi } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import {
  compactSlice,
  fetchTableSliceRest,
  PagedFromRows,
  PageRows,
  type TableSliceHead,
} from './sliceFetch';
import { mergeSlicePages } from './slicePaging';

/**
 * ✎ perf-open (all1217): a paged slice is stitched into the SAME `TableSliceDto` as a whole slice: rows in sequence,
 * per-cell maps - union, paint permission - the same "cell denied" value on every cell (a page
 * summary knows "denied entirely" only within its own bounds). Inconsistent pages - `null` → the whole slice in one request.
 * Mutations: a column denied on one page becomes denied in the whole table (or is lost); do not check
 * duplicate/row count; do not follow the server cursor → red.
 */

const columns = [
  { id: 1, code: 'A' },
  { id: 2, code: 'B' },
] as unknown as TableSliceDto['columns'];

function row(key: string): TableSliceDto['rows'][number] {
  return { rowKey: key, ordinal: 0, rowKind: 'Data', label: null, rowVersion: `v-${key}`, cells: { A: key }, isOrphaned: false, style: null, defaults: null };
}

type Access = NonNullable<TableSliceDto['styleAccess']>;

function page(keys: string[], total: number, extra: Partial<TableSliceDto> = {}): TableSliceHead {
  return {
    totalRows: total,
    slice: {
      tableInstanceId: 7,
      periodKey: 202601,
      columns,
      rows: keys.map(row),
      cellPermissions: Object.fromEntries(keys.map((k) => [`${k}:B`, 'RowReadOnly'])),
      cellConfirmations: {},
      ...extra,
    } as TableSliceDto,
  };
}

function access(partial: Partial<Access>): Access {
  return { canStyle: true, deniedReason: null, styleDeniedRowKeys: [], styleDeniedColumnCodes: [], styleDeniedCells: {}, truncated: false, ...partial };
}

/** The same predicate as in the grid (`userCellStyle.ts`): whether a cell can be painted. */
function canStyle(slice: TableSliceDto, rowKey: string, code: string): boolean {
  const a = slice.styleAccess;
  if (a == null) return false;
  return a.canStyle && !a.styleDeniedRowKeys.includes(rowKey) && !a.styleDeniedColumnCodes.includes(code) && a.styleDeniedCells[`${rowKey}:${code}`] === undefined;
}

describe('mergeSlicePages', () => {
  it('rows in order, per-cell maps united, table description from the first page', () => {
    const merged = mergeSlicePages([page(['r1', 'r2'], 4), page(['r3', 'r4'], 4)]);
    expect(merged?.rows.map((r) => r.rowKey)).toEqual(['r1', 'r2', 'r3', 'r4']);
    expect(merged?.cellPermissions).toEqual({ 'r1:B': 'RowReadOnly', 'r2:B': 'RowReadOnly', 'r3:B': 'RowReadOnly', 'r4:B': 'RowReadOnly' });
    expect(merged?.columns).toBe(columns);
  });

  it('inconsistent pages are rejected: other total, duplicate row, missing rows, other columns', () => {
    expect(mergeSlicePages([page(['r1'], 2), page(['r2'], 3)])).toBeNull();
    expect(mergeSlicePages([page(['r1', 'r2'], 3), page(['r2', 'r3'], 3)])).toBeNull();
    // Duplicate with the correct count: a row is repeated, another is lost.
    expect(mergeSlicePages([page(['r1', 'r2'], 3), page(['r2'], 3)])).toBeNull();
    expect(mergeSlicePages([page(['r1'], 3), page(['r2'], 3)])).toBeNull();
    const other = page(['r2'], 2);
    expect(mergeSlicePages([page(['r1'], 2), { ...other, slice: { ...other.slice, columns: columns.slice(0, 1) } }])).toBeNull();
  });

  it('style access: the same allowed/denied value for every cell as the pages had', () => {
    const p1 = page(['r1', 'r2'], 4, {
      // On page 1 column B is denied entirely (both rows), A - only r1.
      styleAccess: access({ styleDeniedColumnCodes: ['B'], styleDeniedCells: { 'r1:A': 'NoGrant' } }),
    });
    const p2 = page(['r3', 'r4'], 4, {
      // On page 2 row r4 is denied entirely, B is allowed for r3.
      styleAccess: access({ styleDeniedRowKeys: ['r4'] }),
    });
    const merged = mergeSlicePages([p1, p2]);
    expect(merged).not.toBeNull();
    for (const p of [p1, p2]) {
      for (const r of p.slice.rows) {
        for (const code of ['A', 'B']) {
          expect([r.rowKey, code, canStyle(merged!, r.rowKey, code)]).toEqual([r.rowKey, code, canStyle(p.slice, r.rowKey, code)]);
        }
      }
    }
    // A column denied on ONE page is not declared denied for the whole table.
    expect(merged!.styleAccess!.styleDeniedColumnCodes).toEqual([]);
  });

  it('style access: a page without the right denies all its cells; no page with the right — the page reason', () => {
    const p1 = page(['r1'], 2, { styleAccess: access({ canStyle: false, deniedReason: 'DocumentSubmitted' }) });
    const p2 = page(['r2'], 2, { styleAccess: access({ styleDeniedColumnCodes: ['B'] }) });
    const merged = mergeSlicePages([p1, p2])!;
    expect(canStyle(merged, 'r1', 'A')).toBe(false);
    expect(canStyle(merged, 'r2', 'A')).toBe(true);
    expect(canStyle(merged, 'r2', 'B')).toBe(false);

    const none = mergeSlicePages([p1, page(['r2'], 2, { styleAccess: access({ canStyle: false, deniedReason: 'NoGrant' }) })])!;
    expect(none.styleAccess?.canStyle).toBe(false);
    expect(none.styleAccess?.deniedReason).toBe('DocumentSubmitted');
  });
});

describe('fetchTableSliceRest', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  /**
   * Server stub: `?rows=N` - the first N rows; `?cursor=…&limit=N` - N rows after the cursor. The cursor is opaque
   * (`opaque-<position>`, the client only returns it); `shift` - a row "shifted" between requests (pages will not match).
   */
  function serve(total: number, shift = 0): { readonly urls: string[]; inFlightPeak: () => number } {
    const urls: string[] = [];
    let inFlight = 0;
    let peak = 0;
    const all = Array.from({ length: total }, (_, i) => `r${String(i)}`);
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        urls.push(url);
        inFlight += 1;
        peak = Math.max(peak, inFlight);
        await new Promise((resolve) => setTimeout(resolve, 1));
        inFlight -= 1;
        const q = new URL(url, 'http://x').searchParams;
        const cursor = q.get('cursor');
        if (!q.has('rows') && cursor === null) return Response.json(compactSlice(page(all, total).slice));
        const from = cursor === null ? 0 : Number(cursor.replace('opaque-', '')) + shift;
        const size = Number(q.get(cursor === null ? 'rows' : 'limit'));
        const keys = all.slice(from, from + size);
        const end = from + keys.length;
        return Response.json({
          ...compactSlice(page(keys, total).slice),
          totalRows: total,
          nextCursor: end < total ? `opaque-${String(end)}` : null,
        });
      }),
    );
    return { urls, inFlightPeak: () => peak };
  }

  const head = (total: number): TableSliceHead => ({
    ...page(Array.from({ length: 100 }, (_, i) => `r${String(i)}`), total),
    nextCursor: 'opaque-100',
  });

  /**
   * ✎ perf-open (all1217): pages go by the server cursor (`cursor` + `limit`, API convention), not by offset; sequentially,
   * because the next cursor comes only from the previous response. Mutation: do not pass the cursor on (repeat the first) → red.
   */
  it('reads the rest in pages of PageRows following the server cursor, and glues the whole slice', async () => {
    const total = 100 + PagedFromRows;
    const server = serve(total);

    const slice = await fetchTableSliceRest(1, 7, head(total));

    expect(slice.rows).toHaveLength(total);
    expect(slice.rows.map((r) => r.rowKey)).toEqual(Array.from({ length: total }, (_, i) => `r${String(i)}`));
    expect(server.urls).toHaveLength(Math.ceil(PagedFromRows / PageRows));
    expect(server.urls.every((u) => u.includes(`limit=${String(PageRows)}`) && !u.includes('offset'))).toBe(true);
    expect(server.urls[0]).toContain('cursor=opaque-100&');
    expect(server.urls[1]).toContain(`cursor=opaque-${String(100 + PageRows)}&`);
    expect(server.inFlightPeak()).toBe(1);
  });

  /**
   * ✎ perf-open (all1217): a table smaller than `PagedFromRows` rows - the rest in ONE request: pages multiply server work
   * independent of rows (the processor time of opening HSE401 by pages is ~+30%). Mutation: remove the threshold → red.
   */
  it('a table below PagedFromRows — the rest in ONE request, not pages', async () => {
    const total = PagedFromRows - 1;
    const server = serve(total);

    const slice = await fetchTableSliceRest(1, 7, head(total));

    expect(slice.rows).toHaveLength(total);
    expect(server.urls).toHaveLength(1);
    expect(server.urls[0]).toMatch(/\/compact$/);
  });

  it('no cursor from the server — the whole slice in one request', async () => {
    const total = 100 + PagedFromRows;
    const server = serve(total);

    const slice = await fetchTableSliceRest(1, 7, { ...head(total), nextCursor: null });

    expect(slice.rows).toHaveLength(total);
    expect(server.urls).toHaveLength(1);
    expect(server.urls[0]).toMatch(/\/compact$/);
  });

  it('pages that do not agree (a row moved between requests) — the whole slice in one request', async () => {
    const total = 100 + PagedFromRows;
    const server = serve(total, 1);

    const slice = await fetchTableSliceRest(1, 7, head(total));

    expect(slice.rows).toHaveLength(total);
    expect(server.urls.at(-1)).toMatch(/\/compact$/);
  });
});
