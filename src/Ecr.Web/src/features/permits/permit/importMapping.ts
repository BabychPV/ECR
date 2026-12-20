import type { PermitField } from './model';

/*
 * Mapping file columns to the permit table's columns ("Paste from Excel…" / "Import file…", human 06.11: file layouts
 * differ). Without React and requests.
 *
 * - With a header: first the table's saved mapping (server, shared by all: normalized header → column code), then
 *   auto-mapping by header (column name in any catalog language OR code). Each table column - to at most one
 *   file column (the first wins); the rest - "ignore".
 * - Without a header: by order (file column N → table column N), extras on the right - "ignore". The person changes both variants
 *   in the dialog.
 * - An unmapped table column stays empty.
 */

/** Mapping: for each file column - the table column code or `null` ("ignore"). */
export type ColumnMapping = readonly (string | null)[];

/**
 * Header as a mapping key: NFKC, lower case, only letters and digits. The server normalizes the same way
 * (`PermitImportTables.NormalizeHeader`), so the saved mapping is found for any spelling.
 */
export function normalizeHeader(text: string): string {
  return text.normalize('NFKC').toLowerCase().replace(/[^\p{L}\p{N}]/gu, '');
}

/** Keys by which a table column is recognized in a header: the name in each language, the screen label and the code. */
function fieldKeys(field: PermitField): Set<string> {
  const keys = new Set<string>();
  for (const name of [...Object.values(field.source.nameL10n), field.column.label, field.column.code]) {
    const key = normalizeHeader(name);
    if (key !== '') keys.add(key);
  }
  return keys;
}

/** Table column for a header: saved mapping, then name/code; `null` - not recognized. */
function matchHeader(
  header: string,
  fields: readonly PermitField[],
  saved: Readonly<Record<string, string>>,
  keys: readonly Set<string>[],
): string | null {
  const key = normalizeHeader(header);
  if (key === '') return null;
  const stored = saved[key];
  if (stored !== undefined && fields.some((field) => field.column.code === stored)) return stored;
  const index = keys.findIndex((set) => set.has(key));
  return index < 0 ? null : (fields[index]?.column.code ?? null);
}

/** Auto-mapping by header (saved → name/code); a table column is taken once - by the first file column. */
export function autoMapping(
  headers: readonly string[],
  fields: readonly PermitField[],
  saved: Readonly<Record<string, string>> = {},
): ColumnMapping {
  const keys = fields.map(fieldKeys);
  const taken = new Set<string>();
  return headers.map((header) => {
    const code = matchHeader(header, fields, saved, keys);
    if (code === null || taken.has(code)) return null;
    taken.add(code);
    return code;
  });
}

/** Without a header: file column N → table column N; extras on the right - "ignore". */
export function orderMapping(width: number, fields: readonly PermitField[]): ColumnMapping {
  return Array.from({ length: width }, (_, index) => fields[index]?.column.code ?? null);
}

/**
 * Whether the first row looks like a header: at least half of the non-empty cells (and at least one) are recognized as a name or code
 * of a table column or as a saved header. Data ("Outfall C", "5,5") is not recognized.
 */
export function looksLikeHeader(
  first: readonly string[],
  fields: readonly PermitField[],
  saved: Readonly<Record<string, string>> = {},
): boolean {
  const cells = first.filter((cell) => cell.trim() !== '');
  if (cells.length === 0) return false;
  const keys = fields.map(fieldKeys);
  const hits = cells.filter((cell) => matchHeader(cell, fields, saved, keys) !== null).length;
  return hits > 0 && hits * 2 >= cells.length;
}

/** What prevents applying the mapping: required unmapped columns and columns mapped twice. */
export interface MappingProblems {
  /** Required table columns that got no file column (except those derived from NAE). */
  readonly missingRequired: readonly string[];
  /** Table columns mapped to several file columns. */
  readonly duplicated: readonly string[];
}

/**
 * Mapping validation. `derivable` - Region/Area columns that the server derives from the NAE source: they are not "missing" if
 * at least one NAE column (`naeColumns`) is mapped.
 */
export function mappingProblems(
  mapping: ColumnMapping,
  fields: readonly PermitField[],
  derivable: readonly string[] = [],
  naeColumns: readonly string[] = [],
): MappingProblems {
  const used = mapping.filter((code): code is string => code !== null);
  const naeMapped = naeColumns.some((code) => used.includes(code));
  const missingRequired = fields
    .filter((field) => field.column.required === true && !used.includes(field.column.code))
    .filter((field) => !(naeMapped && derivable.includes(field.column.code)))
    .map((field) => field.column.code);
  const duplicated = [...new Set(used.filter((code, index) => used.indexOf(code) !== index))];
  return { missingRequired, duplicated };
}

/** File rows → rows in the table's column order (an unmapped column - an empty cell). */
export function mappedLines(
  lines: readonly (readonly string[])[],
  mapping: ColumnMapping,
  fields: readonly PermitField[],
): string[][] {
  const source = fields.map((field) => mapping.indexOf(field.column.code));
  return lines.map((line) => source.map((index) => (index < 0 ? '' : (line[index] ?? ''))));
}

/**
 * Mapping for saving: normalized header → column code (only mapped and non-empty headers). The server normalizes
 * the keys once more.
 */
export function mappingToSave(headers: readonly string[], mapping: ColumnMapping): Record<string, string> {
  const result: Record<string, string> = {};
  headers.forEach((header, index) => {
    const code = mapping[index];
    const key = normalizeHeader(header);
    if (code != null && key !== '') result[key] = code;
  });
  return result;
}
