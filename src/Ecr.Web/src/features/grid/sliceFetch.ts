import { apiFetch } from '@/api/client';
import type { CompactTableSliceDto, RowDto, TableSliceDto } from '@/api/types';

/**
 * ✎ perf-doc93: the table slice for the grid - in compact form (`GET …/tables/{id}/compact`), expanded here into the same
 * `TableSliceDto` as `GET …/tables/{id}`. The rest of the client (the `table-slice` cache, the grid, the restore banner) does not see the format.
 *
 * ⚠ Reason: HSE401 (6 430 rows x 60 columns) - 9.5 MB of JSON versus 4.4 MB: the column code in every cell and
 * `"6.0000000000000000"` instead of `"6"`. Expansion repeats the data except for trailing zeros of decimals (the same number).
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
      ...(row.p == null ? {} : { parentRowKey: row.p }),
      ...(row.u == null ? {} : { unitId: row.u }),
      ...(row.a === true ? { addedAfterApproval: true } : {}),
    };
  });

  const { permissions, formats } = compact;
  if (permissions == null && formats == null) return { ...compact.slice, rows };

  return {
    ...compact.slice,
    rows,
    cellPermissions: ungroup(compact, permissions, compact.slice.cellPermissions),
    ...(formats == null ? {} : { cellFormats: ungroup(compact, formats, compact.slice.cellFormats ?? undefined) }),
  };
}

/** A group of cells in the compact map: column `c` x value `v` -> row indexes `r`. */
interface CellGroups<T> {
  values: readonly T[];
  groups: readonly { c: number; v: number; r: readonly number[] }[];
}

/**
 * ✎ D3 (all1217): the server sends cell permissions and formats in groups (`CompactTableSliceDto.Permissions/Formats`) - here they
 * become the same "row:column" map as in the full slice; keys outside the groups (`rest`) stay as they were.
 * Only the transfer form: `decide`/`userCellStyle` read the map as before.
 */
function ungroup<T>(
  compact: CompactTableSliceDto,
  map: CellGroups<T> | null | undefined,
  rest: Readonly<Record<string, T>> | undefined,
): Record<string, T> {
  const out: Record<string, T> = { ...rest };
  if (map == null) return out;
  for (const group of map.groups) {
    const code = compact.cellColumns[group.c];
    const value = map.values[group.v];
    // ⛔ Do not stay silent: a lost denial group would make a cell look editable. A broken response is a request error.
    if (code === undefined || value === undefined) throw new Error(`compact slice: group ${group.c}/${group.v} out of range`);
    for (const at of group.r) {
      const row = compact.rows[at];
      if (row === undefined) throw new Error(`compact slice: row ${at} out of range`);
      out[`${row.k}:${code}`] = value;
    }
  }

  return out;
}

/**
 * The inverse of `expandCompactSlice` - the same folding as on the server (`CompactTableSliceDto.From`), without normalizing
 * decimals. For stands and tests that substitute the server response.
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
      ...(row.parentRowKey == null ? {} : { p: row.parentRowKey }),
      ...(row.unitId == null ? {} : { u: row.unitId }),
      ...(row.addedAfterApproval === true ? { a: true } : {}),
    };
  });

  return { slice: { ...slice, rows: [] }, cellColumns, rows } as CompactTableSliceDto;
}

/** Whether the response is the compact form (and not the full `TableSliceDto`, as test stubs of the old route return). */
export function isCompact(body: CompactTableSliceDto | TableSliceDto): body is CompactTableSliceDto {
  return 'cellColumns' in body && 'slice' in body;
}

