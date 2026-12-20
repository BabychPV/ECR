import type { PermitTypeColumn, PermitTypeTable } from '@/features/permits/api/types';

/*
 * Pure operations of the permit-type designer dialogs (Permits, PM-08c): codes, column
 * drafts, table assembly and the "12 months" series. No React and no network here — this is what the
 * tests prove by mutations (key, code uniqueness, series composition).
 *
 * ⛔ The code rules mirror the server (`EcrCode.Pattern`, `PermitHeaderFields`): Latin letters,
 * digits, underscore, first character a letter, up to 64; comparison is case-insensitive
 * (`StringComparer.OrdinalIgnoreCase` in `PermitTypeDefinitionValidator`). The client does not
 * replace server validation, it only keeps the person from typing what the server would reject.
 */

/** Length of a configuration entity code (`EcrCode.Pattern`). */
export const MaxCodeLength = 64;

/** Code reserved for the permit reference in every table (`PermitHeaderFields.PermitFieldCode`). */
export const ReservedColumnCode = 'PERMIT';

/** Column types that can be created from the dialogs; `Lookup` is configured in the column inspector. */
export const SimpleColumnKinds = ['String', 'Decimal', 'Int', 'Date', 'Bool'] as const;

/** Column type the dialog can create. */
export type SimpleColumnKind = (typeof SimpleColumnKinds)[number];

/** Whether the type carries a unit of measure. */
export function isNumericKind(dataType: string): boolean {
  return dataType === 'Decimal' || dataType === 'Int';
}

/** Style of composing a code from a name. */
export type CodeStyle = 'snake' | 'pascal';

/** Words of a name: only Latin letters and digits, the rest is a separator. */
function wordsOf(name: string): string[] {
  return name.split(/[^A-Za-z0-9]+/).filter((word) => word.length > 0);
}

/**
 * Code from a name: "Water body" → `Water_body` (column) or `WaterBody` (table).
 *
 * ⚠ A name without a single Latin letter or digit (Cyrillic only) yields `fallback`: the code must
 * exist, and inventing a transliteration here would bake a language table into the dialog.
 * ⚠ The first character is a letter: a code starting with a digit gets the prefix `fallback_`.
 */
export function codeFromName(
  name: string,
  style: CodeStyle,
  fallback: string,
  maxLength: number = MaxCodeLength,
): string {
  const words = wordsOf(name);
  const joined =
    style === 'pascal'
      ? words.map((word) => word.charAt(0).toUpperCase() + word.slice(1)).join('')
      : words.join('_');

  let code = joined.length === 0 ? fallback : joined;
  if (!/^[A-Za-z]/.test(code)) code = `${fallback}_${code}`;

  return code.slice(0, Math.max(1, maxLength)).replace(/_+$/, '') || fallback;
}

/**
 * A code not yet among `existing` (case-insensitive); a collision appends `_2`, `_3` …
 *
 * ⛔ Case-insensitive comparison — as on the server: `January` and `JANUARY` are one column to it.
 */
export function uniqueCode(
  base: string,
  existing: Iterable<string>,
  maxLength: number = MaxCodeLength,
): string {
  const taken = new Set<string>();
  for (const code of existing) taken.add(code.toLowerCase());

  const first = base.slice(0, maxLength);
  if (!taken.has(first.toLowerCase())) return first;

  for (let n = 2; ; n += 1) {
    const suffix = `_${String(n)}`;
    const candidate = base.slice(0, Math.max(1, maxLength - suffix.length)) + suffix;
    if (!taken.has(candidate.toLowerCase())) return candidate;
  }
}

/** Table registry code: `PRM_<type>_<table>` (`PermitHeaderFields.TableRegistryCode`). */
export function tableRegistryCode(typeCode: string, tableCode: string): string {
  return `PRM_${typeCode}_${tableCode}`;
}

/** How many characters remain for the table code so that its registry code fits in 64. */
export function maxTableCodeLength(typeCode: string): number {
  return Math.max(1, MaxCodeLength - tableRegistryCode(typeCode, '').length);
}

