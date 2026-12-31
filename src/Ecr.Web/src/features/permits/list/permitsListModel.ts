import { formatNumber } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import type { PermitListItem } from '../api/types';
import { PermitsPaths } from '../shell/permitPaths';

/**
 * Pure model of the permits list (PM-07, the "Permits" screen of mockup `screens-permits.js` §1): type name,
 * strip indicators, filtering, available row actions. Nothing from React or the network: everything is verified without a render.
 *
 * ⛔ The permit state (`Draft/Active/Expired`) and `endsInDays` are computed by the server for the `asOf` date; the client only reads them.
 */

/** The mockup's "expiring within 120 days" indicator (`expiring`). "My tasks" asks later, 30 days before: `ListMyPermitTasksHandler.DaysAhead`. */
export const EndingSoonDays = 120;

/** Strip indicators that filter the list (`?stat=`). */
export const PermitStats = ['active', 'ending', 'free'] as const;
export type PermitStat = (typeof PermitStats)[number];

export function asPermitStat(value: string | null | undefined): PermitStat | null {
  return (PermitStats as readonly (string | null | undefined)[]).includes(value) ? (value as PermitStat) : null;
}

/** States for the filter (mockup order: Active, Draft, Expired). */
export const FilterStates = ['Active', 'Draft', 'Expired'] as const;

export interface PermitsStats {
  readonly all: number;
  readonly active: number;
  /** Active ones expiring within {@link EndingSoonDays} days. */
  readonly ending: number;
  /** Not expired and not read by any sheet. */
  readonly free: number;
}

export interface PermitsFilter {
  /** Search string: number, location, type name. */
  readonly needle: string;
  /** Type code or empty. */
  readonly type: string;
  /** `Draft`/`Active`/`Expired` or empty. */
  readonly state: string;
  readonly stat: PermitStat | null;
}

/** Type name in the user's language; an empty one is replaced by the code. */
export function permitTypeName(item: PermitListItem, lang?: string): string {
  const name = localized({ values: item.typeNameL10n }, lang);

  return name.length > 0 ? name : item.typeCode;
}

export function isEndingSoon(item: PermitListItem): boolean {
  return item.status === 'Active' && item.endsInDays !== null && item.endsInDays <= EndingSoonDays;
}

export function isNotRead(item: PermitListItem): boolean {
  return item.status !== 'Expired' && item.boundSheetCount === 0;
}

export function listStats(items: readonly PermitListItem[]): PermitsStats {
  return {
    all: items.length,
    active: items.filter((item) => item.status === 'Active').length,
    ending: items.filter(isEndingSoon).length,
    free: items.filter(isNotRead).length,
  };
}

function matchesStat(item: PermitListItem, stat: PermitStat | null): boolean {
  switch (stat) {
    case 'active':
      return item.status === 'Active';
    case 'ending':
      return isEndingSoon(item);
    case 'free':
      return isNotRead(item);
    case null:
      return true;
  }
}

/** Search by number, location and type name in any language (mockup: number, location, type). */
export function matchesNeedle(item: PermitListItem, needle: string): boolean {
  const query = needle.trim().toLocaleLowerCase();
  if (query.length === 0) return true;

  const haystack = [item.number, item.location ?? '', item.typeCode, ...Object.values(item.typeNameL10n)]
    .join(' ')
    .toLocaleLowerCase();

  return haystack.includes(query);
}

export function filterPermits(items: readonly PermitListItem[], filter: PermitsFilter): PermitListItem[] {
  return items.filter(
    (item) =>
      matchesNeedle(item, filter.needle) &&
      (filter.type.length === 0 || item.typeCode === filter.type) &&
      (filter.state.length === 0 || item.status === filter.state) &&
      matchesStat(item, filter.stat),
  );
}

/** Types present in the list (not the whole type directory): the filter offers no empty options. */
export function typeOptions(items: readonly PermitListItem[], lang?: string): { value: string; label: string }[] {
  const seen = new Map<string, string>();
  for (const item of items) {
    if (!seen.has(item.typeCode)) seen.set(item.typeCode, permitTypeName(item, lang));
  }

  return [...seen.entries()]
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label));
}

/** Row action by state. */
export type PermitAction = 'activate' | 'delete' | 'renew' | 'end';

/**
 * Actions the server allows for a state: a draft is activated or deleted; an active one is renewed or terminated
 * early; an expired one is only renewed (`ECR-PRM-4096` `notActive`/`notDraft`/`notRenewable`). An unknown
 * state offers nothing: an action that is guaranteed to be refused is not shown.
 */
export function actionsFor(status: string): readonly PermitAction[] {
  switch (status) {
    case 'Draft':
      return ['activate', 'delete'];
    case 'Active':
      return ['renew', 'end'];
    case 'Expired':
      return ['renew'];
    default:
      return [];
  }
}

/** Action label. ⚠ Keys are literals: the catalog guard reads them as text. */
export function actionLabel(action: PermitAction): string {
  switch (action) {
    case 'activate':
      return t('permits.list.action.activate');
    case 'delete':
      return t('permits.list.action.delete');
    case 'renew':
      return t('permits.list.action.renew');
    case 'end':
      return t('permits.list.action.end');
  }
}

/** How many live rows and tables: "43 in 2 tables". */
export function rowsText(item: PermitListItem): string {
  return item.tableCount === 1
    ? t('permits.list.rowsOne', { rows: item.rowCount })
    : t('permits.list.rowsMany', { rows: item.rowCount, tables: item.tableCount });
}

/** "3 sheet tables"; without readers — `null` (D15-06: empty is not drawn). */
export function readByText(item: PermitListItem): string | null {
  if (item.boundSheetCount === 0) return null;

  return item.boundSheetCount === 1
    ? t('permits.list.readByOne', { count: item.boundSheetCount })
    : t('permits.list.readByMany', { count: item.boundSheetCount });
}

/** In how many documents the permit is chosen as a value. Nowhere is 0: the server has counted, and an empty cell reads as "not known" (F412). A number that has not come stays empty. */
export function usedInText(item: { readonly usedInDocumentCount?: number | null }): string | null {
  return typeof item.usedInDocumentCount === 'number' ? formatNumber(item.usedInDocumentCount) : null;
}

/** Permit page address (`/admin/permits/:id`). */
export function permitHref(id: number): string {
  return `${PermitsPaths.permits}/${String(id)}`;
}
