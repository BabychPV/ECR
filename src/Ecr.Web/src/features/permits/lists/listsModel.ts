import { language, t } from '@/shared/i18n';
import { textOf } from '../typeEditor/labels';
import type { PermitListDto, PermitListUseDto } from './listsApi';

/**
 * Model of the «Lists» screen (PM-08d, PM-08e): rows are built from the response of ONE endpoint `GET /permit-lists` — without reading the
 * definition of each type. Nothing from React or the network.
 */

/** List origin; matches the list scope in the type builder. */
export type ListKind = 'shared' | 'type' | 'permit';

export const ListKinds: readonly ListKind[] = ['shared', 'type', 'permit'];

/** Type column that takes its values from a list. */
export interface ListUse {
  readonly typeCode: string;
  readonly typeName: string;
  readonly tableCode: string;
  readonly tableName: string;
  readonly columnCode: string;
  readonly columnName: string;
}

export interface ListRow {
  /** List key from the server: it is also the row key, the `?panel=` value and the values address segment. */
  readonly id: string;
  readonly kind: ListKind;
  readonly name: string;
  /** Owner type for `type`/`permit`; empty for shared. */
  readonly owner: string;
  /** Owner type code (where «Open the permit type» leads); for shared — the first type that uses it. */
  readonly typeCode: string;
  /** Reference code with the values (for «type only» — hidden). */
  readonly registryCode: string | null;
  /** Number of values; `null` — a permit-table list (values are permit rows). */
  readonly entries: number | null;
  /** First values for the tooltip (server `preview`, up to 4); empty for the NAE tree and the permit table. */
  readonly preview: readonly string[];
  /** Whether the current user may change values (server decision: right and scope). */
  readonly editable: boolean;
  readonly used: readonly ListUse[];
}

/** «Used by» in the drawer: «1 column» / «N columns» / «No column yet». */
export function usedCountText(count: number): string {
  if (count <= 0) return t('permits.lists.used.none');

  return count === 1 ? t('permits.lists.used.one') : t('permits.lists.used.other', { count });
}

/** Where the list values live; shown by the drawer (the table has no such label: the kind says «Kind»). */
export function keptIn(row: ListRow): string {
  return row.kind === 'shared' ? t('permits.lists.keptIn.registries') : t('permits.lists.keptIn.type', { owner: row.owner });
}

/** How many columns the «Used by» cell shows before «+N». */
export const UsedShown = 2;

/** One list consumer in human language: «Air emission permit · Sources › Area» (type · table › column). */
export function useText(use: ListUse): string {
  return `${use.typeName} · ${use.tableName} › ${use.columnName}`;
}

/** The «+N» label beyond the shown consumers. */
export function usedMoreText(total: number): string {
  return total > UsedShown ? t('permits.lists.used.more', { count: total - UsedShown }) : '';
}

/** Value count label: «12 values», «1 value», for the NAE tree — «N nodes», for the permit table — in words. */
export function valuesText(row: ListRow, naeRegistryCode: string | null = null): string {
  if (row.kind === 'permit') return t('permits.lists.values.permit');
  if (row.entries === null) return '—';
  if (naeRegistryCode !== null && row.registryCode === naeRegistryCode) return t('permits.lists.values.nodes', { count: row.entries });

  return row.entries === 1 ? t('permits.lists.values.one') : t('permits.lists.values.other', { count: row.entries });
}

/** First values for the table tooltip: «Atyrau, Mangistau, +3 more»; empty until the server returns `preview`. */
export function previewText(row: ListRow): string {
  if (row.preview.length === 0) return '';
  const rest = row.entries === null ? 0 : row.entries - row.preview.length;

  return rest > 0 ? `${row.preview.join(', ')}, ${t('permits.lists.values.previewMore', { count: rest })}` : row.preview.join(', ');
}

/** Origin label as a catalog word (keys are literals: the catalog guard reads them as text). */
export function kindLabel(kind: ListKind): string {
  switch (kind) {
    case 'shared':
      return t('permits.lists.kind.shared');
    case 'type':
      return t('permits.lists.kind.type');
    case 'permit':
      return t('permits.lists.kind.permit');
  }
}

/** Short kind label for filter options: «Shared list», then a counter is appended. */
export function kindShortLabel(kind: ListKind): string {
  switch (kind) {
    case 'shared':
      return t('permits.lists.kindShort.shared');
    case 'type':
      return t('permits.lists.kindShort.type');
    case 'permit':
      return t('permits.lists.kindShort.permit');
  }
}

