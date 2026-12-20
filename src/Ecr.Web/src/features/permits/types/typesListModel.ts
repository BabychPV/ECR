import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import type { PermitTypeListItem, PermitTypeTableSummary } from '../api/types';

/**
 * Pure model of the permit type list (PM-08a): names, subtitle, state, strip indicators,
 * filtering. Nothing from React or the network — everything is verified without a render.
 */

/** /** Type categories offered by the wizard and the mockup filter (`Other` in the filter — only when such types exist). */
export const PermitCategories = ['Air', 'Water', 'Waste', 'Other'] as const;

/**
 * Category as a catalog word; a foreign category from the server is shown as is.
 * ⚠ Keys are literals in `t(...)`: the catalog guard reads them as text.
 */
export function categoryLabel(category: string): string {
  switch (category) {
    case 'Air':
      return t('permits.category.Air');
    case 'Water':
      return t('permits.category.Water');
    case 'Waste':
      return t('permits.category.Waste');
    case 'Other':
      return t('permits.category.Other');
    default:
      return category;
  }
}

/** /** Indicators that filter the list (`?stat=`). */
export type TypesStat = 'draft';

export interface TypesStats {
  /** Total types. */
  readonly types: number;
  /** Tables across all types. */
  readonly tables: number;
  /** Types with changes absent from the published one. */
  readonly draft: number;
}

export interface TypesFilter {
  /** Search string (any case). */
  readonly needle: string;
  /** Category or empty. */
  readonly category: string;
  /** Selected strip indicator or `null`. */
  readonly stat: string | null;
}

/** /** The server's language dictionary (`{ en, ru, kz }`) into the shape that `localized` understands. */
function text(map: Readonly<Record<string, string>> | null | undefined, lang?: string): string {
  return localized({ values: map ?? null }, lang);
}

/** /** Type name in the user's language (fallback languages — as in `localized`); an empty one is replaced by the code. */
export function typeName(item: PermitTypeListItem, lang?: string): string {
  const name = text(item.nameL10n, lang);

  return name.length > 0 ? name : item.code;
}

/**
 * Name subtitle (mockup: the Russian name under the English one). The name in the other language is shown — `ru`,
 * and when the interface is already Russian, `en`; if it is absent or equals the main one — the code.
 */
export function typeSubtitle(item: PermitTypeListItem, lang?: string): string {
  const main = typeName(item, lang);
  const other = item.nameL10n[lang === 'ru' ? 'en' : 'ru'] ?? '';

  return other.length > 0 && other !== main ? other : item.code;
}

/** /** The type has changes absent from the published version (a draft of a new type too). */
export function hasDraftChanges(item: PermitTypeListItem): boolean {
  return item.hasUnpublishedChanges || item.status === 'Draft';
}

/** /** Strip indicators above the list. */
export function listStats(items: readonly PermitTypeListItem[]): TypesStats {
  return {
    types: items.length,
    tables: items.reduce((sum, item) => sum + item.tables.length, 0),
    draft: items.filter(hasDraftChanges).length,
  };
}

function tableName(table: PermitTypeTableSummary, lang?: string): string {
  const name = text(table.nameL10n, lang);

  return name.length > 0 ? name : table.code;
}

/** /** "Emission limits (6) · Discharge volumes (12)" — the type's tables with the column count. */
export function tablesText(item: PermitTypeListItem, lang?: string): string {
  return item.tables.map((table) => `${tableName(table, lang)} (${String(table.columnCount)})`).join(' · ');
}

/** /** Search by name in any language and by code. */
export function matchesNeedle(item: PermitTypeListItem, needle: string): boolean {
  const query = needle.trim().toLocaleLowerCase();
  if (query.length === 0) return true;

  const haystack = [item.code, ...Object.values(item.nameL10n)].join(' ').toLocaleLowerCase();

  return haystack.includes(query);
}

/** /** The list after search, category and indicator. An unknown indicator filters nothing out. */
export function filterTypes(items: readonly PermitTypeListItem[], filter: TypesFilter): PermitTypeListItem[] {
  return items.filter(
    (item) =>
      matchesNeedle(item, filter.needle) &&
      (filter.category.length === 0 || item.category === filter.category) &&
      (filter.stat !== 'draft' || hasDraftChanges(item)),
  );
}

/** /** Categories for the filter: three from the mockup, `Other` — when at least one type is in it; foreign ones from the server are not lost. */
export function categoryOptions(items: readonly PermitTypeListItem[]): string[] {
  const present = new Set(items.map((item) => item.category));
  const base = PermitCategories.filter((category) => category !== 'Other' || present.has('Other'));
  const extra = [...present].filter((category) => !(PermitCategories as readonly string[]).includes(category));

  return [...base, ...extra.sort()];
}