/** Column draft in the dialog form. */
export interface DraftColumn {
  /** Stable key of the form row (not the code: the code is not known yet). */
  readonly id: string;

  /** Name the person sees and edits (English or the first available). */
  readonly name: string;

  /** Source names per language; `null` — the column is new. */
  readonly nameL10n: Readonly<Record<string, string>> | null;
  readonly dataType: string;
  readonly unitId: number | null;
  readonly required: boolean;
  readonly key: boolean;

  /** Column the draft was copied from: keeps the code, group, precision and list settings. */
  readonly base: PermitTypeColumn | null;
}

let draftSequence = 0;

/** New form row key. */
export function newDraftId(): string {
  draftSequence += 1;

  return `draft-${String(draftSequence)}`;
}

/** Empty text column. */
export function emptyDraftColumn(overrides: Partial<DraftColumn> = {}): DraftColumn {
  return {
    id: newDraftId(),
    name: '',
    nameL10n: null,
    dataType: 'String',
    unitId: null,
    required: false,
    key: false,
    base: null,
    ...overrides,
  };
}

/** Column name for display: English, otherwise the first non-empty. */
export function displayName(names: Readonly<Record<string, string>>): string {
  const en = names['en'];
  if (en !== undefined && en.length > 0) return en;

  return Object.values(names).find((value) => value.length > 0) ?? '';
}

/** Draft from a column of an existing table ("copy of another table"). */
export function draftFromColumn(column: PermitTypeColumn): DraftColumn {
  return {
    id: newDraftId(),
    name: displayName(column.nameL10n),
    nameL10n: column.nameL10n,
    dataType: column.dataType,
    unitId: column.unitId,
    required: column.required,
    key: column.key,
    base: column,
  };
}

/** Result of validating the wizard columns. */
export type ColumnsProblem =
  | { readonly kind: 'unnamed'; readonly index: number }
  | { readonly kind: 'noKey' };

/**
 * Validation of the "Columns" step: every column has a name, at least one is a key.
 *
 * ⛔ Without a key a row would have no address: the server refuses with `tableWithoutKey`, and the wizard does not
 * wait for the refusal (mockup: "Mark at least one column as Key").
 */
export function validateColumns(columns: readonly DraftColumn[]): ColumnsProblem | null {
  const unnamed = columns.findIndex((column) => column.name.trim().length === 0);
  if (unnamed >= 0) return { kind: 'unnamed', index: unnamed };
  if (!columns.some((column) => column.key)) return { kind: 'noKey' };

  return null;
}

/** Names of key columns for the "Unique row: Permit + …" line. */
export function keyColumnNames(columns: readonly DraftColumn[]): string[] {
  return columns.filter((column) => column.key).map((column) => column.name.trim());
}

/** Labels of a new column: old languages stay only if the name was not changed. */
function namesOf(draft: DraftColumn): Record<string, string> {
  const name = draft.name.trim();
  if (draft.nameL10n !== null && displayName(draft.nameL10n) === name) return { ...draft.nameL10n };

  return { en: name };
}

/**
 * Request column from a draft.
 *
 * ⚠ A key column is always required (contract `PermitTypeColumnDto.Required`).
 * ⚠ Precision and scale remain only in `Decimal` and only together; list settings
 * pass only into `Lookup`, and the server derives the hidden `TypeOnly` registry itself.
 */
export function buildColumn(
  draft: DraftColumn,
  order: number,
  usedCodes: Set<string>,
): PermitTypeColumn {
  const base = draft.base;
  const code =
    base !== null
      ? base.code
      : uniqueCode(codeFromName(draft.name, 'snake', 'Column'), usedCodes);
  usedCodes.add(code);

  const decimalBase = draft.dataType === 'Decimal' && base?.dataType === 'Decimal' ? base : null;
  const precision = decimalBase?.precision ?? null;
  const lookupBase = draft.dataType === 'Lookup' && base?.dataType === 'Lookup' ? base : null;

  return {
    code,
    nameL10n: namesOf(draft),
    dataType: draft.dataType,
    unitId: isNumericKind(draft.dataType) ? draft.unitId : null,
    required: draft.required || draft.key,
    key: draft.key,
    group: base?.group ?? null,
    precision,
    scale: precision === null ? null : (decimalBase?.scale ?? null),
    listScope: lookupBase?.listScope ?? null,
    listRegistryCode: lookupBase?.listScope === 'TypeOnly' ? null : (lookupBase?.listRegistryCode ?? null),
    siblingTableCode: lookupBase?.siblingTableCode ?? null,
    choices: lookupBase?.choices ?? null,
    order,
  };
}

