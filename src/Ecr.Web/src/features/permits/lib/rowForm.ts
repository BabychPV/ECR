// Consumer: PM-07 (permit pages: row form, paste from Excel, wide table).
import { isEmptyCell, type PermitCellValue, type PermitColumn } from './columns';

/**
 * Validation of the permit table row form (PM-06). A mirror of the mockup row form `save()`
 * (`docs/design/permits/screens-permits.js`): required first, then a composite key duplicate.
 * The server checks the same; this check gives the answer before sending.
 */

export type RowValues = Readonly<Record<string, PermitCellValue>>;

export type RowFormErrors =
  | { readonly ok: true }
  | { readonly ok: false; readonly kind: 'required'; readonly missing: readonly string[] }
  | { readonly ok: false; readonly kind: 'duplicate'; readonly keyColumns: readonly string[] };

/**
 * Required columns entered by a person, not derived: `derived` is read from the linked entry.
 */
export function requiredColumns(columns: readonly PermitColumn[]): PermitColumn[] {
  return columns.filter((column) => column.required === true && column.derived !== true);
}

/** Columns of the row composite key. */
export function keyColumns(columns: readonly PermitColumn[]): PermitColumn[] {
  return columns.filter((column) => column.key === true);
}

/**
 * Key value for comparison: `null`/empty → `''`, otherwise `String(...)` without surrounding spaces.
 * ⚠ The mockup wrote `String(v || '')`, and the number `0` became `''` — two rows with key `0` and an empty
 * key would be considered identical. Here `0` stays `'0'`, and `false` — `'false'`.
 */
export function keyPart(value: PermitCellValue): string {
  return isEmptyCell(value) ? '' : String(value).trim();
}

function sameKey(keys: readonly PermitColumn[], a: RowValues, b: RowValues): boolean {
  return keys.every((key) => keyPart(a[key.code]) === keyPart(b[key.code]));
}

/**
 * Validates the entered row values.
 *
 * @param existing table rows of this permit that are already saved
 * @param editing the row being edited (a reference from `existing`): does not conflict with itself
 *
 * Required are checked first and abort the check (as in the mockup): a key duplicate in which
 * the key fields are not yet filled tells the person nothing.
 */
export function validateRow(
  columns: readonly PermitColumn[],
  values: RowValues,
  existing: readonly RowValues[] = [],
  editing?: RowValues | undefined,
): RowFormErrors {
  const missing = requiredColumns(columns)
    .filter((column) => isEmptyCell(values[column.code]))
    .map((column) => column.code);
  if (missing.length > 0) return { ok: false, kind: 'required', missing };

  const keys = keyColumns(columns);
  if (keys.length > 0 && existing.some((row) => row !== editing && sameKey(keys, row, values))) {
    return { ok: false, kind: 'duplicate', keyColumns: keys.map((key) => key.code) };
  }

  return { ok: true };
}
