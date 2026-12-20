import type { RegistryEntryDto } from '@/api/types';

/**
 * Labels of Lookup list entries for the picker (a grid cell, a header field).
 *
 * An ordinary registry - `entry.display`. The permit TYPE GROUP picker (`PRMG_*`) returns entries with `typeCode`/`typeName`:
 * a permit number is unique only within a type, so in a list of several types the label is "number — type". If even so
 * they coincide (the same number and type, a different validity start - reissued permits), the label gets
 * "(validity start)" appended, so that a person tells them apart.
 *
 * ⚠ An entry without `typeName`/`typeCode` stays `display` as is: the behaviour of ordinary registries and headers does not change.
 */
function typeOf(entry: RegistryEntryDto): string {
  const name = entry.typeName?.trim() ?? '';
  if (name !== '') return name;

  return entry.typeCode?.trim() ?? '';
}

function build(entries: readonly RegistryEntryDto[]): ReadonlyMap<number, string> {
  // ONE pass over the entries (a registry - up to 50k; `rowIndex.test` counts accesses): then we work with a snapshot.
  const items: { id: number; label: string; typed: boolean; validFrom: string | null }[] = [];
  const seen = new Map<string, number>();
  const result = new Map<number, string>();

  for (const entry of entries) {
    const type = typeOf(entry);
    const label = type === '' ? entry.display : `${entry.display} — ${type}`;
    items.push({ id: entry.id, label, typed: type !== '', validFrom: entry.validFrom });
    if (type !== '') seen.set(label, (seen.get(label) ?? 0) + 1);
  }

  for (const item of items) {
    // The first entry with the same id wins - as in `find()`.
    if (result.has(item.id)) continue;
    const ambiguous = item.typed && (seen.get(item.label) ?? 0) > 1 && item.validFrom !== null;
    result.set(item.id, ambiguous ? `${item.label} (${item.validFrom ?? ''})` : item.label);
  }

  return result;
}

const cache = new WeakMap<readonly RegistryEntryDto[], ReadonlyMap<number, string>>();

/** Entry labels by id (entry ids are unique). Memoized by the array: a registry of thousands of entries is not rebuilt. */
export function entryLabelsOf(entries: readonly RegistryEntryDto[]): ReadonlyMap<number, string> {
  const known = cache.get(entries);
  if (known !== undefined) return known;

  const built = build(entries);
  cache.set(entries, built);

  return built;
}
