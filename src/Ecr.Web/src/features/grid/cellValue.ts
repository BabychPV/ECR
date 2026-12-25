import type { ColumnDto } from '@/api/types';
import { formatDate, normalizeDecimal, numberLocale } from '@/shared/format';
// ⚠ Deep import for exactly one function, and this is stated openly rather than hidden:
// `formatDecimal` appeared in `shared/format/number.ts` in this same piece of work, and
// it cannot be added to the barrel (`shared/format/index.ts`) because that file is outside
// the list of files allowed for writing; a neighbouring session edited it the same day.
// The folder rule is kept in substance: `Intl` stays inside `shared/format`,
// and a ready-made function comes here. The barrel line is the first "next" item.
import { displayPaddingOf, formatDecimal } from '@/shared/format/number';

/**
 * Cell value when `decimal` arrives as a STRING (commit `e470777a`).
 *
 * ⛔ What exactly broke and why the compiler is silent. `RowDto.cells` is typed as
 * `{ [key: string]: unknown }` - the contract deliberately promises no type, because the
 * cell type is set by the COLUMN, not by the schema. So the switch of `decimal` from a JSON number to a
 * JSON string produces NO `tsc` error: everything that used to receive `5` now
 * receives `"5.0000000000"` and compiles the same way. The consequences are runtime ones.
 *
 * ⛔ The decimal string canon is IMPORTED here (`shared/format/decimal.ts`,
 * `d9e75a82`), not written a second time. A second normalizer next to the first one
 * would drift from it, and divergence between two copies of one rule is exactly the
 * class of defects this switch fixes.
 *
 * ⚠ The module is PURE: value equality and display format do not depend on the grid, and
 * the grid is heavy in jsdom. They are verified without any render.
 */

/**
 * Decimal canon for a cell value typed as `unknown`.
 *
 * ⚠ `normalizeDecimal` accepts a string - and rightly so, since it describes the WIRE. But
 * a cell can legitimately hold a number too: `Int` and `Lookup` travel as numbers even after
 * the switch, and an older server could send a number for `decimal` as well. The
 * `number` -> string conversion is done here, in one place, not in every caller.
 */
function decimalOf(value: unknown): string | null {
  if (typeof value === 'string') return normalizeDecimal(value);

  // ⚠ `String(1e-7)` gives `'1e-7'`, and `normalizeDecimal` deliberately rejects that
  // (`decimal.ToString` with the invariant culture does not print exponents). So
  // the answer is `null` - "not a decimal", and the caller shows the value as is.
  // This is not a loss: before the switch the grid drew exactly `String(value)`.
  if (typeof value === 'number' && Number.isFinite(value)) return normalizeDecimal(String(value));

  return null;
}

/**
 * Whether two cell values are the SAME value.
 *
 * ⛔ A comparison of the VALUE, not of text or reference. `5`, `'5'` and
 * `'5.0000000000'` are one number written three ways, and all three
 * arrive in this system legitimately: the first from `Int`/`Lookup` columns and an older
 * server, the second is what the client just sent, the third is what the server returned
 * at the column scale. A text comparison would answer "different" for all three pairs,
 * and then "changed / not changed" would mean "changed" ALWAYS: a cell
 * would get an unsaved-edit mark on an empty spot and never lose
 * it.
 *
 * ⚠ `null` and `undefined` are merged: "no key" and "key with value `null`"
 * differ in the contract (`R-B4`), but not for the question "has the value changed" -
 * that difference is carried by a separate `isEmpty` flag, not by equality itself.
 *
 * ⚠ Non-numeric values are compared with `Object.is`: a string, a boolean and a date are
 * exactly what they arrived as, and need no normalization.
 */
export function sameCellValue(left: unknown, right: unknown): boolean {
  const a = left ?? null;
  const b = right ?? null;

  if (a === null || b === null) return a === b;

  const decimalA = decimalOf(a);
  const decimalB = decimalOf(b);

  // ⛔ "One is a number, the other is not" means DIFFERENT values, not a reason to compare them
  // as text: `'н/д'` and `0` must not become equal through `String()`.
  if (decimalA !== null || decimalB !== null) return decimalA === decimalB;

  return Object.is(a, b);
}

/**
 * Whether the column is TEXT (`CellDataType.String`): its value is a code, not a number.
 */
export function isTextColumnType(dataType: string | undefined): boolean {
  return dataType === 'String';
}

/**
 * Cell value equality TAKING THE COLUMN TYPE INTO ACCOUNT (`G1-06`).
 *
 * ⛔ `sameCellValue` reduces ANY string that looks like a number to the decimal canon,
 * and for a text column that is wrong: KVED `01.10`, contract
 * `0012`, postal index `01001` are codes, not numbers. `0012`->`12`, `1.10`->`1.1`,
 * `5`->`5.0` became "unchanged": the edit reached neither the store nor the PATCH,
 * and the grid showed a new value that does not exist on the server. Here a text
 * column compares strings VERBATIM; numeric, lookup and boolean columns work as
 * before, by value; a date by calendar date.
 *
 * @param dataType `undefined` - the type is unknown (the column is not in the slice): then
 * the earlier rule applies, `sameCellValue`.
 */
