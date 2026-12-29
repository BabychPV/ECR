import type { TableSliceDto } from '@/api/types';
import { keyOf } from './formulaOverride';

/**
 * Manual cells of the selection that the person can return to the formula (the "Return formula" button).
 * Range indexes are grid ones (`labelOffset` — the row-label column), as in `colourableCells`.
 */
export function restorableCellsIn(
  slice: Pick<TableSliceDto, 'formulaOverride' | 'rows' | 'columns'>,
  range: { fromRow: number; toRow: number; fromColumn: number; toColumn: number } | null,
  labelOffset: number,
): { rowKey: string; columnCode: string }[] {
  const info = slice.formulaOverride;
  if (range === null || info === null || info === undefined || !info.canOverride) return [];
  if (Object.keys(info.manualCells).length === 0) return [];

  const cells: { rowKey: string; columnCode: string }[] = [];
  const toRow = Math.min(slice.rows.length - 1, range.toRow);
  const fromColumn = Math.max(0, range.fromColumn - labelOffset);
  const toColumn = Math.min(slice.columns.length - 1, range.toColumn - labelOffset);

  for (let r = Math.max(0, range.fromRow); r <= toRow; r++) {
    const row = slice.rows[r];
    if (row === undefined) continue;

    for (let c = fromColumn; c <= toColumn; c++) {
      const column = slice.columns[c];
      if (column !== undefined && info.manualCells[keyOf(row.rowKey, column.code)] !== undefined) {
        cells.push({ rowKey: row.rowKey, columnCode: column.code });
      }
    }
  }

  return cells;
}
