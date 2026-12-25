import { columnGrouping, formatDecimalReadable, plainDecimal, type DecimalGrouping } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import type { AirAddedColumn, AirLimitsPermit, AirScopeFields, AirSource, AirSubstance } from './airTypes';

/*
 * Model of the «Air limits» card (NAE plan N3): source type label, dash for empty, search. Pure, no React.
 */

/** Dash for an empty value (decimals arrive as strings and are shown as is — no rounding, `t/year` in full). */
export const Dash = '—';

export function cell(value: string | null | undefined): string {
  return value === null || value === undefined || value === '' ? Dash : value;
}

/**
 * A decimal number from the server for display — the shared readable representation (`formatDecimalReadable`, human 25.11: «numbers in
 * permits do not have enough room»): without trailing scale zeros (`0.5000000000000000` → `0.5`), ≤ 7 significant digits, in the interface language,
 * without exponent (`0.0000000000035`). Thousands grouping is one per column (`grouping`, from `columnGrouping` of the column
 * values; card number-format-consistent). The exact value is `numTitle` (cell tooltip). Non-decimal text
 * is shown as is.
 */
export function num(value: string | null | undefined, grouping: DecimalGrouping = 'min2'): string {
  const text = cell(value);
  return formatDecimalReadable(text, undefined, undefined, grouping)?.text ?? text;
}

/** Exact value for the cell tooltip when `num` shortened it; otherwise `undefined`. */
export function numTitle(value: string | null | undefined, grouping: DecimalGrouping = 'min2'): string | undefined {
  const readable = formatDecimalReadable(value, undefined, undefined, grouping);
  return readable?.rounded === true ? readable.exact : undefined;
}

/** Thousands grouping of a table column: the column values from all rows (`columnGrouping`). */
export function groupingOf<T>(rows: readonly T[], pick: (row: T) => unknown): DecimalGrouping {
  return columnGrouping(rows.map(pick));
}

/**
 * Source type label. The server returns canonical Latin `T` (point) and `P1` (area); Cyrillic `Т`/`П1` from the
 * workbook are normalized on the server. An unknown code is shown as is — not guessed.
 */
export function sourceTypeLabel(type: string | null): string {
  switch (type) {
    case 'T':
      return t('permits.air.type.point');
    case 'P1':
      return t('permits.air.type.diffuse');
    case null:
    case '':
      return Dash;
    default:
      return type;
  }
}

/** Short type code for a narrow column (`Т` / `П1` in Cyrillic, as in the workbook). */
export function sourceTypeShort(type: string | null): string {
  switch (type) {
    case 'T':
      return t('permits.air.type.pointShort');
    case 'P1':
      return t('permits.air.type.diffuseShort');
    default:
      return cell(type);
  }
}

function folded(value: string | null | undefined): string {
  return (value ?? '').toLocaleLowerCase();
}

function substanceMatches(substance: AirSubstance, needle: string): boolean {
  return folded(substance.substanceCode).includes(needle) || folded(substance.substanceName).includes(needle);
}

/** Whether the source matches the search string: NAE code, name, emission point, site or substance code/name. */
export function sourceMatches(source: AirSource, query: string): boolean {
  const needle = folded(query.trim());
  if (needle === '') return true;

  return (
    folded(source.naeCode).includes(needle) ||
    folded(source.sourceName).includes(needle) ||
    folded(source.emissionPointName).includes(needle) ||
    folded(source.siteLabel).includes(needle) ||
    source.substances.some((substance) => substanceMatches(substance, needle))
  );
}

export function filterSources(sources: readonly AirSource[], query: string): readonly AirSource[] {
  return query.trim() === '' ? sources : sources.filter((source) => sourceMatches(source, query));
}

/** Source row key: the table row id (unique), not the NAE code — one code repeats under different nodes. */
export function sourceKey(source: AirSource): string {
  return String(source.id);
}

/** Names of the scope registry entries by id (`GET /air-limits/scope-fields`): the card shows «Atyrau (REG_001)», not the code alone. */
export interface ScopeNames {
  readonly regions: ReadonlyMap<number, string>;
  readonly areas: ReadonlyMap<number, string>;
}

export const NoScopeNames: ScopeNames = { regions: new Map(), areas: new Map() };

function namesOf(field: AirScopeFields['region']): ReadonlyMap<number, string> {
  const out = new Map<number, string>();
  for (const option of field.options) if (option.entryId !== null && option.name.trim() !== '') out.set(option.entryId, option.name);

  return out;
}

export function scopeNamesOf(fields: AirScopeFields | undefined): ScopeNames {
  return fields === undefined ? NoScopeNames : { regions: namesOf(fields.region), areas: namesOf(fields.area) };
}