export function sameColumnValue(dataType: string | undefined, left: unknown, right: unknown): boolean {
  if (dataType === 'Date') return sameDateValue(left, right);

  if (isTextColumnType(dataType)) {
    const a = left ?? null;
    const b = right ?? null;
    if (typeof a === 'string' && typeof b === 'string') return a === b;
  }

  return sameCellValue(left, right);
}

/**
 * Cell value for the MACHINE: clipboard, list in a dialog, log.
 *
 * ⛔ Not `formatDecimal`: here digits must not be grouped and the
 * decimal separator must not be changed. Ctrl+C hands over text that Excel must read back
 * as a number, and Excel in the en locale would read `1 234,5` as text - so the copy
 * would stop being a copy.
 *
 * ⚠ But not `String(value)` either: after the switch to strings that would put
 * `5.0000000000` into the clipboard instead of `5` - formally the same number, in practice ten extra
 * zeros in every cell of the customer's sheet.
 */
export function cellText(value: unknown): string {
  if (value === null || value === undefined) return '';

  return decimalOf(value) ?? String(value);
}

/**
 * Cell value as the EDITOR receives it (`U-24`).
 *
 * ⛔ Measured on a live stand: the screen showed `610.5291`, while a double click
 * opened a field with `610.5291000000000000` (storage format `decimal(34,16)`), and
 * the cursor was at the end - so anything typed went AFTER sixteen zeros:
 * `123` gave `931.9250000000000000123`, which the server even "accepted". The person
 * saw one number but edited a different record.
 *
 * ⛔ The `normalizeDecimal` canon - and NOTHING more. Only trailing
 * zeros and leading zeros of the integer part are trimmed, i.e. the same number written differently.
 * A significant digit beyond `scale` (output of `Formula`/`Calculated`, `U-05`)
 * stays: there is neither rounding nor `Number` here.
 *
 * ⚠ WITHOUT digit grouping and without padding with zeros to `scale`, although the display
 * (`cellDisplay`) has both: a thousands separator in an input field is a character that
 * the person has to move the cursor around and that `coerce` would read as a decimal
 * comma (`1,234` -> `1.234`); and the format zeros are exactly the same flaw, just shorter.
 *
 * ⚠ A number (`Int` travels as a JSON number) and a non-decimal string (`'н/д'`, which the
 * server has not rejected yet) stay as they are: the operator edits what they entered.
 * Non-numeric columns are not touched at all.
 *
 * ⚠ This does not create a write: `captureEdit` compares the input with the cell from the SLICE
 * via `sameCellValue`, so `610.5291` against `610.5291000000000000` is
 * "unchanged", and no PATCH is sent.
 */
export function editorValueOf(value: unknown, column: ColumnDto): unknown {
  // ⚠ A date - without the storage midnight time: an editor field with
  // `2026-09-15T00:00:00` is read as a date-time, while the column is date-only.
  if (column.dataType === 'Date') return dateOnlyOf(value) ?? value;

  if (!isNumericColumn(column) || typeof value !== 'string') return value;

  return normalizeDecimal(value) ?? value;
}

/**
 * Column types whose value is shown as a NUMBER.
 *
 * ⚠ `Formula` and `Calculated` are deliberately next to `Decimal` here: their result is
 * the same `decimal` that arrives as the same string. They add no errors:
 * a value that is not decimal is returned by `cellDisplay` as text as is.
 *
 * ⛔ `Int` was added (`U-05`), and this is a fix, not an extension. An integer column
 * was drawn by whatever the grid itself does with a value - i.e. WITHOUT digit
 * grouping - while the neighbouring decimal in the same row had grouping. Two
 * presentations of a number in one table: `4242` and `4,242`. The operator reads them as different
 * quantities exactly when the columns are narrow and there are many numbers.
 *
 * ⚠ `Lookup` is NOT included here, although it carries a number: the cell holds
 * a `ValueRegistryEntryId` (`edits.coerce`), and a grouped `1,204` instead of the
 * entry name would be read as a measurement. Its template is `lookupCellDisplay`.
 */
const NumericColumnTypes: ReadonlySet<string> = new Set([
  'Decimal',
  'Int',
  'Formula',
  'Calculated',
]);

/** Whether to show this column's value as a number (for the grid's `cellTemplate`). */
export function isNumericColumn(column: ColumnDto): boolean {
  return NumericColumnTypes.has(column.dataType);
}

