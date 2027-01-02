/**
 * Column widths are saved **per user and table** (`FR-14.29`).
 *
 * ⚠ The operator opens the same table every morning and each time adjusts three
 * columns to taste: the name wider, the service ones narrower. Widths that do not survive
 * a reload are the same work two hundred times a year.
 *
 * ⛔ `D-201`: widths are per USER and table DEFINITION (`tableDefId`), on the
 * server (`BE-20`, key `grid.columnWidths.{tableDefId}`); `localStorage` is
 * only a cache for the first render. The key is the definition, not the instance: an instance
 * is new for every period, and widths would be lost every month. The trade-off is named in
 * `D-201`: widths are the same on all of the user's workstations.
 *
 * Saving is `features/preferences/columnWidthsSync.ts` (`useColumnWidths`);
 * what remains here is the default width and parsing of the RevoGrid event.
 */

import type { ColumnDto } from '@/api/types';
import { formatNumber } from '@/shared/format/number';
import { isNumericColumn } from './cellValue';

/** Default width when there is no saved one. */
export const DefaultColumnWidth = 140;

/**
 * Initial column width: the user's (D-201) → the template's `WidthPx`
 * (D-234) → the default. The user's only overrides the template's, it does not change it.
 *
 * `scale`: the text of the page (A+ / A++, `TextScale`). A width that was drawn for the usual letters grows with them, otherwise the heading that fitted
 * is cut («Runnin…»). The user's own width is what they have seen and set: it stays.
 */
export function columnWidth(
  userWidth: number | undefined,
  templateWidth: number | null | undefined,
  headerName?: string,
  contentWidth = 0,
  scale = 1,
): number {
  if (userWidth !== undefined) return userWidth;

  return Math.ceil(Math.max(templateWidth ?? DefaultColumnWidth, headerWordMinWidth(headerName), contentWidth) * scale);
}

/** A digit of a cell (px) and the padding of the cell on both sides with the place of a corner mark. */
const DigitWidth = 8.5;
const NumberCellPadding = 32;

/**
 * A column of whole numbers has room for the number of rows of its table: a template drawn for 99 rows is filled with thousands, and «6,4…»
 * tells no row. It is the count that decides, not the values: the rows of the next pages are not here yet.
 */
export function wholeNumberMinWidth(column: ColumnDto, rowCount: number): number {
  const whole = column.dataType === 'Int' || (isNumericColumn(column) && column.scale === 0);

  return whole && rowCount > 0 ? Math.ceil(formatNumber(rowCount).length * DigitWidth + NumberCellPadding) : 0;
}

/** Class of a total in a smaller type (`cell-states.css`). */
export const TightTotalClass = 'ecr-total-tight';
/** Padding of a total: 4 px before the number, 15 px for the lock. */
const TotalPadding = 19;

/**
 * Whether the whole part of a total is wider than its column. The fraction may end with an ellipsis (the full number is in the tooltip), the
 * whole part may not: "20,66…" reads as twenty.
 */
export function totalIsTight(shown: string, width: number): boolean {
  const whole = /^[^.,\s]*(?:[.,\s]\d{3})*(?!\d)/u.exec(shown)?.[0] ?? '';

  return whole.length * DigitWidth + TotalPadding > width;
}

/** Width of a letter of the column name (px, bold header font) and cell padding on both sides. */
const HeaderCharWidth = 9.5;
const HeaderCellPadding = 28;
/** The asterisk of a required column and the counter of its empty cells (up to two digits), with their distances. */
const AsteriskWidth = 11;
const CounterWidth = 28;
/** Ceiling: a very long word is truncated with an ellipsis rather than stretching the column. */
const HeaderWordMaxWidth = 160;

/**
 * ✎ doc-header-1366-3 (Water Report): the template width of ~80 px cut month names ("Febru…", "Septe…"). A column is not narrower
 * than the longest word of its name (the user's own width takes precedence over all).
 * `marks`: what stands beside the name on its line (`headerMarksWidth`), otherwise it takes the place of the letters.
 */
export function headerWordMinWidth(headerName: string | undefined, marks = 0): number {
  const longest = (headerName ?? '').split(/\s+/).reduce((max, word) => Math.max(max, word.length), 0);
  if (longest === 0) return 0;

  return Math.min(HeaderWordMaxWidth, Math.ceil(longest * HeaderCharWidth + HeaderCellPadding)) + marks;
}

/** Room of the marks of a heading. The counter comes and goes with the values: its room is kept where it can come, so the columns do not jump. */
export function headerMarksWidth(isRequired: boolean, hasCounter: boolean): number {
  return isRequired ? AsteriskWidth + (hasCounter ? CounterWidth : 0) : 0;
}

/** Row-name column: default width (minimum), keyboard step, ceiling - a fraction of the grid width, allowance for the badge/cell padding. */
const RowLabelMin = 260;
const RowLabelKeyStep = 16;
const RowLabelMaxShare = 0.6;
const RowLabelCellExtra = 56;

/** Lower bound: for auto-fit - the default width; for the keyboard step - the RevoGrid limit (30 px), so that a narrower saved width is not thrown back to the default. */
function clampRowLabel(px: number, gridWidth: number, floor: number): number {
  const max = gridWidth > 0 ? Math.max(RowLabelMin, Math.floor(gridWidth * RowLabelMaxShare)) : Number.POSITIVE_INFINITY;

  return Math.round(Math.min(max, Math.max(floor, px)));
}

/** ✎ doc-header-1366-4 (AC-4): keyboard step for the row-name column width (±16 px, not less than 30 px, not more than 60 % of the grid). */
export function stepRowLabelWidth(current: number, direction: 1 | -1, gridWidth: number): number {
  return clampRowLabel(current + direction * RowLabelKeyStep, gridWidth, 30);
}

/** Width for the longest name (text px + allowance), within [default, 60 % of the grid]. */
export function fitRowLabelWidth(longestTextPx: number, gridWidth: number): number {
  return clampRowLabel(Math.ceil(longestTextPx) + RowLabelCellExtra, gridWidth, RowLabelMin);
}

/**
 * Parses the RevoGrid width-change event.
 *
 * ⛔ Parsing is deliberately moved into a pure function. The event is typed as an
 * `unknown` dictionary, and checking it on a mounted web component in jsdom
 * is expensive — and the error here is silent: widths are simply not saved, and nobody
 * ever finds out why.
 */
export function widthsFromEvent(detail: unknown): Record<string, number> {
  if (typeof detail !== 'object' || detail === null) return {};

  const widths: Record<string, number> = {};

  // RevoGrid returns a dictionary "column index → column description".
  for (const column of Object.values(detail as Record<string, unknown>)) {
    if (typeof column !== 'object' || column === null) continue;

    const { prop, size } = column as { prop?: unknown; size?: unknown };

    if (typeof prop === 'string' && typeof size === 'number' && size > 0) {
      widths[prop] = size;
    }
  }

  return widths;
}
