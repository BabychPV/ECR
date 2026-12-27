import { hasTotal } from './totalTypes';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { cellKey } from './permissions';
import { numberLocale } from '@/shared/format';
import { decimalTextOf } from './rounding';
import { storedOrDefault } from './rowDefaults';
import { finish, StepRows, type Steps } from './slicedWork';
import { isDataRow } from './tableQueryBasics';

/**
 * Totals row of the document grid (`UI-08`).
 *
 * ⛔ The total is computed ON THE CLIENT, and this is named a decision, not left unsaid.
 * The slice contract (`TableSliceDto`) carries no aggregates at all: no sum field in
 * `ColumnDto`, no separate totals row in `rows` — verified in
 * `Ecr.Application/Documents/Dto/TableSliceDto.cs`. Adding an endpoint for this
 * would mean asking the server to repeat the addition of the same numbers
 * that the client already holds in memory — and to show the OLD sum, because
 * an unsaved edit is not yet known to the server.
 *
 * ⛔ So the rule is one and simple: the total is the sum of exactly the values
 * VISIBLE in the grid. That is why `valueAt` below repeats verbatim the order of
 * `DocumentGrid.gridRows` (edit → confirmed value → cell →
 * column `defaultValue`, `FR-3.8`): diverging from it, the total would show
 * the sum of numbers that are not on the screen.
 *
 * ⛔ Ordinary rows only (`isDataRow`, fx-total-ordinary-rows): a balance or a group row already holds a sum of other rows, and
 * adding it would count them twice.
 *
 * ⛔ The arithmetic is STRING-based, via `BigInt`. `decimal(25,16)` does not fit in a
 * `double`: `Number('1234.1234567890123456')` already loses three digits
 * (`shared/format/decimal.ts`), and a sum of five hundred such values would accumulate
 * error in the totals row itself — exactly where the inspector looks. The input canon is given by
 * `decimalTextOf` (`rounding.ts`), not a second
 * number parse next to it.
 */

/** Total of one column. */
export interface ColumnTotal {
  /** Sum of the filled cells — a decimal string in canonical form. */
  readonly sum: string;
  /** How many cells took part in it. */
  readonly count: number;
  /** E06: the rows have different units - one sum for each, in the order they first appear. Then `sum` is over all of them and is never shown. */
  readonly units?: readonly UnitTotal[];
  /** E06: the unit that all these rows have, where the column has none of its own; absent - none is known. The total is shown as ever. */
  readonly unit?: number;
}

/** The sum of the rows of one unit; `unitId: null` - the rows whose unit is not known. */
export interface UnitTotal {
  readonly unitId: number | null;
  readonly sum: string;
  readonly count: number;
}

/** What the totals cells read when they are drawn; `note` - why there are no sums yet (server totals of a long table). */
export interface TotalsView {
  readonly get: (columnCode: string) => ColumnTotal | undefined;
  readonly note?: () => string | null;
}

/** Whether this column is summed. */
export function isTotalableColumn(column: ColumnDto): boolean {
  return hasTotal(column.dataType);
}

/**
 * F193: whether the page shows the total under the column. The template can switch it off where a sum means nothing (density, temperature).
 * A selected range keeps its sum: that one the person asked for, so it goes by `isTotalableColumn`.
 */
export function showsTotal(column: ColumnDto): boolean {
  return isTotalableColumn(column) && column.showTotal !== false;
}

/**
 * F13: the page of a year shows a row its approved first month does not have. The sums of that month and of the year leave it out until the month is
 * returned to work; the other months count it. The server decides which rows and columns those are.
 */
export function isCounted(row: Pick<RowDto, 'addedAfterApproval'>, column: Pick<ColumnDto, 'leavesLateRowsOut'>): boolean {
  return row.addedAfterApproval !== true || column.leavesLateRowsOut !== true;
}

/** Minimal form of an unsaved edit needed by the total. */
export interface TotalsEdit {
  readonly rowKey: string;
  readonly columnCode: string;
  readonly value: unknown;
}

/** Value sources on top of the slice — the same ones `gridRows` sees. */
export interface TotalsOverlay {
  /** Unsaved edits of this slice (`pendingStore`), key — `rowKey:columnCode`. */
  readonly pending?: ReadonlyMap<string, TotalsEdit>;
  /** Values confirmed by the operator (`FR-2.16`), key — `rowKey:columnCode`. */
  readonly overrides?: ReadonlyMap<string, unknown>;
}

