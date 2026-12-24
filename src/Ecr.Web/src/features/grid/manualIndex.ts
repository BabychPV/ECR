import type { TableSliceDto } from '@/api/types';

/** ✎ D-461: manual cells of the slice in grid order (rows × columns) and the rows containing them. */
export interface ManualIndex {
  readonly rowKeys: ReadonlySet<string>;
  readonly cells: readonly { readonly rowKey: string; readonly columnCode: string }[];
}

const EmptyManualIndex: ManualIndex = { rowKeys: new Set(), cells: [] };

/**
 * Index of manual cells for the "Only rows with manual values" filter and the "previous/next" jump.
 *
 * ⚠ Computed from `formulaOverride.manualCells` (the server returns only visible columns) once per slice — the caller
 * memoizes by `formulaOverride`/`rows`/`columns`; slice rows are not scanned, except for one order map.
 */
export function manualIndexOf(
  slice: Pick<TableSliceDto, 'formulaOverride' | 'rows' | 'columns'> | undefined,
): ManualIndex {
  const manual = slice?.formulaOverride?.manualCells;
  if (slice === undefined || manual === undefined) return EmptyManualIndex;

  const keys = Object.keys(manual);
  if (keys.length === 0) return EmptyManualIndex;

  const rowOrder = new Map(slice.rows.map((row, index) => [row.rowKey, index]));
  const columnOrder = new Map(slice.columns.map((column, index) => [column.code, index]));
  const cells: { rowKey: string; columnCode: string; r: number; c: number }[] = [];

  for (const key of keys) {
    const separator = key.indexOf(':');
    if (separator < 0) continue;
    const rowKey = key.slice(0, separator);
    const columnCode = key.slice(separator + 1);
    const r = rowOrder.get(rowKey);
    const c = columnOrder.get(columnCode);
    if (r !== undefined && c !== undefined) cells.push({ rowKey, columnCode, r, c });
  }

  cells.sort((a, b) => a.r - b.r || a.c - b.c);

  return {
    rowKeys: new Set(cells.map((cell) => cell.rowKey)),
    cells: cells.map(({ rowKey, columnCode }) => ({ rowKey, columnCode })),
  };
}