/** `Name (CODE)` when the name is known and differs from the code (as the import wizard's region picker); else the code. */
function named(code: string, name: string | undefined): string {
  return name === undefined || name === code ? code : `${name} (${code})`;
}

/**
 * AIR-ON-AIR: row area — a Region (Area) record from the import: name from the reference and code in parentheses, `names` — from
 * `scope-fields` (while they are absent or the record is not in them — only the code `regionEntryCode`/`areaEntryCode`, otherwise the
 * REGION/AREA text); the `-` section (no section) is not shown. Empty — a dash.
 */
export function scopeLabel(source: AirSource, names: ScopeNames = NoScopeNames): string {
  const regionCode = source.regionEntryCode ?? source.region;
  const regionName = source.regionEntryId === null || source.regionEntryId === undefined ? undefined : names.regions.get(source.regionEntryId);
  const region = regionCode === null || regionCode === undefined || regionCode === '' ? null : named(regionCode, regionName);
  const areaCode = source.areaEntryCode ?? source.area;
  const areaName = source.areaEntryId === null || source.areaEntryId === undefined ? undefined : names.areas.get(source.areaEntryId);
  const area = areaCode === null || areaCode === undefined || areaCode === '' || areaCode === '-' ? null : named(areaCode, areaName);
  if (region === null) return cell(area);

  return area === null ? region : `${region} / ${area}`;
}

/*
 * P1 07.11 («the user must SEE ALL imported data»): columns added to the permit tables, and row editing.
 */

/** Table the column was added to: `sources` (AIR_SOURCES) or `substances` (AIR_SOURCE_SUBSTANCES). */
export type AirTableKind = 'sources' | 'substances';

/** Added columns of one table in table order. */
export function addedColumnsOf(data: AirLimitsPermit, table: AirTableKind): readonly AirAddedColumn[] {
  return (data.addedColumns ?? []).filter((column) => column.table === table);
}

/** Added column header: name in the interface language, otherwise English, otherwise the code. */
export function columnTitle(column: AirAddedColumn, lang: string): string {
  const names: Readonly<Record<string, string | undefined>> = column.nameL10n;
  const named = names[lang] ?? names['en'];

  return named === undefined || named.trim() === '' ? column.code : named;
}

/** Numeric column (right-aligned, `NumberInput`). */
export function isNumericColumn(column: AirAddedColumn): boolean {
  return column.dataType === 'Int' || column.dataType === 'Decimal';
}

type AddedValues = Readonly<Record<string, unknown>> | null | undefined;

/** Added column value as form text: number and text as a string, date ISO, empty — `''`. */
export function addedRaw(values: AddedValues, code: string): string {
  const value = values?.[code];
  if (value === null || value === undefined) return '';
  if (typeof value === 'string') return value;
  if (typeof value === 'number' || typeof value === 'boolean') return String(value);

  return JSON.stringify(value);
}

/** Added column value for the table: number without trailing zeros, empty — a dash. */
export function addedText(values: AddedValues, column: AirAddedColumn, grouping: DecimalGrouping = 'min2'): string {
  const raw = addedRaw(values, column.code);

  return isNumericColumn(column) ? num(raw, grouping) : cell(raw);
}

/** Edit form field kind. */
export type EditKind = 'text' | 'number' | 'date';

/** Row edit form field: reference field code (what the batch write takes), label, kind. */
export interface EditField {
  readonly code: string;
  readonly label: string;
  readonly kind: EditKind;
  /** The field is added («Add as new column»): the value is in `added`, not in the row's built-in property. */
  readonly added: boolean;
}

type BuiltIn<T> = readonly [code: string, prop: keyof T, kind: EditKind, label: () => string];

/*
 * Built-in fields edited on the card. ⛔ NAE, substance, PERMIT, REGION and AREA are not edited here: they are the row key and
 * the import area (change — re-import or the permit table grid).
 */
const SourceBuiltIns: readonly BuiltIn<AirSource>[] = [
  ['SITE_LABEL', 'siteLabel', 'text', () => t('permits.air.edit.site')],
  ['PRODUCTION_CODE', 'productionCode', 'text', () => t('permits.air.edit.productionCode')],
  ['SOURCE_NAME', 'sourceName', 'text', () => t('permits.air.sources.source')],
  ['POINT_NAME', 'emissionPointName', 'text', () => t('permits.air.sources.point')],
  ['SOURCE_TYPE', 'sourceType', 'text', () => t('permits.air.sources.type')],
  ['QUANTITY', 'quantity', 'number', () => t('permits.air.sources.quantity')],
  ['HOURS_PER_YEAR', 'hoursPerYear', 'number', () => t('permits.air.sources.hours')],
  ['HEIGHT', 'height', 'number', () => t('permits.air.sources.height')],
  ['DIAMETER', 'diameter', 'number', () => t('permits.air.sources.diameter')],
  ['VELOCITY', 'velocity', 'number', () => t('permits.air.sources.velocity')],
  ['VOLUME', 'volume', 'number', () => t('permits.air.sources.volume')],
  ['TEMPERATURE', 'temperature', 'number', () => t('permits.air.sources.temperature')],
  ['X1', 'x1', 'number', () => t('permits.air.edit.x1')],
  ['Y1', 'y1', 'number', () => t('permits.air.edit.y1')],
  ['X2', 'x2', 'number', () => t('permits.air.edit.x2')],
  ['Y2', 'y2', 'number', () => t('permits.air.edit.y2')],
];

