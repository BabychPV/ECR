import type { TableSliceDto } from '@/api/types';
import { cellKey } from './permissions';
import { addendOf, isTotalableColumn, scaledOf, showsTotal, unscale, type ColumnTotal, type TotalsEdit } from './gridTotals';
import { isPlaceholderRow } from './paging/pagedSource';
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

/** The numbers of whole columns of a long table (`totals` of the bottom row, own edits included): true whatever rows are loaded. */
export function wholeColumnStats({ slice, columns, range }: SelectionStatsInput, totals: ReadonlyMap<string, ColumnTotal>): SelectionStats | null {
  if (range === null) return null;
  const props = new Set(columns.slice(range.fromColumn, range.toColumn + 1).map((column) => String(column.prop)));
  const chosen = slice.columns.flatMap((column) => {
    const total = props.has(column.code) && isTotalableColumn(column) ? totals.get(column.code) : undefined;

    return total === undefined ? [] : [total];
  });

  return statsOf(chosen.map((total) => total.sum), chosen.reduce((sum, total) => sum + total.count, 0));
}

/** Every row of the table on the screen is selected. */
export const isWholeColumns = ({ slice, range }: SelectionStatsInput): boolean => range !== null && range.fromRow <= 0 && range.toRow >= slice.rows.length - 1;

/**
 * F193: every row has come and the page sums the columns itself, leaving out those whose total is switched off; the selection has to add
 * them up from the rows.
 */
export const lacksOwnSum = (input: SelectionStatsInput, totals: ReadonlyMap<string, ColumnTotal>): boolean => {
  const { slice, columns, range } = input;
  if (range === null) return false;
  const props = new Set(columns.slice(range.fromColumn, range.toColumn + 1).map((column) => String(column.prop)));

  return (
    slice.columns.some((column) => props.has(column.code) && isTotalableColumn(column) && !showsTotal(column) && !totals.has(column.code)) &&
    !hasRowsNotLoaded(input)
  );
};

/** Some of the selected rows are not loaded: their numbers are not in the sum. */
export const hasRowsNotLoaded = ({ slice, range }: SelectionStatsInput): boolean =>
  range !== null && slice.rows.slice(Math.max(0, range.fromRow), range.toRow + 1).some(isPlaceholderRow);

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

  return statsOf(addends, addends.length);
}

/** Sum and average of `cells` numbers given by their (partial) sums; fewer than two numbers - nothing to say. */
function statsOf(addends: readonly string[], cells: number): SelectionStats | null {
  if (cells < 2) return null;

  // ⛔ Not `Math.max(...addends)`: spreading hundreds of thousands of arguments (Ctrl+A on
  // a large table) throws RangeError — the call stack has a limit.
  let scale = 0;
  for (const addend of addends) scale = Math.max(scale, scaleOf(addend));
  const total = addends.reduce((sum, addend) => sum + scaledOf(addend, scale), 0n);

  const averageScale = scale + AverageExtraDigits;
  const widened = total * 10n ** BigInt(AverageExtraDigits);
  const count = BigInt(cells);

  // Round half away from zero, like the server's `decimal` (`MidpointRounding.AwayFromZero`).
  const quotient = widened / count;
  const remainder = widened % count;
  const twice = (remainder < 0n ? -remainder : remainder) * 2n;
  const average = twice >= count ? quotient + (widened < 0n ? -1n : 1n) : quotient;

  return { count: cells, sum: unscale(total, scale), average: unscale(average, averageScale) };
}

function scaleOf(decimal: string): number {
  const dot = decimal.indexOf('.');

  return dot === -1 ? 0 : decimal.length - dot - 1;
}