/**
 * Cell value AS IT IS SEEN in the grid.
 *
 * ⚠ The order is verbatim the same as in `DocumentGrid.gridRows` plus a layer of
 * unsaved edits that function does not know (they live in the RevoGrid model,
 * not in the `source` array). Without this layer the total would lag the screen for
 * the whole autosave window — 500 ms of silence plus the request time.
 */
function valueAt(
  slice: TableSliceDto,
  rowIndex: number,
  column: ColumnDto,
  overlay: TotalsOverlay,
): unknown {
  const row = slice.rows[rowIndex];
  if (row === undefined) return null;

  const key = cellKey(row.rowKey, column.code);

  const edit = overlay.pending?.get(key);
  if (edit !== undefined) return edit.value;

  if (overlay.overrides?.has(key) === true) return overlay.overrides.get(key);

  // ✎ B175: the row default overrides the column default — the same one the grid shows (`gridRows`).
  return storedOrDefault(row, column);
}

/**
 * Cell number for the total; `null` — the cell does NOT go into the sum.
 *
 * ⛔ An empty cell is `null`, not zero. "Not filled in" and "zero"
 * differ in the regulator's report (the same row stands above `cellDisplay`), and
 * a total that counts emptiness as zero also spoils `count`: a column with two
 * filled cells out of five hundred would report "500 values".
 *
 * ⛔ A non-numeric value (`'н/д'`, which `coerce` leaves as text until the
 * `ECR-CELL-0422` response) also does NOT become zero — it simply takes no part. A silent
 * zero here would read as a measured value.
 */
export function addendOf(value: unknown): string | null {
  if (value === null || value === undefined) return null;
  if (typeof value === 'boolean') return null;

  const text = typeof value === 'string' ? value : String(value);
  if (text.trim().length === 0) return null;

  return decimalTextOf(text);
}

/**
 * E06: the unit of a number, where the column has none of its own: the cell in the unit column after its group of number columns (`unitColumnCode`),
 * else that of the template row. `null` - not known, or the column has one unit for all its rows.
 */
export function unitOf(row: RowDto, column: ColumnDto, valueOf: (columnCode: string) => unknown): number | null {
  if (column.unitId != null) return null;
  const beside = column.unitColumnCode == null ? NaN : Number(valueOf(column.unitColumnCode) ?? NaN);

  return Number.isInteger(beside) && beside > 0 ? beside : (row.unitId ?? null);
}

/** Tables where a template row has a unit. */
const withRowUnits = new WeakMap<TableSliceDto, boolean>();

/** Whether the rows of the column may have units of their own; without them the column is summed as one. */
function hasUnitsInRows(slice: TableSliceDto, column: ColumnDto): boolean {
  if (column.unitId != null) return false;
  if (column.unitColumnCode != null) return true;
  let known = withRowUnits.get(slice);
  if (known === undefined) withRowUnits.set(slice, (known = slice.rows.some((row) => row.unitId != null)));

  return known;
}

/** Decimal string → integer at scale `scale` (number of digits after the point). */
export function scaledOf(decimal: string, scale: number): bigint {
  const negative = decimal.startsWith('-');
  const magnitude = negative ? decimal.slice(1) : decimal;
  const dot = magnitude.indexOf('.');

  const int = dot < 0 ? magnitude : magnitude.slice(0, dot);
  const frac = dot < 0 ? '' : magnitude.slice(dot + 1);

  const digits = int + frac.padEnd(scale, '0');
  const value = BigInt(digits);

  return negative ? -value : value;
}

/** Integer at scale `scale` → canonical decimal string. */
export function unscale(value: bigint, scale: number): string {
  const negative = value < 0n;
  const digits = (negative ? -value : value).toString().padStart(scale + 1, '0');

  const int = digits.slice(0, digits.length - scale);
  const frac = scale === 0 ? '' : digits.slice(digits.length - scale).replace(/0+$/, '');

  const magnitude = frac.length === 0 ? int : `${int}.${frac}`;

  // ⚠ `-0` is reduced to `0` — by the same rule as `normalizeDecimal`:
  // `decimal` has no negative zero.
  return magnitude === '0' ? '0' : (negative ? '-' : '') + magnitude;
}