/**
 * What the operator sees in the cell.
 *
 * ⛔ Returns `''` for an empty cell - not `'0'`. "Not filled in" and "zero"
 * differ in the regulator's report, and showing the second instead of the first costs more than
 * any convenience.
 *
 * ⚠ The locale is the product's (`shared/format`), and no second rule is introduced here:
 * `en` → `1,234.5`, `ru`/`kk` → `1 234,5`.
 *
 * ⛔ ONE number presentation rule for the whole table (`U-05`): digit grouping by
 * locale plus AT LEAST `scale` decimal places. It is the same for a value
 * from the store, for a freshly entered one (`pendingStore` puts a string into the same
 * model) and for the totals row (`gridTotals` puts the sum into the same model, and
 * the column has one template). Until then three presentations coexisted in one table, and
 * the causes were different: an integer column had no template at all, and the decimal
 * display also TRUNCATED the value to `scale`.
 *
 * ⛔ The truncation is removed (`✎ 2026-09-23`, coordinator's clarification), and this
 * overrides the 2026-09-22 decision "exactly N digits - that is also the display rounding".
 * The basis is not taste but a server check: the scale is verified in
 * `ColumnDef.Validate` item 7 UNDER THE CONDITION `DataType == CellDataType.Decimal`,
 * i.e. a value of a decimal column longer than `scale` is not accepted by the server at all
 * (`ECR-CELL-0422`) - there display rounding did nothing. But for
 * `Formula`/`Calculated` there is no such check: the output is computed with the scale of the methodology
 * BINDING (`NumericPolicy.RoundOutput`, `binding.OutputScales`),
 * which is not obliged to equal the `Scale` of the receiving column. So display rounding
 * acted EXACTLY where the digits are real - and hid them. For emissions data
 * the loss of a significant digit is worse than an ugly column.
 *
 * ⚠ So `scale` here is the LOWER bound of the presentation (padding with zeros, like a cell
 * format in Excel), not the upper one. A value longer than the declared scale is a
 * mismatch between data and declaration; it stays fully visible, and that is
 * why whoever needs to see it, sees it.
 *
 * ⚠ A non-numeric value in a numeric column is shown as TEXT as is. This is how what
 * `coerce()` did not recognize as a number (`'н/д'`) gets into the grid: the server
 * will answer `ECR-CELL-0422`, and until then the operator must see exactly what
 * they entered, not an empty cell.
 */
export function cellDisplay(value: unknown, column: ColumnDto): string {
  if (value === null || value === undefined) return '';

  // ⛔ A date after reload was shown as `2026-09-15T00:00:00` -
  // the raw storage record. Now - `formatDate` (`shared/format`), in the same
  // format as the rest of the product. Unrecognized text - as is.
  if (column.dataType === 'Date') {
    const date = dateOnlyOf(value);

    return date === null ? String(value) : formatDate(date);
  }

  if (!isNumericColumn(column)) return String(value);

  return formatDecimal(value, undefined, undefined, displayPaddingOf(column.scale)) ?? String(value);
}

/**
 * `cellDisplay` with a one-column memo (`P2`).
 *
 * The same string is formatted twice for every drawn cell
 * (`cellTemplate` and the `title` hint in `cellProperties`) and again on every
 * scroll that brings the cell back into the visible area. The key is the raw value; the memo
 * is reset when the locale changes (the format depends on it) and does not grow without bound.
 *
 * ⚠ Strings only: values of another type (number, date object) are computed directly.
 */
export function cellDisplayMemo(column: ColumnDto): (value: unknown) => string {
  let locale = numberLocale();
  let memo = new Map<string, string>();

  return (value) => {
    if (typeof value !== 'string') return cellDisplay(value, column);

    const current = numberLocale();

    if (current !== locale || memo.size >= DisplayMemoLimit) {
      locale = current;
      memo = new Map();
    }

    const known = memo.get(value);
    if (known !== undefined) return known;

    const shown = cellDisplay(value, column);
    memo.set(value, shown);

    return shown;
  };
}

const DisplayMemoLimit = 8192;

/**
 * Calendar date `yyyy-MM-dd` from a `Date` cell record; `null` - not a date or
 * a date with a NON-zero time (we do not simplify it: that is already a different value).
 *
 * ⚠ The server returns `DateTime` at midnight (`2026-09-15T00:00:00`), the client sends
 * `2026-09-15`; both are the same date.
 */
export function dateOnlyOf(value: unknown): string | null {
  if (typeof value !== 'string') return null;

  const match = DateOnlyPattern.exec(value.trim());

  return match === null ? null : (match[1] ?? null);
}

const DateOnlyPattern = /^(\d{4}-\d{2}-\d{2})(?:[T ]00:00(?::00(?:\.0+)?)?(?:Z|[+-]00:00)?)?$/;

/**
 * Whether two `Date` cell values are the same date.
 *
 * ⛔ Without this, leaving the editor without changes (`2026-09-15` against
 * `2026-09-15T00:00:00` in the slice) would become an "edit" and mark the cell
 * as unsaved - the same class as `5` against `5.0000000000`.
 */
export function sameDateValue(left: unknown, right: unknown): boolean {
  const a = dateOnlyOf(left);
  const b = dateOnlyOf(right);

  return a !== null && b !== null ? a === b : sameCellValue(left, right);
}
