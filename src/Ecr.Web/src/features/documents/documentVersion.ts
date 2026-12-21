import type { DocumentSummary } from '@/api/types';

/** Sort string of the "Version" column: ascending, descending, no sorting (server order). */
export type VersionSort = 'asc' | 'desc';

/** List row fields from which the template version is derived (contract RPT-STABLE). */
export type VersionSource = Pick<DocumentSummary, 'templateVersion'>;

/**
 * Template version of a row — the project's typical `templateVersion`.
 *
 * ✎ Projects/Documents 08.11: the list is only by year, so "per month" versions (`templateVersionByPeriod[period]`) are absent from it —
 * the per-month branch was removed. An empty string is not a version (`null`), otherwise the column would draw an empty badge;
 * `null` — no version (an old document without a template or access narrowed): "—", not an invented "v0".
 */
export function resolveTemplateVersion(source: VersionSource): string | null {
  const base = source.templateVersion;
  return typeof base === 'string' && base.trim() !== '' ? base : null;
}

/** Version segments for comparison: "2.10.0" → [2, 10, 0]; non-numeric parts are compared as text. */
function segments(version: string): readonly (number | string)[] {
  return version
    .trim()
    .replace(/^v/i, '')
    .split(/[.\-+]/)
    .map((part) => (/^\d+$/.test(part) ? Number(part) : part.toLowerCase()));
}

/**
 * Comparing versions "the human way": numbers as numbers (2.10 > 2.9), text as text; a number before text.
 * A shorter version that is the start of a longer one is smaller (2.3 < 2.3.1).
 */
export function compareVersions(a: string, b: string): number {
  const left = segments(a);
  const right = segments(b);
  const length = Math.max(left.length, right.length);

  for (let index = 0; index < length; index += 1) {
    const x = left[index];
    const y = right[index];
    if (x === undefined) return -1;
    if (y === undefined) return 1;
    if (x === y) continue;
    if (typeof x === 'number' && typeof y === 'number') return x < y ? -1 : 1;
    if (typeof x === 'number') return -1;
    if (typeof y === 'number') return 1;
    return x < y ? -1 : 1;
  }

  return 0;
}

/**
 * The `sort` parameter of the document list for the "Version" column (`sort=templateVersion` / `sort=-templateVersion`);
 * `null` — no sorting (server order). ✎ Sorting and version filter are SERVER-side: the page arrives already ordered.
 */
export function versionSortParam(sort: VersionSort | null): string | null {
  return sort === null ? null : sort === 'asc' ? 'templateVersion' : '-templateVersion';
}

/** Filter options: the page's versions plus already chosen (under the server filter only they stay on the page). */
export function mergeVersionOptions(onPage: readonly string[], selected: readonly string[]): readonly string[] {
  return [...new Set([...onPage, ...selected])].sort(compareVersions);
}

/** Distinct versions present on the page, from smaller to larger. */
export function distinctVersions(items: readonly VersionSource[]): readonly string[] {
  const found = new Set<string>();
  for (const item of items) {
    const version = resolveTemplateVersion(item);
    if (version !== null) found.add(version);
  }
  return [...found].sort(compareVersions);
}

/** Value from the address (`versions=1.0,2.3`) → list; empty and duplicates are discarded. */
export function parseVersionsParam(raw: string | null): readonly string[] {
  if (raw === null) return [];
  return [...new Set(raw.split(',').map((part) => part.trim()).filter((part) => part !== ''))];
}

/** List → value for the address; empty — `null` (the parameter is removed). */
export function versionsToParam(versions: readonly string[]): string | null {
  return versions.length === 0 ? null : versions.join(',');
}

/** Value from the address → direction; unknown - no sorting, not an error. */
export function parseVersionSort(raw: string | null): VersionSort | null {
  return raw === 'asc' || raw === 'desc' ? raw : null;
}

/** Click cycle on the header: no sorting → ascending → descending → no sorting. */
export function nextVersionSort(current: VersionSort | null): VersionSort | null {
  return current === null ? 'asc' : current === 'asc' ? 'desc' : null;
}
