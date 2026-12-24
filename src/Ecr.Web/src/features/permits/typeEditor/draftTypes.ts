import type { PermitTypeColumn, PermitTypeRule, PermitTypeTable } from '../api/types';

/* Shared model types and constants (no dependencies on the rest of typeEditor, so that modules do not go in circles). */

/** Working copy: everything that `PUT` replaces. */
export interface TypeDraft {
  readonly nameL10n: Readonly<Record<string, string>>;
  readonly category: string;
  readonly rules: readonly PermitTypeRule[];
  readonly tables: readonly PermitTypeTable[];
  /** Fields of the permit header; what a field means is its `systemRole`. */
  readonly headerFields: readonly PermitTypeColumn[];
}

/** Column types the server accepts. */
export const ColumnDataTypes = ['String', 'Int', 'Decimal', 'Bool', 'Date', 'Lookup'] as const;
export type ColumnDataType = (typeof ColumnDataTypes)[number];

/** Scope of a reference column's list (values are the contract strings `PermitListScope`). */
export const ListScopes = {
  shared: 'SharedRegistry',
  type: 'TypeOnly',
  permit: 'SamePermitTable',
} as const;
export type ListScopeKey = keyof typeof ListScopes;

/** Code of the permit reference column in tables — reserved by the server. */
export const ReservedColumnCode = 'PERMIT';

/** Mirror of the server's `EcrCode.Pattern`: a letter, then letters/digits/underscores, up to 64. */
const CodePattern = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;

/** Whether the code is valid for a table, column, group and check. */
export function isValidCode(code: string | null | undefined): code is string {
  return typeof code === 'string' && CodePattern.test(code);
}
