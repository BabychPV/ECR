import { afterEach, describe, expect, it, vi } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import {
  compactSlice,
  fetchTableSliceRest,
  mergeSlicePages,
  PageConcurrency,
  PagedFromRows,
  PageRows,
  type TableSliceHead,
} from './sliceFetch';

/**
 * ✎ perf-open (all1217): зріз сторінками склеюється в ТОЙ САМИЙ `TableSliceDto`, що й зріз цілком: рядки підряд,
 * покоміркові мапи — об'єднання, право фарбування — те саме значення «комірка заборонена» на кожній комірці (зведення
 * сторінки знає «заборонено цілком» лише у своїх межах). Неузгоджені сторінки — `null` → зріз цілком одним запитом.
 * Мутації: колонка, заборонена на одній сторінці, стає забороненою в усій таблиці (або губиться); не перевіряти
 * дубль/кількість рядків; не обмежувати паралельність → червоне.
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

/** Той самий предикат, що й у сітці (`userCellStyle.ts`): чи можна фарбувати комірку. */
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
    // Дубль при правильній кількості: рядок повторено, інший загублено.
    expect(mergeSlicePages([page(['r1', 'r2'], 3), page(['r2'], 3)])).toBeNull();
    expect(mergeSlicePages([page(['r1'], 3), page(['r2'], 3)])).toBeNull();
    const other = page(['r2'], 2);
    expect(mergeSlicePages([page(['r1'], 2), { ...other, slice: { ...other.slice, columns: columns.slice(0, 1) } }])).toBeNull();
  });

  it('style access: the same allowed/denied value for every cell as the pages had', () => {
    const p1 = page(['r1', 'r2'], 4, {
      // На сторінці 1 колонка B заборонена цілком (обидва рядки), A — лише r1.
      styleAccess: access({ styleDeniedColumnCodes: ['B'], styleDeniedCells: { 'r1:A': 'NoGrant' } }),
    });
    const p2 = page(['r3', 'r4'], 4, {
      // На сторінці 2 рядок r4 заборонений цілком, B дозволена для r3.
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
    // Колонку, заборонену на ОДНІЙ сторінці, не оголошено забороненою для всієї таблиці.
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

  function serve(total: number, shift = 0): { readonly urls: string[]; peak: () => number } {
    const urls: string[] = [];
    let inFlight = 0;
    let peak = 0;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        urls.push(url);
        inFlight += 1;
        peak = Math.max(peak, inFlight);
        await new Promise((resolve) => setTimeout(resolve, 5));
        inFlight -= 1;
        const q = new URL(url, 'http://x').searchParams;
        const all = Array.from({ length: total }, (_, i) => `r${String(i)}`);
        if (!q.has('rows')) return Response.json(compactSlice(page(all, total).slice));
        const offset = Number(q.get('offset') ?? '0') + shift;
        const keys = all.slice(offset, offset + Number(q.get('rows')));
        return Response.json({ ...compactSlice(page(keys, total).slice), totalRows: total });
      }),
    );
    return { urls, peak: () => peak };
  }

  it('reads the rest in pages of PageRows, at most PageConcurrency at once, and glues the whole slice', async () => {
    const total = 100 + PagedFromRows;
    const server = serve(total);
    const first = page(Array.from({ length: 100 }, (_, i) => `r${String(i)}`), total);

    const slice = await fetchTableSliceRest(1, 7, first);

    expect(slice.rows).toHaveLength(total);
    expect(slice.rows.map((r) => r.rowKey)).toEqual(Array.from({ length: total }, (_, i) => `r${String(i)}`));
    expect(server.urls).toHaveLength(Math.ceil(PagedFromRows / PageRows));
    expect(server.urls.length).toBeGreaterThan(PageConcurrency);
    expect(server.urls.every((u) => u.includes(`rows=${String(PageRows)}`))).toBe(true);
    expect(server.urls[0]).toContain('offset=100&');
    expect(server.peak()).toBe(PageConcurrency);
  });

  /**
   * ✎ perf-open (all1217): таблиця менше `PagedFromRows` рядків — решта ОДНИМ запитом: сторінки множать незалежну від
   * рядків роботу сервера (процесорний час відкриття HSE401 сторінками ~+30 %). Мутація: прибрати поріг → червоне.
   */
  it('a table below PagedFromRows — the rest in ONE request, not pages', async () => {
    const total = PagedFromRows - 1;
    const server = serve(total);
    const first = page(Array.from({ length: 100 }, (_, i) => `r${String(i)}`), total);

    const slice = await fetchTableSliceRest(1, 7, first);

    expect(slice.rows).toHaveLength(total);
    expect(server.urls).toHaveLength(1);
    expect(server.urls[0]).toMatch(/\/compact$/);
  });

  it('pages that do not agree (a row moved between requests) — the whole slice in one request', async () => {
    const total = 100 + PagedFromRows;
    const server = serve(total, 1);
    const first = page(Array.from({ length: 100 }, (_, i) => `r${String(i)}`), total);

    const slice = await fetchTableSliceRest(1, 7, first);

    expect(slice.rows).toHaveLength(total);
    expect(server.urls.at(-1)).toMatch(/\/compact$/);
  });
});
