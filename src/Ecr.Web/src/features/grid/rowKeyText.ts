import { t } from '@/shared/i18n';

/** Key of a user-added row: a GUID without dashes (32 hex) - says nothing to a person. */
export const OpaqueRowKey = /^[0-9a-f]{24,}$/i;

/** Whether this is a service key (GUID) rather than a short template row code ("LTD-A01"). */
export function isOpaqueRowKey(rowKey: string): boolean {
  return OpaqueRowKey.test(rowKey);
}

/**
 * ✎ integ-row-label-messages: a human-readable string by key. A short code ("LTD-A02") - as is; a service GUID - "Row N"
 * (the on-screen number, 1-based), and without a number - "this row": we never show raw 32 characters in text.
 */
export function rowKeyText(rowKey: string, ordinal?: number | null): string {
  if (!isOpaqueRowKey(rowKey)) return rowKey;

  return typeof ordinal === 'number' ? `${t('grid.rowLabelHeader')} ${String(ordinal)}` : t('permits.history.rowUnknown');
}

/**
 * ✎ DOCUX: a row label at the START of a line or chip - capitalized ("Row 18"). The same key "row {n}" also stands mid-
 * sentence (permission history), so the catalog stays small, and the display place does the capitalizing.
 */
export function atLineStart(text: string): string {
  return text.length === 0 ? text : text.charAt(0).toLocaleUpperCase() + text.slice(1);
}

/** Substitutions of server messages that hold row keys (`RowKeyText.KeyParameters` on the server). */
const RowKeyParams: readonly string[] = ['rowKey', 'rowKeys', 'sourceRow', 'row'];

/** A service key inside text (comma-separated list): boundaries - not a letter/digit. */
const OpaqueRowKeyInText = /(?<![0-9A-Za-z])[0-9a-f]{24,}(?![0-9A-Za-z])/gi;

/**
 * Substitutions for a catalog template: service row keys in `rowKey`/`rowKeys`/`sourceRow` replaced by the mark
 * "(added by a user)" (`row.addedByUser`) - as the server does (`RowKeyText.Humanize`); the rest - unchanged.
 */
export function humanRowKeyParams(params: Record<string, string>): Record<string, string> {
  let result: Record<string, string> | null = null;
  for (const name of RowKeyParams) {
    const value = params[name];
    if (value === undefined || !new RegExp(OpaqueRowKeyInText.source, 'i').test(value)) continue;

    result ??= { ...params };
    result[name] = value.replace(OpaqueRowKeyInText, t('row.addedByUser'));
  }

  return result ?? params;
}