/**
 * Totals of the summed columns; a column without a single filled
 * value does NOT get into the map.
 *
 * ⛔ Precisely "does not get in", not "zero": an empty column with a `0` label in the totals
 * row is the same thing `addendOf` warns against, only at the column
 * level. The reader sees a measured zero where nothing was measured.
 */
export function columnTotals(
  slice: TableSliceDto,
  overlay: TotalsOverlay = {},
): Map<string, ColumnTotal> {
  const totals = new Map<string, ColumnTotal>();
  const touched = touchedColumns(overlay);
  const base = baseTotalsOf(slice);

  for (const column of slice.columns) {
    if (!showsTotal(column)) continue;

    // ⚠ `P2`: a column without any unsaved edit/confirmation gives the same sum
    // as the raw slice, so it is computed ONCE per slice (`baseTotalsOf`), not on every
    // change of `pending`/`overrides` (232 columns × 500 rows = ~116 thousand decimal
    // parses before the first visible cell).
    let total: ColumnTotal | null;

    if (touched.has(column.code) || (column.unitColumnCode != null && touched.has(column.unitColumnCode))) {
      total = totalOfColumn(slice, column, overlay);
    } else {
      const known = base.get(column.code);

      if (known !== undefined) {
        total = known;
      } else {
        total = totalOfColumn(slice, column, NoOverlay);
        base.set(column.code, total);
      }
    }

    if (total !== null) totals.set(column.code, total);
  }

  return totals;
}

const NoOverlay: TotalsOverlay = {};

/** Totals of the raw slice columns (without layers); the slice is immutable, so the key is the object itself. */
const baseTotals = new WeakMap<TableSliceDto, { locale: string; totals: Map<string, ColumnTotal | null> }>();

/**
 * ⚠ The key is also the locale: an ambiguous notation (`1.234`) is read by the separators of
 * the interface locale (`readNumber`), so changing the language invalidates the slice cache.
 */
function baseTotalsOf(slice: TableSliceDto): Map<string, ColumnTotal | null> {
  const locale = numberLocale();
  const known = baseTotals.get(slice);

  if (known?.locale === locale) return known.totals;

  const last = lastTotals.get(slice.columns);
  const totals = last?.locale === locale ? carriedTotals(last.slice, last.totals, slice) : new Map<string, ColumnTotal | null>();
  baseTotals.set(slice, { locale, totals });
  lastTotals.set(slice.columns, { locale, slice, totals });

  return totals;
}

/** The latest slice of a table and its totals (key - the column array: it survives an edit and a re-read of the same table). */
const lastTotals = new WeakMap<
  TableSliceDto['columns'],
  { readonly locale: string; readonly slice: TableSliceDto; readonly totals: Map<string, ColumnTotal | null> }
>();

/** More changed rows than this - a new sum is as cheap as corrections. */
const MaxCarriedRows = 200;

/**
 * Totals of the previous slice corrected by the rows that changed. ⛔ An edit gives a new slice, and all columns were summed again:
 * 0.25 s for 6,430 × 60 after every edit (fx-table-filter-freeze-counts). Untouched rows are the same objects, and the sum is an
 * integer at a scale, so «minus the old value, plus the new one» is exact - the same string as a sum from scratch.
 */
function carriedTotals(
  before: TableSliceDto,
  known: ReadonlyMap<string, ColumnTotal | null>,
  after: TableSliceDto,
): Map<string, ColumnTotal | null> {
  const totals = new Map<string, ColumnTotal | null>();
  if (before.rows.length !== after.rows.length) return totals;
  const changed: number[] = [];
  for (let i = 0; i < after.rows.length; i++) {
    if (before.rows[i] === after.rows[i]) continue;
    if (changed.push(i) > MaxCarriedRows) return totals;
  }

  for (const column of after.columns) {
    const old = known.get(column.code);
    // Units in rows: which unit a changed row had is not kept, so such a column is summed again.
    if (old === undefined || hasUnitsInRows(before, column) || hasUnitsInRows(after, column)) continue;
    let sum = old?.sum ?? '0';
    let count = old?.count ?? 0;
    for (const i of changed) {
      const minus = addendAt(before, i, column, NoOverlay);
      const plus = addendAt(after, i, column, NoOverlay);
      if (minus === plus) continue;
      const scale = Math.max(...[sum, minus ?? '', plus ?? ''].map((text) => (text.includes('.') ? text.length - text.indexOf('.') - 1 : 0)));
      sum = unscale(scaledOf(sum, scale) - (minus === null ? 0n : scaledOf(minus, scale)) + (plus === null ? 0n : scaledOf(plus, scale)), scale);
      count += (plus === null ? 0 : 1) - (minus === null ? 0 : 1);
    }
    totals.set(column.code, count === 0 ? null : { sum, count });
  }

  return totals;
}

