import { NaeSourceLevel } from '../nae/nodeAttributes';
import { localName } from './names';
import type { RegistryBatchItem, RegistryRow } from '@/features/registries/rows/api';
import type { PermitTypeColumn, PermitTypeTable } from '../api/types';
import { type PermitCellValue, type PermitColumn, type PermitColumnType, type PermitRow } from '../lib/columns';
import { parseLocaleDate, parseLocaleNumber } from '../lib/pasteRows';
import { optionsFor, scopeOf, type PickerSources } from '../lib/pickerScope';
import type { RowValues } from '../lib/rowForm';

/**
 * Permit screen model (PM-07): the server describes the type columns (`PermitTypeColumn`), and the PM-06 client modules
 * (`PermitDefTable`, `rowForm`, `pickerScope`, `pasteRows`) speak the `PermitColumn` language. Here — translation in both
 * directions; no requests and no React.
 *
 * ⚠ Table rows are written by the existing `entries/batch` of the `PRM_…` reference: the composition field is `PERMIT` (permit id),
 * values go as STRINGS (number — invariantly, date — `yyyy-MM-dd`, boolean — `true`/`false`, `Lookup` — record id).
 */
export const PermitParentField = 'PERMIT';

/** Table column: the client description and the server source (precision, list scope). */
export interface PermitField {
  readonly column: PermitColumn;
  readonly source: PermitTypeColumn;
}

/** Row from the server: client row, concurrency token, target record ids for `Lookup` and raw values. */
export interface LoadedRow {
  readonly row: PermitRow;
  readonly version: string;
  readonly lookupIds: Readonly<Record<string, string>>;
  readonly raw: Readonly<Record<string, string>>;
}

/** Row form values: all strings, as in input fields; `Lookup` — target record id, `Bool` — `true`/`false`. */
export type FormValues = Readonly<Record<string, string>>;

// Names — in `names.ts` and `unitLabels.ts` (without paste parsing; route budget, D-132); here — a re-export for existing imports.
export { localName } from './names';
export { unitLabels } from './unitLabels';

function columnType(source: PermitTypeColumn): PermitColumnType {
  switch (source.dataType) {
    case 'Int':
    case 'Decimal':
      return 'number';
    case 'Bool':
      return 'bool';
    case 'Date':
      return 'date';
    case 'Lookup':
      return source.listScope === 'TypeOnly' ? 'choice' : 'link';
    default:
      return 'text';
  }
}

function refOf(source: PermitTypeColumn): string | undefined {
  if (source.dataType !== 'Lookup') return undefined;
  if (source.listScope === 'SamePermitTable') {
    return source.siblingTableCode == null ? undefined : `${source.siblingTableCode} (this permit)`;
  }
  return source.listScope === 'SharedRegistry' ? (source.listRegistryCode ?? undefined) : undefined;
}

/** Table columns of the type in order. */
export function fieldsOf(table: PermitTypeTable, units: ReadonlyMap<number, string>): PermitField[] {
  return [...table.columns]
    .sort((a, b) => a.order - b.order)
    .map((source) => {
      const unit = source.unitId == null ? undefined : units.get(source.unitId);
      const ref = refOf(source);
      const column: PermitColumn = {
        code: source.code,
        label: localName(source.nameL10n) || source.code,
        type: columnType(source),
        unit,
        required: source.required,
        key: source.key,
        group: source.group ?? undefined,
        ref,
        choices: source.listScope === 'TypeOnly' ? (source.choices ?? []) : undefined,
      };
      return { column, source };
    });
}

/** Whether the column is a record reference (`Lookup`): its value in the batch is the target id. */
export function isLookup(column: PermitColumn): boolean {
  return column.type === 'choice' || column.type === 'link';
}

function cellOf(column: PermitColumn, raw: string, display: string | null): PermitCellValue {
  if (raw === '') return null;
  switch (column.type) {
    case 'number': {
      const value = Number(raw);
      return Number.isFinite(value) ? value : null;
    }
    case 'bool':
      return raw === 'true';
    case 'date':
      return raw.slice(0, 10);
    case 'choice':
    case 'link':
      return display != null && display !== '' ? display : raw;
    default:
      return raw;
  }
}

/** Server row → table row. */
export function loadRow(fields: readonly PermitField[], source: RegistryRow): LoadedRow {
  const values: Record<string, PermitCellValue> = {};
  const lookupIds: Record<string, string> = {};
  const raw: Record<string, string> = {};

  for (const { column } of fields) {
    const entry = source.values[column.code];
    const text = entry?.value ?? '';
    raw[column.code] = text;
    if (isLookup(column) && text !== '') lookupIds[column.code] = text;
    values[column.code] = cellOf(column, text, entry?.display ?? null);
  }

  return { row: { id: String(source.id), ...values }, version: source.version, lookupIds, raw };
}

/** Initial form values: for a new row — empty (`Bool` — `false`), for an existing one — from the server. */
export function initialForm(fields: readonly PermitField[], loaded?: LoadedRow): FormValues {
  const form: Record<string, string> = {};
  for (const { column } of fields) {
    const raw = loaded?.raw[column.code] ?? '';
    form[column.code] = column.type === 'bool' ? (raw === 'true' ? 'true' : 'false') : column.type === 'date' ? raw.slice(0, 10) : raw;
  }
  return form;
}

/** Form field error: what exactly is wrong (the text — from the catalog, decided by the form). */
export type FieldProblem = 'notNumber' | 'notInteger' | 'notDate';

