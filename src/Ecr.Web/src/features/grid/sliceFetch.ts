import { apiFetch } from '@/api/client';
import type { CompactTableSliceDto, RowDto, TableSliceDto } from '@/api/types';

/**
 * ✎ perf-doc93: зріз таблиці для сітки — компактною формою (`GET …/tables/{id}/compact`), розгорнутою тут у той самий
 * `TableSliceDto`, що й `GET …/tables/{id}`. Решта клієнта (кеш `table-slice`, сітка, банер відновлення) формату не бачить.
 *
 * ⚠ Причина: HSE401 (6 430 рядків × 60 колонок) — 9,5 МБ JSON проти 4,4 МБ: код колонки в кожній комірці і
 * `"6.0000000000000000"` замість `"6"`. Розгортання повторює дані, крім хвостових нулів десяткових (те саме число).
 */
export function expandCompactSlice(compact: CompactTableSliceDto): TableSliceDto {
  const columns = compact.cellColumns;
  const rows = compact.rows.map((row): RowDto => {
    const cells: Record<string, unknown> = {};
    const pairs = row.c;
    for (let i = 0; i + 1 < pairs.length; i += 2) {
      const code = columns[Number(pairs[i])];
      if (code !== undefined) cells[code] = pairs[i + 1];
    }

    return {
      rowKey: row.k,
      ordinal: row.o ?? 0,
      rowKind: row.t,
      label: row.l ?? null,
      rowVersion: row.v,
      cells: cells as RowDto['cells'],
      isOrphaned: row.x ?? false,
      style: row.s ?? null,
      defaults: row.d ?? null,
    };
  });

  return { ...compact.slice, rows };
}

/**
 * Зворотне до `expandCompactSlice` — та сама згортка, що на сервері (`CompactTableSliceDto.From`), без нормалізації
 * десяткових. Для стендів і тестів, що підставляють відповідь сервера.
 */
export function compactSlice(slice: TableSliceDto): CompactTableSliceDto {
  const cellColumns: string[] = [];
  const index = new Map<string, number>();
  const rows = slice.rows.map((row) => {
    const c: unknown[] = [];
    for (const [code, value] of Object.entries(row.cells)) {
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
      ...(row.ordinal === 0 ? {} : { o: row.ordinal }),
      ...(row.label == null ? {} : { l: row.label }),
      ...(row.isOrphaned === true ? { x: true } : {}),
      ...(row.style == null ? {} : { s: row.style }),
      ...(row.defaults == null ? {} : { d: row.defaults }),
    };
  });

  return { slice: { ...slice, rows: [] }, cellColumns, rows } as CompactTableSliceDto;
}

/** Чи відповідь — компактна форма (а не повний `TableSliceDto`, як віддають тестові заглушки старого маршруту). */
function isCompact(body: CompactTableSliceDto | TableSliceDto): body is CompactTableSliceDto {
  return 'cellColumns' in body && 'slice' in body;
}

/** Зріз таблиці документа для сітки (компактна форма, розгорнута в `TableSliceDto`). */
export async function fetchTableSlice(documentId: number, tableInstanceId: number): Promise<TableSliceDto> {
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/compact`,
  );

  return isCompact(body) ? expandCompactSlice(body) : body;
}

/** Рядків першого екрана (≈ два екрани сітки `70vh` у щільній темі): решта зрізу ще читається. */
export const HeadRows = 100;

/**
 * ✎ debts-1216-perf: чи перший екран (`rows` рядків) — уже весь зріз таблиці за станом таблиць документа (`GET …/tables/status`,
 * `rowCount` — більше з рядків бази й шаблону). Стану ще немає чи таблиця в ньому не одна (копії) — `false`: як доти.
 */
export function headCoversSlice(
  statuses: readonly { readonly tableDefId: number; readonly rowCount: number }[] | undefined,
  tableDefId: number,
  rows: number = HeadRows,
): boolean {
  if (!Array.isArray(statuses)) return false;
  const own = statuses.filter((status) => status.tableDefId === tableDefId);

  return own.length === 1 && own[0].rowCount <= rows;
}

/** Перший екран зрізу: перші рядки в порядку сітки й скільки рядків у зрізі всього. */
export interface TableSliceHead {
  readonly slice: TableSliceDto;
  readonly totalRows: number;
}

/**
 * ✎ perf-doc93: перші `rows` рядків зрізу (`GET …/compact?rows=N`) — для показу, поки читається весь зріз. HSE401
 * (6 430 рядків): ~0,6 с проти ~2,7 с. ⛔ Лише для ПОКАЗУ: правки, підсумки, пошук, копіювання й вставка працюють зі
 * ЗРІЗОМ ЦІЛКОМ (кеш `table-slice`), не з цим.
 */
export async function fetchTableSliceHead(
  documentId: number,
  tableInstanceId: number,
  rows: number = HeadRows,
): Promise<TableSliceHead> {
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/compact?rows=${String(rows)}`,
  );
  // Повна форма (тестові заглушки старого маршруту) — це весь зріз, як і в `fetchTableSlice`.
  if (!isCompact(body)) return { slice: body, totalRows: body.rows.length };
  const slice = expandCompactSlice(body);

  return { slice, totalRows: body.totalRows ?? slice.rows.length };
}