/**
 * Columns whose values the layers override.
 *
 * ⚠ The column code from the `overrides` key is taken from BOTH sides (first and last
 * colon): `rowKey` has no colons, but erring "towards recalculation" is cheap, and towards
 * a stale sum — not.
 */
function touchedColumns(overlay: TotalsOverlay): ReadonlySet<string> {
  const touched = new Set<string>();

  if (overlay.pending !== undefined) {
    for (const [key, edit] of overlay.pending) {
      touched.add(edit.columnCode);
      addKeyColumns(touched, key);
    }
  }

  if (overlay.overrides !== undefined) {
    for (const key of overlay.overrides.keys()) addKeyColumns(touched, key);
  }

  return touched;
}

function addKeyColumns(touched: Set<string>, key: string): void {
  const first = key.indexOf(':');
  if (first < 0) return;

  touched.add(key.slice(first + 1));
  touched.add(key.slice(key.lastIndexOf(':') + 1));
}

/** The number a row adds to the total of a column; `null`: nothing (an empty cell, or not an ordinary row). */
function addendAt(slice: TableSliceDto, rowIndex: number, column: ColumnDto, overlay: TotalsOverlay): string | null {
  const row = slice.rows[rowIndex];

  return row === undefined || !isDataRow(row) || !isCounted(row, column) ? null : addendOf(valueAt(slice, rowIndex, column, overlay));
}

export function totalOfColumn(slice: TableSliceDto, column: ColumnDto, overlay: TotalsOverlay): ColumnTotal | null {
  return finish(columnSteps(slice, column, overlay));
}

/** Sums the saved values of every column that has no sum yet, with pauses; `columnTotals` then finds them ready. */
export function* baseTotalsSteps(slice: TableSliceDto): Steps<void> {
  const base = baseTotalsOf(slice);

  for (const column of slice.columns) {
    if (showsTotal(column) && !base.has(column.code)) base.set(column.code, yield* columnSteps(slice, column, NoOverlay));
  }
}

function* columnSteps(slice: TableSliceDto, column: ColumnDto, overlay: TotalsOverlay): Steps<ColumnTotal | null> {
  const byUnit = new Map<number | null, string[]>();
  const unitColumn = column.unitColumnCode == null ? undefined : slice.columns.find((item) => item.code === column.unitColumnCode);
  const split = hasUnitsInRows(slice, column);

  for (let rowIndex = 0; rowIndex < slice.rows.length; rowIndex++) {
    if (rowIndex % StepRows === StepRows - 1) yield;
    const addend = addendAt(slice, rowIndex, column, overlay);
    if (addend === null) continue;
    const row = slice.rows[rowIndex];
    const unit = split && row !== undefined
      ? unitOf(row, column, () => (unitColumn === undefined ? null : valueAt(slice, rowIndex, unitColumn, overlay)))
      : null;
    const addends = byUnit.get(unit);
    if (addends === undefined) byUnit.set(unit, [addend]);
    else addends.push(addend);
  }

  return totalOfUnits([...byUnit].map(([unitId, addends]) => ({ unitId, sum: sumOf(addends), count: addends.length })));
}

/** One column out of the sums of its units; a single unit, known or not, is a total as ever. */
export function totalOfUnits(units: readonly UnitTotal[]): ColumnTotal | null {
  const [first] = units;
  if (first === undefined) return null;
  if (units.length === 1) return { sum: first.sum, count: first.count, ...(first.unitId === null ? {} : { unit: first.unitId }) };

  return { sum: sumOf(units.map((unit) => unit.sum)), count: units.reduce((count, unit) => count + unit.count, 0), units };
}