const SubstanceBuiltIns: readonly BuiltIn<AirSubstance>[] = [
  ['GRAMS_PER_SECOND', 'gramsPerSecond', 'number', () => t('permits.air.substances.gs')],
  ['MG_PER_NM3', 'mgPerNm3', 'number', () => t('permits.air.substances.mg')],
  ['TONS_PER_YEAR', 'tonsPerYear', 'number', () => t('permits.air.substances.ty')],
];

function editKind(column: AirAddedColumn): EditKind | null {
  switch (column.dataType) {
    case 'String':
      return 'text';
    case 'Int':
    case 'Decimal':
      return 'number';
    case 'Date':
      return 'date';
    default:
      // For an added Bool / Lookup column the card only displays it: they need a separate value picker.
      return null;
  }
}

function fieldsOf<T>(builtIns: readonly BuiltIn<T>[], added: readonly AirAddedColumn[], lang: string): readonly EditField[] {
  const own = builtIns.map(([code, , kind, label]) => ({ code, label: label(), kind, added: false }));
  const extra = added.flatMap((column) => {
    const kind = editKind(column);

    return kind === null ? [] : [{ code: column.code, label: columnTitle(column, lang), kind, added: true }];
  });

  return [...own, ...extra];
}

/** Source edit form fields: built-in, then added AIR_SOURCES columns. */
export function sourceEditFields(data: AirLimitsPermit, lang: string): readonly EditField[] {
  return fieldsOf(SourceBuiltIns, addedColumnsOf(data, 'sources').filter((column) => column.isRetired !== true), lang);
}

/** Substance edit form fields: g/s, mg/nm3, t/year, then added AIR_SOURCE_SUBSTANCES columns. */
export function substanceEditFields(data: AirLimitsPermit, lang: string): readonly EditField[] {
  return fieldsOf(SubstanceBuiltIns, addedColumnsOf(data, 'substances').filter((column) => column.isRetired !== true), lang);
}

function builtInRaw<T>(builtIns: readonly BuiltIn<T>[], row: T, code: string): string {
  const prop = builtIns.find(([own]) => own === code)?.[1];
  const value = prop === undefined ? null : row[prop];

  return value === null || value === undefined ? '' : String(value as string | number);
}

/**
 * Initial form values (as text): decimals — an exact string without trailing zeros and without exponent
 * (`0.5000000000000000` → `0.5`, `9.2e-7` → `0.00000092`). ✎ 25.11 (card number-format-consistent): NOT the readable
 * representation — it rounded and grouped (`75,123.46`), and on focus the field showed a value that was not the stored one.
 */
export function initialValues(
  fields: readonly EditField[],
  row: AirSource | AirSubstance,
  kind: AirTableKind,
): Readonly<Record<string, string>> {
  const values: Record<string, string> = {};
  for (const field of fields) {
    const raw = field.added
      ? addedRaw(row.added, field.code)
      : kind === 'sources'
        ? builtInRaw(SourceBuiltIns, row as AirSource, field.code)
        : builtInRaw(SubstanceBuiltIns, row as AirSubstance, field.code);
    values[field.code] = field.kind === 'number' ? (raw === '' ? '' : (plainDecimal(raw) ?? raw)) : raw;
  }

  return values;
}

/**
 * Values for the batch write — only CHANGED fields (an unchanged one is not resent: the full precision of the stored decimal
 * is preserved). Empty — `null` (clear); a number — as a JSON number (the server reads text by the user's language, a number — as is).
 */
export function changedValues(
  fields: readonly EditField[],
  initial: Readonly<Record<string, string>>,
  draft: Readonly<Record<string, string>>,
): Record<string, string | number | null> {
  const changed: Record<string, string | number | null> = {};
  for (const field of fields) {
    const before = initial[field.code] ?? '';
    const after = (draft[field.code] ?? '').trim();
    if (after === before.trim()) continue;
    if (after === '') changed[field.code] = null;
    else if (field.kind === 'number' && Number.isFinite(Number(after))) changed[field.code] = Number(after);
    else changed[field.code] = after;
  }

  return changed;
}
