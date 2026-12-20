/**
 * Shared permit table types (PM-06). Mockup: `docs/design/permits/screens-permits.js`
 * (`col()`, `TYPES_LIST`). Pure types without dependencies: they are read by helper functions in `lib/`,
 * and components in `table/`, and (later) forms and wizards.
 */

/** Permit table column type — exactly the eight constructor types from the mockup. */
export type PermitColumnType =
  | 'text'
  | 'localizedText'
  | 'longText'
  | 'number'
  | 'date'
  | 'bool'
  | 'choice'
  | 'link';

/** Description of one column. `ref` — the reference list/table from which `link` takes its value. */
export interface PermitColumn {
  readonly code: string;
  readonly label: string;
  readonly type: PermitColumnType;
  /** Unit of measure (for `number`, sometimes for text: "km"). */
  readonly unit?: string | undefined;
  readonly required?: boolean | undefined;
  /** The column is part of the row's composite key (uniqueness within the permit). */
  readonly key?: boolean | undefined;
  /** The value is read from the linked record (`Substance.Code`) and is not entered. */
  readonly derived?: boolean | undefined;
  /** Name of the column group (collapsing a wide table). */
  readonly group?: string | undefined;
  /** For `link`: `Substances` (shared registry) or `StoragePlaces (this permit)` (permit table). */
  readonly ref?: string | undefined;
  /** For `choice`: list values that belong only to this permit type. */
  readonly choices?: readonly string[] | undefined;
}

/** Cell value: number, string, yes/no, ISO date string or empty. */
export type PermitCellValue = string | number | boolean | null | undefined;

/** Permit table row: `id` + values by column codes. */
export interface PermitRow {
  readonly id: string;
  readonly [code: string]: PermitCellValue;
}

/** Empty cell value: `null`, `undefined` or a string of only spaces. */
export function isEmptyCell(value: PermitCellValue): boolean {
  return value === null || value === undefined || (typeof value === 'string' && value.trim() === '');
}
