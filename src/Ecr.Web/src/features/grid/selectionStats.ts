import type { TableSliceDto } from '@/api/types';
import { cellKey } from './permissions';
import { addendOf, isTotalableColumn, scaledOf, unscale, type TotalsEdit } from './gridTotals';
import type { GridSelection } from './selection';

/** Summary of selected numeric cells (UI-23). */
export interface SelectionStats {
  /** How many numeric non-empty cells are in the selection. */
  readonly count: number;
  /** Sum — a canonical decimal string. */
  readonly sum: string;
  /** Average — a canonical decimal string, rounded to `AverageExtraDigits` digits beyond the scale. */
  readonly average: string;
}

/** How many decimal places the average has beyond the largest scale of the addends. */
const AverageExtraDigits = 4;

interface SelectionStatsInput {
  readonly slice: TableSliceDto;
  /** Columns the grid received (with the label column, if there is one). */
  readonly columns: readonly { readonly prop?: string | number }[];
  /** Row models the grid received. */
  readonly rows: readonly Record<string, unknown>[];
  readonly range: GridSelection['range'] | null;
  /** Unsaved edits, key — `rowKey:columnCode`. */
  readonly pending?: ReadonlyMap<string, TotalsEdit>;
}

/**
 * Count / Sum / Average of the selected range, as in the Excel status bar (mockup
 * `screen-document.js`, `selstats`).
 *
 * ⛔ The arithmetic is string-based via `BigInt` (`gridTotals.ts`): `decimal(25,16)`
 * does not fit into `Number`. Empty and non-numeric cells do not take part
 * (do not become zero), as in the totals row. The row-label column, columns
 * without a slice code and columns that are not summed (`Lookup`, `Unit`, text) are skipped.
 *
 * ⚠ `null` — no summary: a single-cell selection (the mockup then shows
 * the table size) or fewer than two numbers in the range.
 */
export function selectionStats(input: SelectionStatsInput): SelectionStats | null {
  const { slice, columns, rows, range, pending } = input;
  if (range === null) return null;
  if (range.fromRow === range.toRow && range.fromColumn === range.toColumn) return null;

  // ⛔ N3-03: only columns that the totals row also sums (`isTotalableColumn`).
  // Previously any column with a numeric value got here — `Lookup` (reference
  // Id), `Unit` (unit Id) and the text "123": a sum of Ids looked like a measurement.
  const codes = new Set(
    slice.columns.filter((column) => isTotalableColumn(column)).map((column) => column.code),
  );
  const addends: string[] = [];

  for (let columnIndex = range.fromColumn; columnIndex <= range.toColumn; columnIndex += 1) {
    const prop = columns[columnIndex]?.prop;
    if (prop === undefined || !codes.has(String(prop))) continue;

    const code = String(prop);

    for (let rowIndex = range.fromRow; rowIndex <= range.toRow; rowIndex += 1) {
      const row = slice.rows[rowIndex];
      const model = rows[rowIndex];
      if (row === undefined || model === undefined) continue;

      const edit = pending?.get(cellKey(row.rowKey, code));
      const addend = addendOf(edit === undefined ? model[code] : edit.value);
      if (addend !== null) addends.push(addend);
    }
  }

  if (addends.length < 2) return null;

  // ⛔ Not `Math.max(...addends)`: spreading hundreds of thousands of arguments (Ctrl+A on
  // a large table) throws RangeError — the call stack has a limit.
  let scale = 0;
  for (const addend of addends) scale = Math.max(scale, scaleOf(addend));
  const total = addends.reduce((sum, addend) => sum + scaledOf(addend, scale), 0n);

  const averageScale = scale + AverageExtraDigits;
  const widened = total * 10n ** BigInt(AverageExtraDigits);
  const count = BigInt(addends.length);

  // Round half away from zero, like the server's `decimal` (`MidpointRounding.AwayFromZero`).
  const quotient = widened / count;
  const remainder = widened % count;
  const twice = (remainder < 0n ? -remainder : remainder) * 2n;
  const average = twice >= count ? quotient + (widened < 0n ? -1n : 1n) : quotient;

  return { count: addends.length, sum: unscale(total, scale), average: unscale(average, averageScale) };
}

function scaleOf(decimal: string): number {
  const dot = decimal.indexOf('.');

  return dot === -1 ? 0 : decimal.length - dot - 1;
}
