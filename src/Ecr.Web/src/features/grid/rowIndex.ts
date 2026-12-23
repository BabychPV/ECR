import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';

/**
 * Lookup of a slice's row and column by key — in constant time (`CL-03`,
 * `DIRECTIVE-14-ARCH.md` §3.5).
 *
 * ⛔ Before this module every access to a row was `slice.rows.find(...)`, and
 * it stood in exactly the two hottest places of the client:
 *   • `cellState.ts` — for **every visible cell on every redraw**;
 *   • `edits.ts` — for each of the 30,000 cells of a paste (undo snapshot).
 * On a 500×60 table that is up to 15 million row comparisons in a synchronous `onPaste`,
 * i.e. a tab that does not respond until the paste finishes.
 *
 * ⚠ Memoization is by the `slice.rows` ARRAY, not by the slice itself nor by
 * `tableInstanceId`. The array is what actually determines the map's content: a new slice
 * from the TanStack Query cache brings a new array (and the map is rebuilt), while
 * a new wrapper object with the same rows costs nothing. A `tableInstanceId`
 * key would be plainly dangerous: after saving, the slice is the
 * same, but the rows are different.
 *
 * ⚠ `WeakMap`, not `Map`: an entry lives exactly as long as the rows array itself.
 * An ordinary map would keep in memory every slice ever shown —
 * i.e. up to 91 tables × every version after every save, over an eight-hour
 * shift (the same nature of defect as `CL-06`).
 *
 * ⚠ The map is built **at the point of reading**, not passed from above, and this is a deliberate
 * deviation from the letter of `CL-03` ("as a parameter into all three places"). The only
 * caller of all three is `DocumentGrid.tsx`, and it is untouchable in this package
 * (plan row `D14-12` goes separately). Both entry points remain: the `rows` parameter
 * is optional, so when `DocumentGrid`'s turn comes, a map memoized from above
 * is passed in without changing these functions.
 */

const rowCache = new WeakMap<readonly RowDto[], ReadonlyMap<string, RowDto>>();
const columnCache = new WeakMap<readonly ColumnDto[], ReadonlyMap<string, ColumnDto>>();

/** Slice rows by `rowKey`. */
export function rowIndexOf(slice: TableSliceDto): ReadonlyMap<string, RowDto> {
  const rows: readonly RowDto[] = slice.rows;
  const known = rowCache.get(rows);
  if (known !== undefined) return known;

  const index = new Map<string, RowDto>();

  // ⚠ The first entry wins: two rows with the same `rowKey` are a data defect, but
  // `find()` returned exactly the first, and the behavior here does not change along with the
  // speed.
  for (const row of rows) {
    if (!index.has(row.rowKey)) index.set(row.rowKey, row);
  }

  rowCache.set(rows, index);

  return index;
}

/** Slice columns by code. */
export function columnIndexOf(slice: TableSliceDto): ReadonlyMap<string, ColumnDto> {
  const columns: readonly ColumnDto[] = slice.columns;
  const known = columnCache.get(columns);
  if (known !== undefined) return known;

  const index = new Map<string, ColumnDto>();
  for (const column of columns) {
    if (!index.has(column.code)) index.set(column.code, column);
  }

  columnCache.set(columns, index);

  return index;
}

const entryCache = new WeakMap<readonly { readonly id: number }[], ReadonlyMap<number, unknown>>();

/** Registry entries by id (the list is up to 50,000 long and is asked once per row); the first entry wins, as with `find`. */
export function entryIndexOf<T extends { readonly id: number }>(entries: readonly T[] | undefined): ReadonlyMap<number, T> | undefined {
  if (entries === undefined) return undefined;
  let index = entryCache.get(entries) as Map<number, T> | undefined;
  if (index === undefined) {
    index = new Map();
    for (const entry of entries) if (!index.has(entry.id)) index.set(entry.id, entry);
    entryCache.set(entries, index);
  }

  return index;
}