/** Document table slice for the grid (compact form, expanded into `TableSliceDto`). */
export async function fetchTableSlice(documentId: number, tableInstanceId: number): Promise<TableSliceDto> {
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/compact`,
  );

  return isCompact(body) ? expandCompactSlice(body) : body;
}

/** Rows of the first screen (≈ two screens of a `70vh` grid in the dense theme): the rest of the slice is still being read. */
export const HeadRows = 100;

/**
 * ✎ debts-1216-perf: whether the first screen (`rows` rows) is already the whole table slice according to the document tables state (`GET …/tables/status`,
 * `rowCount` - more of the database and template rows). No state yet or the table is not the only one in it (copies) - `false`: as before.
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

/**
 * The first screen (page) of the slice: rows in grid order, how many rows the slice has in total and ✎ perf-open (all1217) the opaque
 * cursor of the next page (`null`/absent - the last page).
 */
export interface TableSliceHead {
  readonly slice: TableSliceDto;
  readonly totalRows: number;
  readonly nextCursor?: string | null;
}

/**
 * ✎ perf-doc93: the first `rows` rows of the slice (`GET …/compact?rows=N`) - for display while the whole slice is being read. HSE401
 * (6 430 rows): ~0.6 s versus ~2.7 s. ⛔ For DISPLAY only: edits, totals, search, copy and paste work with the
 * WHOLE SLICE (the `table-slice` cache), not with this.
 */
export async function fetchTableSliceHead(
  documentId: number,
  tableInstanceId: number,
  rows: number = HeadRows,
): Promise<TableSliceHead> {
  return fetchTableSlicePage(documentId, tableInstanceId, rows);
}

/**
 * ✎ perf-open (all1217): a slice page - without a cursor the first `rows` rows (`GET …/compact?rows=N`), with a cursor - up to `rows`
 * rows AFTER the last one issued (`GET …/compact?cursor=…&limit=N`; API convention - cursor, not offset), with the same
 * permissions and maps for them only, how many rows the slice has in total and the next page's cursor. The cursor is opaque: only the one
 * the server returned.
 */
export async function fetchTableSlicePage(
  documentId: number,
  tableInstanceId: number,
  rows: number,
  cursor?: string,
): Promise<TableSliceHead> {
  const query =
    cursor === undefined ? `rows=${String(rows)}` : `cursor=${encodeURIComponent(cursor)}&limit=${String(rows)}`;
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/compact?${query}`,
  );
  // The full form (test stubs of the old route) is the whole slice, as in `fetchTableSlice`.
  if (!isCompact(body)) return { slice: body, totalRows: body.rows.length };
  const slice = expandCompactSlice(body);

  return { slice, totalRows: body.totalRows ?? slice.rows.length, nextCursor: body.nextCursor ?? null };
}

/**
 * ✎ perf-open (all1217): rows per slice page - the server limit (`GetTableSliceHandler.MaxHeadRows`): each page pays
 * its share of row-independent work, so as few pages as possible.
 */
export const PageRows = 2000;

/**
 * ✎ perf-open (all1217): from how many rows a table is read in PAGES. Fewer - the rest of the slice in ONE request: each
 * page pays its share of row-independent work (slice context, table description, maps), and on a copy of live
 * HSE401 (6 430 rows) pages of 1 600 gave ~+30 % of server CPU time on open versus one request -
 * at 1000 users that is a regression. Pages stay for tables where a single response would be too large.
 */
export const PagedFromRows = 20_000;

/**
 * ✎ perf-open (all1217): the whole slice - `first` (the already-read first screen or first page) and the rest. A table smaller than
 * `PagedFromRows` rows - the rest in ONE request; a larger one - in pages of `PageRows` SEQUENTIALLY by the server cursor
 * (`nextCursor`: opaque, the next page cannot be guessed), stitched into the same `TableSliceDto` as `fetchTableSlice`.
 * Pages did not match (a row was added/deleted between requests, a different column set) or there is no cursor - the whole slice in one
 * request, as before: the result is always consistent.
 */
export async function fetchTableSliceRest(
  documentId: number,
  tableInstanceId: number,
  first: TableSliceHead,
): Promise<TableSliceDto> {
  if (first.totalRows <= first.slice.rows.length) return first.slice;
  if (first.totalRows < PagedFromRows || first.nextCursor == null) return fetchTableSlice(documentId, tableInstanceId);

  // ✎ bundle (all1217): reading by pages and stitching - only for tables from `PagedFromRows` rows, hence a separate chunk
  // (`slicePaging.ts`) behind `import()`: otherwise they weigh on every static closure of the grid (RowLockDialog budget).
  const { readRestPages } = await import('./slicePaging');
  return readRestPages(documentId, tableInstanceId, first);
}

/** The whole slice by pages from the start (re-reading a large table when the first screen is no longer needed). */
export async function fetchTableSlicePaged(documentId: number, tableInstanceId: number): Promise<TableSliceDto> {
  const first = await fetchTableSlicePage(documentId, tableInstanceId, PageRows);
  return fetchTableSliceRest(documentId, tableInstanceId, first);
}