/** What is assembled into a table. */
export interface NewTableInput {
  readonly typeCode: string;
  readonly nameEn: string;
  readonly nameRu: string;
  readonly columns: readonly DraftColumn[];

  /** Codes of tables the type already has. */
  readonly existingTableCodes: readonly string[];
}

/** Code of a new table: PascalCase from the name, unique, with headroom for the registry code. */
export function newTableCode(
  typeCode: string,
  nameEn: string,
  existingTableCodes: readonly string[],
): string {
  const max = maxTableCodeLength(typeCode);

  return uniqueCode(codeFromName(nameEn, 'pascal', 'Table', max), existingTableCodes, max);
}

/**
 * New type table from the wizard columns.
 *
 * ⚠ Codes of non-copied columns are issued sequentially and uniquely within the table (together
 * with the reserved `PERMIT`); copied ones keep their own.
 */
export function buildNewTable(input: NewTableInput): PermitTypeTable {
  const used = new Set<string>([ReservedColumnCode.toLowerCase()]);
  for (const draft of input.columns) {
    if (draft.base !== null) used.add(draft.base.code.toLowerCase());
  }

  const names: Record<string, string> = { en: input.nameEn.trim() };
  if (input.nameRu.trim().length > 0) names['ru'] = input.nameRu.trim();

  return {
    code: newTableCode(input.typeCode, input.nameEn, input.existingTableCodes),
    nameL10n: names,
    order: input.existingTableCodes.length + 1,
    columns: input.columns.map((draft, index) => buildColumn(draft, index + 1, used)),
    rules: [],
  };
}

/** Month-series group (group code; shown as is). */
export const MonthGroupCode = 'Estimated_volume_by_month';

const MonthNames: readonly (readonly [string, string, string])[] = [
  ['January', 'Январь', 'Қаңтар'],
  ['February', 'Февраль', 'Ақпан'],
  ['March', 'Март', 'Наурыз'],
  ['April', 'Апрель', 'Сәуір'],
  ['May', 'Май', 'Мамыр'],
  ['June', 'Июнь', 'Маусым'],
  ['July', 'Июль', 'Шілде'],
  ['August', 'Август', 'Тамыз'],
  ['September', 'Сентябрь', 'Қыркүйек'],
  ['October', 'Октябрь', 'Қазан'],
  ['November', 'Ноябрь', 'Қараша'],
  ['December', 'Декабрь', 'Желтоқсан'],
];

/**
 * Twelve month columns of one group.
 *
 * ⛔ Exactly 12, in calendar order, `Decimal`, optional, non-key, with one unit
 * and group — the wide table (31 columns) and the "months = year" check rest on this.
 * ⚠ Codes are made unique against those already in the table: the second call gives `January_2`.
 */
export function buildMonthColumns(input: {
  readonly unitId: number | null;
  readonly group: string;
  readonly existingCodes: readonly string[];
  readonly startOrder: number;
}): PermitTypeColumn[] {
  const used = new Set<string>([
    ReservedColumnCode.toLowerCase(),
    ...input.existingCodes.map((code) => code.toLowerCase()),
  ]);

  return MonthNames.map(([en, ru, kz], index) => {
    const code = uniqueCode(en, used);
    used.add(code.toLowerCase());

    return {
      code,
      nameL10n: { en, ru, kz },
      dataType: 'Decimal',
      unitId: input.unitId,
      required: false,
      key: false,
      group: input.group,
      precision: null,
      scale: null,
      listScope: null,
      listRegistryCode: null,
      siblingTableCode: null,
      choices: null,
      order: input.startOrder + index,
    };
  });
}
