import { localized } from '@/shared/i18n/localized';

/** A sheet in readiness responses: code, name in catalog languages (a flat `{language: text}` dictionary), copy number. */
export interface SheetNameSource {
  readonly sheetCode: string;
  readonly sheetName: Readonly<Record<string, string>>;
  readonly copyOrdinal: number;
}

/**
 * Sheet code with a copy number ("F1 #2").
 */
export function sheetCodeLabel(sheet: Pick<SheetNameSource, 'sheetCode' | 'copyOrdinal'>): string {
  return sheet.copyOrdinal > 1 ? `${sheet.sheetCode} #${String(sheet.copyOrdinal)}` : sheet.sheetCode;
}

/**
 * Sheet name for a person — the same as on the document tabs, with a copy number; no name in the catalog — the code.
 *
 * ⚠ The server returns the name as a FLAT dictionary (`{"en":"…"}`), while `localized()` reads the `{values}` wrapper: passing the dictionary
 * directly always yields empty and shows only the code (b78, "Submitted, not approved").
 */
export function sheetDisplayName(sheet: SheetNameSource): string {
  const name = localized({ values: sheet.sheetName }).trim();
  if (name === '') return sheetCodeLabel(sheet);
  return sheet.copyOrdinal > 1 ? `${name} #${String(sheet.copyOrdinal)}` : name;
}
