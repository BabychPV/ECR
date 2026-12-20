import type { RegistryDefDto, RegistrySourceKind } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

/**
 * The registry list model (`UI-35`, mockup `screens-data.js` `/admin/registries`).
 *
 * ⛔ Only what `GET /api/v1/registries` returns. The aggregates (`RegistryListItem`)
 * are drawn when they arrive; "cells", "updated by" and the dates of a DESCRIPTION change the server does not
 * return — they do not exist (`D15-06`), and "Used in" is counted by columns and templates.
 */

/**
 * A list row: `RegistryDefDto` + the list aggregates (`GET /registries`,
 * the "Analysis" lane `ui-registry-def-ext`).
 *
 * ⚠ The fields are declared optional here instead of being taken from `schema.d.ts`: the contract
 * comes in a neighbouring branch, and this one must build both before and after it. A missing
 * field (`undefined`, old server) and `null` (no right / did not change)
 * are told apart by the client: columns without data are not drawn at all (`D15-06`).
 * After the contract merge the intersection becomes identical to `RegistryDefDto`.
 */
export type RegistryListItem = RegistryDefDto & {
  /** Valid entries today (UTC). */
  readonly entryCount?: number | null | undefined;
  /** The version of the published description. */
  readonly definitionVersion?: number | null | undefined;
  /** When entries last changed (UTC); `null` — did not change. */
  readonly dataChangedAt?: string | null | undefined;
  /** How many template columns take values; `null` without `Registry.EditDefinition`. */
  readonly usedInColumns?: number | null | undefined;
  /** In how many templates; `null` under the same conditions. */
  readonly usedInTemplates?: number | null | undefined;
  /** Whether a description draft exists; `null` without `Registry.EditDefinition`. */
  readonly hasDraft?: boolean | null | undefined;
};

/** Whether the field arrived in at least one row as a number/value (`null`/`undefined` — no data). */
export function hasAny(
  rows: readonly RegistryListItem[],
  pick: (row: RegistryListItem) => unknown,
): boolean {
  return rows.some((row) => pick(row) !== null && pick(row) !== undefined);
}

/** Whether the server returns the field at all (on an old server it is in no row). */
export function hasField(rows: readonly RegistryListItem[], field: keyof RegistryListItem): boolean {
  return rows.some((row) => field in row);
}

/** Strip metrics that filter the list (`?stat=`). */
export type RegistryStat = 'temporal' | 'external' | 'changed';

export const RegistryStats: readonly RegistryStat[] = ['temporal', 'external', 'changed'];

/** Entries changed in the current calendar month (UTC) — the "changed this month" metric of the mockup. */
export function changedThisMonth(registry: RegistryListItem, now: Date = new Date()): boolean {
  const changed = registry.dataChangedAt;
  if (changed === null || changed === undefined) return false;

  return changed.slice(0, 7) === now.toISOString().slice(0, 7);
}

/** Whether the registry is maintained not only in ECR (D-211: External entries — only by sync from AF). */
export function isSynced(registry: RegistryDefDto): boolean {
  return registry.sourceKind !== 'Local';
}

export function matchesStat(registry: RegistryListItem, stat: RegistryStat | null): boolean {
  if (stat === 'temporal') return registry.isTemporal;
  if (stat === 'external') return isSynced(registry);
  if (stat === 'changed') return changedThisMonth(registry);

  return true;
}

/** The registry name in the interface language; without a translation — the code (an empty cell does not occur). */
export function registryName(registry: RegistryDefDto): string {
  const name = localized(registry.nameL10n);

  return name === '' ? registry.code : name;
}

export function matchesSearch(registry: RegistryDefDto, needle: string): boolean {
  if (needle === '') return true;

  return (
    registry.code.toLowerCase().includes(needle) ||
    registryName(registry).toLowerCase().includes(needle)
  );
}

export function parseStat(value: string | null): RegistryStat | null {
  return RegistryStats.find((stat) => stat === value) ?? null;
}

/**
 * Who the registry master is, in words (`ФВ-8.9`, D-211).
 *
 * ⚠ Keys as literals, not as the template `registries.list.sourceKind.${kind}`: this way
 * the catalog guard (`EndpointCoverageTests`) sees them without a separate entry.
 */
export function sourceKindLabel(kind: RegistrySourceKind): string {
  switch (kind) {
    case 'External':
      return t('registries.list.sourceKind.External');
    case 'Hybrid':
      return t('registries.list.sourceKind.Hybrid');
    case 'Local':
      return t('registries.list.sourceKind.Local');
  }
}