function sumOf(addends: readonly string[]): string {

  // ⚠ The scale of the sum is the longest fraction among the addends, not `column.scale`:
  // a column may not declare a scale at all, and then reduction to zero
  // digits would silently drop the fractional parts before the addition.
  const scale = addends.reduce((longest, addend) => {
    const dot = addend.indexOf('.');

    return dot < 0 ? longest : Math.max(longest, addend.length - dot - 1);
  }, 0);

  let sum = 0n;
  for (const addend of addends) sum += scaledOf(addend, scale);

  return unscale(sum, scale);
}

/**
 * Service key of the totals row.
 *
 * ⛔ A double underscore — the same convention as in `__rowKey`/`__rowLabel`
 * (`DocumentGrid.tsx`): the value must not coincide with the `RowKey` of a real
 * row. Row keys are issued by the server as GUIDs in `N` format (`FR-3.2`), so
 * there are no underscores in them.
 */
export const TotalsRowKey = '__totals';

/** Which of the rows of totals it is; absent - the first. */
const TotalsAtProp = '__totalsAt';

/** What row number `at` of the totals says of a column: its unit number `at`, or, in the first row, its only total. */
export function totalAt(total: ColumnTotal | undefined, at: number): ColumnTotal | UnitTotal | undefined {
  return total?.units === undefined ? (at === 0 ? total : undefined) : total.units[at];
}

/** The total a cell of a totals row shows. */
export function totalOfModel(total: ColumnTotal | undefined, model: unknown): ColumnTotal | UnitTotal | undefined {
  return totalAt(total, Number((model as Record<string, unknown> | null | undefined)?.[TotalsAtProp] ?? 0));
}

/** The unit such a total is in; `null` - the column has one total, or the unit of these rows is not known. */
export const unitOfTotal = (total: ColumnTotal | UnitTotal | undefined): number | null =>
  total !== undefined && 'unitId' in total ? total.unitId : null;

/** The rows of totals: one, and as many more as the column with the most units needs (E06). */
export function totalsRows(...[slice, totals, caption, labelProp]: [...Parameters<typeof totalsRow>]): GridTotalsRow[] {
  const most = slice.columns.reduce((rows, column) => Math.max(rows, (showsTotal(column) && totals.get(column.code)?.units?.length) || 1), 1);

  return Array.from({ length: most }, (_, at) => totalsRow(slice, totals, caption, labelProp, at));
}

/** Totals row in the grid model. */
export type GridTotalsRow = Record<string, unknown> & { __rowKey: string };

/** Whether this is a totals-row model, not a document row. */
export function isTotalsRow(model: unknown): boolean {
  return (
    typeof model === 'object' &&
    model !== null &&
    (model as { __rowKey?: unknown }).__rowKey === TotalsRowKey
  );
}

/**
 * Model of the pinned totals row (RevoGrid `pinnedBottomSource`).
 *
 * @param caption Row caption from the catalog; there can be no literal here.
 * @param labelProp Property name of the row-label column, if that column is in
 * the grid; `null` — it is not there.
 *
 * ⚠ Where the caption goes. If there is a label column — into it: it is first and
 * read-only, exactly where the eye looks for the row name. If not — the caption goes
 * into the first NON-summed column (text, date, registry): it has no total
 * anyway, and a row without a caption reads as one more data row.
 * If there is no such column either — the row stays just numbers; inventing
 * an extra column for the caption would shift all the data aside for the sake of a label.
 */
export function totalsRow(
  slice: TableSliceDto,
  totals: ReadonlyMap<string, ColumnTotal>,
  caption: string,
  labelProp: string | null,
  at = 0,
): GridTotalsRow {
  const row: GridTotalsRow = { __rowKey: TotalsRowKey, ...(at === 0 ? {} : { [TotalsAtProp]: at }) };

  for (const column of slice.columns) {
    // The server's sums are complete: a switched off one is left out here.
    row[column.code] = (showsTotal(column) ? totalAt(totals.get(column.code), at)?.sum : undefined) ?? '';
  }

  if (labelProp !== null) {
    row[labelProp] = caption;

    return row;
  }

  const firstPlain = slice.columns.find((column) => !isTotalableColumn(column));
  if (firstPlain !== undefined) row[firstPlain.code] = caption;

  return row;
}