const KindOrder: Record<ListKind, number> = { shared: 0, type: 1, permit: 2 };

/** Server list scope → screen origin; an unknown scope gives `null` (the row is skipped). */
export function kindOfScope(scope: string): ListKind | null {
  switch (scope) {
    case 'SharedRegistry':
      return 'shared';
    case 'TypeOnly':
      return 'type';
    case 'SamePermitTable':
      return 'permit';
    default:
      return null;
  }
}

function useOf(use: PermitListUseDto, lang: string | undefined): ListUse {
  return {
    typeCode: use.typeCode,
    typeName: textOf(use.typeNameL10n, lang) || use.typeCode,
    tableCode: use.tableCode,
    tableName: textOf(use.tableNameL10n, lang) || use.tableCode,
    columnCode: use.fieldCode,
    columnName: textOf(use.fieldNameL10n, lang) || use.fieldCode,
  };
}

/** First values from the server `preview` in the interface language; `null`/absent (NAE tree, permit table) - empty. */
function previewOf(list: PermitListDto, lang: string | undefined): readonly string[] {
  return (list.preview ?? []).map((value) => textOf(value.displayL10n, lang) || value.code);
}

/** Screen rows from the server response: shared first, then «type only» and «permit table», within each — by name. */
export function rowsFromLists(lists: readonly PermitListDto[], lang: string | undefined = undefined): ListRow[] {
  const rows: ListRow[] = [];

  for (const list of lists) {
    const kind = kindOfScope(list.scope);
    if (kind === null) continue;
    const used = list.usedBy.map((use) => useOf(use, lang));
    const first = used[0];

    rows.push({
      id: list.key,
      kind,
      name: textOf(list.nameL10n, lang) || list.registryCode || list.key,
      owner: kind === 'shared' ? '' : (first?.typeName ?? list.typeCode ?? ''),
      typeCode: list.typeCode ?? first?.typeCode ?? '',
      registryCode: list.registryCode,
      entries: list.itemCount,
      preview: previewOf(list, lang),
      editable: list.editable,
      used,
    });
  }

  return rows.sort((a, b) => KindOrder[a.kind] - KindOrder[b.kind] || a.name.localeCompare(b.name));
}

export interface ListsStats {
  readonly all: number;
  readonly shared: number;
  readonly type: number;
  readonly permit: number;
}

export function listsStats(rows: readonly ListRow[]): ListsStats {
  return {
    all: rows.length,
    shared: rows.filter((row) => row.kind === 'shared').length,
    type: rows.filter((row) => row.kind === 'type').length,
    permit: rows.filter((row) => row.kind === 'permit').length,
  };
}

export interface ListsFilter {
  readonly needle: string;
  /** Origin from the filter or the strip indicator; empty — all. */
  readonly kind: string;
}

/** Search by list name, owner and reference code; origin — equality. */
export function filterLists(rows: readonly ListRow[], filter: ListsFilter): ListRow[] {
  const needle = filter.needle.trim().toLocaleLowerCase();

  return rows.filter((row) => {
    if (filter.kind !== '' && row.kind !== filter.kind) return false;
    if (needle === '') return true;

    return `${row.name} ${row.owner} ${row.registryCode ?? ''}`.toLocaleLowerCase().includes(needle);
  });
}

/** Strip indicator/filter value as an origin or `''`. */
export function kindParam(value: string | null | undefined): string {
  return value !== null && value !== undefined && (ListKinds as readonly string[]).includes(value) ? value : '';
}

/**
 * Labels of a new or changed value for the request. English is the basis of a «type only» list (type draft values
 * match by it), so it is always present: an English user changes it, a user of another language only their own, English stays as it was
 * (or equals the input if the value is new).
 */
export function valueLabels(
  text: string,
  existing: Readonly<Record<string, string>> | undefined,
  lang: string = language(),
): Record<string, string> {
  const trimmed = text.trim();
  if (lang === 'en') return { en: trimmed };

  return { en: existing?.en ?? trimmed, [lang]: trimmed };
}

/** List key from a permit form column: `shared:…` or `type:…`; for a permit-table list `null` (nothing is added there). */
export function listKeyOf(
  scope: string | null | undefined,
  typeCode: string,
  tableCode: string,
  fieldCode: string,
  registryCode: string | null | undefined,
): string | null {
  if (scope === 'SharedRegistry') return registryCode == null || registryCode === '' ? null : `shared:${registryCode}`;
  if (scope === 'TypeOnly') return `type:${typeCode}:${tableCode}:${fieldCode}`;

  return null;
}