/** Whether the column value in the form is readable; empty — always so (required-ness is counted by `validateRow`). */
export function fieldProblem(field: PermitField, text: string): FieldProblem | null {
  const value = text.trim();
  if (value === '') return null;

  if (field.column.type === 'number') {
    const parsed = parseLocaleNumber(value);
    if (parsed === null) return 'notNumber';
    return field.source.dataType === 'Int' && !Number.isInteger(parsed) ? 'notInteger' : null;
  }
  if (field.column.type === 'date') return parseLocaleDate(value) === null ? 'notDate' : null;
  return null;
}

/** Form values → values for `validateRow` (number parsed, `Lookup` — label by id). */
export function toRowValues(
  fields: readonly PermitField[],
  form: FormValues,
  labelOfId: (column: PermitColumn, id: string) => string | null,
): RowValues {
  const values: Record<string, PermitCellValue> = {};
  for (const { column } of fields) {
    const text = (form[column.code] ?? '').trim();
    if (text === '') {
      values[column.code] = null;
    } else if (column.type === 'number') {
      values[column.code] = parseLocaleNumber(text);
    } else if (column.type === 'bool') {
      values[column.code] = text === 'true';
    } else if (isLookup(column)) {
      values[column.code] = labelOfId(column, text) ?? text;
    } else if (column.type === 'date') {
      values[column.code] = parseLocaleDate(text) ?? text;
    } else {
      values[column.code] = text;
    }
  }
  return values;
}

/** Writing a form value for the batch: number — invariantly, date — ISO, the rest as is. */
export function wireValue(field: PermitField, text: string): string {
  const value = text.trim();
  if (value === '') return '';
  if (field.column.type === 'number') return String(parseLocaleNumber(value) ?? value);
  if (field.column.type === 'date') return parseLocaleDate(value) ?? value;
  return value;
}

/** Batch for a new row: empty values are not sent, the composition field — permit id; the code is assigned by the server. */
export function newRowItem(
  clientRowId: string,
  permitId: number,
  fields: readonly PermitField[],
  form: FormValues,
): RegistryBatchItem {
  const values: Record<string, string> = { [PermitParentField]: String(permitId) };
  for (const field of fields) {
    // A new row does not get a retired field: not from the form, a paste, or an undone deletion.
    if (field.source.isRetired === true) continue;
    const sent = wireValue(field, form[field.column.code] ?? '');
    if (sent !== '') values[field.column.code] = sent;
  }
  return { clientRowId, op: 'upsert', id: null, code: null, baseVersion: null, values };
}

/**
 * Batch for an existing row: only changed fields, cleared — `null`; `baseVersion` — the token with which the row was opened (a foreign
 * change the server will name `entryChanged`). Nothing changed — `null`.
 */
export function updateRowItem(
  clientRowId: string,
  loaded: LoadedRow,
  fields: readonly PermitField[],
  form: FormValues,
  original: FormValues,
): RegistryBatchItem | null {
  const values: Record<string, string | null> = {};
  for (const field of fields) {
    const code = field.column.code;
    const now = wireValue(field, form[code] ?? '');
    const before = wireValue(field, original[code] ?? '');
    if (now !== before) values[code] = now === '' ? null : now;
  }
  if (Object.keys(values).length === 0) return null;
  return { clientRowId, op: 'upsert', id: Number(loaded.row.id), code: null, baseVersion: loaded.version, values };
}

/** Row delete batch. */
export function deleteRowItem(clientRowId: string, loaded: LoadedRow): RegistryBatchItem {
  return { clientRowId, op: 'delete', id: Number(loaded.row.id), code: null, baseVersion: loaded.version, values: null };
}

/** Total of the main column for the "Σ …" row (the server returns `total` as a string). */
export function totalSums(totalColumnCode: string | null, total: string | null): Readonly<Record<string, number>> {
  if (totalColumnCode === null || total === null) return {};
  const value = Number(total);
  return Number.isFinite(value) ? { [totalColumnCode]: value } : {};
}

/** Picker values: labels for `optionsFor` and record ids by label. */
export interface PickerData {
  readonly sources: PickerSources;
  /** `registry code → (label → id)`; key `permit:<table code>` — rows of the sibling table of this permit. */
  readonly ids: Readonly<Record<string, ReadonlyMap<string, string>>>;
}

/** Key in {@link PickerData.ids} for a reference column (`null` — not a reference). */
export function pickerKey(column: PermitColumn, source: PermitTypeColumn): string | null {
  if (!isLookup(column)) return null;
  if (scopeOf(column) === 'permit') return source.siblingTableCode == null ? null : `permit:${source.siblingTableCode}`;
  return source.listRegistryCode ?? null;
}

/**
 * Level by which the shared list of a reference column is narrowed (`null` — no narrowing). Permit types do not set the level,
 * so the rule is client-side: a column on the NAE tree (role `nae.tree`, code — from the server) offers only source nodes (`SRC`), without regions, districts, sites
 * (human 05.11: "only nae must be"). The server keeps its own check.
 */
export function pickerLevel(source: PermitTypeColumn, naeRegistryCode: string | null): string | null {
  return source.listScope === 'SharedRegistry' && naeRegistryCode !== null && source.listRegistryCode === naeRegistryCode
    ? NaeSourceLevel
    : null;
}

/** Column choice options: label + record id; a label without an id in the registry is dropped (it cannot be written). */
export function pickerOptions(
  field: PermitField,
  data: PickerData,
): { readonly value: string; readonly label: string }[] {
  const key = pickerKey(field.column, field.source);
  const ids = key === null ? undefined : data.ids[key];
  return optionsFor(field.column, data.sources).flatMap((option) => {
    const id = ids?.get(option.label);
    return id === undefined ? [] : [{ value: id, label: option.label }];
  });
}

/** Label by id among the column options. */
export function labelOfId(field: PermitField | undefined, data: PickerData, id: string): string | null {
  if (field === undefined) return null;
  return pickerOptions(field, data).find((option) => option.value === id)?.label ?? null;
}
