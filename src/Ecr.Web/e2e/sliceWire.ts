/**
 * ✎ perf-doc93: сітка документа читає зріз компактною формою (`GET …/tables/{id}/compact`, `CompactTableSliceDto`).
 * Специфікаціям, що слухають або підміняють відповідь зрізу, потрібні адреса й розгортання в звичну форму
 * (`TableSliceDto`) — тут, в одному місці (той самий алгоритм, що `src/features/grid/sliceFetch.ts`).
 */

/** Шлях запиту зрізу таблиці документа — і стара форма, і компактна (`…/compact`). */
export const SlicePath = /^\/api\/v1\/documents\/\d+\/tables\/\d+(\/compact)?$/;

/** Те саме для `page.route` з відомим документом: група 1 — id екземпляра таблиці. */
export function slicePathOf(documentId: number | string): RegExp {
  return new RegExp(`/api/v1/documents/${String(documentId)}/tables/(\\d+)(/compact)?(\\?.*)?$`);
}

interface CompactRow {
  k: string;
  v: string;
  c: unknown[];
  o?: number;
  t: string;
  l?: string | null;
  x?: boolean;
  s?: unknown;
  d?: Record<string, string> | null;
}

interface CompactBody {
  slice: Record<string, unknown>;
  cellColumns: string[];
  rows: CompactRow[];
}

function isCompact(body: unknown): body is CompactBody {
  return typeof body === 'object' && body !== null && 'cellColumns' in body && 'slice' in body;
}

/** Тіло відповіді зрізу у звичній формі (`TableSliceDto`), хоч би яким маршрутом воно прийшло. */
export function sliceBody<T>(body: unknown): T {
  if (!isCompact(body)) return body as T;

  const rows = body.rows.map((row) => {
    const cells: Record<string, unknown> = {};
    for (let i = 0; i + 1 < row.c.length; i += 2) {
      const code = body.cellColumns[Number(row.c[i])];
      if (code !== undefined) cells[code] = row.c[i + 1];
    }

    return {
      rowKey: row.k,
      ordinal: row.o ?? 0,
      rowKind: row.t,
      label: row.l ?? null,
      rowVersion: row.v,
      cells,
      isOrphaned: row.x ?? false,
      style: row.s ?? null,
      defaults: row.d ?? null,
    };
  });

  return { ...body.slice, rows } as T;
}

/** Зворотне: звичну форму — у ту, якою прийшов оригінал (для `route.fulfill` після підміни). */
export function asWire(original: unknown, slice: { rows: Record<string, unknown>[] } & Record<string, unknown>): unknown {
  if (!isCompact(original)) return slice;

  const cellColumns: string[] = [];
  const index = new Map<string, number>();
  const rows = slice.rows.map((row) => {
    const c: unknown[] = [];
    for (const [code, value] of Object.entries(row.cells as Record<string, unknown>)) {
      let at = index.get(code);
      if (at === undefined) {
        at = cellColumns.length;
        index.set(code, at);
        cellColumns.push(code);
      }
      c.push(at, value);
    }

    return {
      k: row.rowKey,
      v: row.rowVersion,
      c,
      t: row.rowKind,
      o: row.ordinal,
      l: row.label,
      x: row.isOrphaned === true ? true : undefined,
      s: row.style ?? undefined,
      d: row.defaults ?? undefined,
    };
  });

  // A long table is opened by its first rows (`…/compact?rows=`): the total, the token of the row set and the page size of the original stay.
  const labelled = rows.some((row) => typeof row.l === 'string' && row.l !== '');

  return {
    ...original,
    ...(labelled && 'hasRowLabels' in original ? { hasRowLabels: true } : {}),
    slice: { ...slice, rows: [] },
    cellColumns,
    rows,
  };
}
