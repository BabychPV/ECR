import { useCallback, useMemo } from 'react';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import type { DocumentStateFilter } from './documentListApi';
import { parseVersionSort, parseVersionsParam, versionsToParam, type VersionSort } from './documentVersion';

/**
 * Value of the state filter — in the order of the sheet life path.
 *
 * ⚠ The same list the server accepts (`BE-09b`); it rejects anything else with `422`.
 */
export const DocumentStateFilters: readonly DocumentStateFilter[] = [
  'Draft',
  'PartlySubmitted',
  'Submitted',
  'Approved',
  'Rejected',
  // ✎ B147 (B75): "no approval" — outside the five approval states, so last.
  'NoApproval',
];

/** Value from the address → filter; unknown — "no filter", not `422`. */
export function parseStateFilter(raw: string | null): DocumentStateFilter | null {
  return DocumentStateFilters.find((state) => state === raw) ?? null;
}

/** ✎ D-450: value of the "Owner" filter: all, only mine, or a specific person (their `userId`). */
export type OwnerFilterValue = 'all' | 'mine' | number;

/** Value from the address → person identifier; not a positive integer — "no filter", not `422`. */
export function parseOwnerFilter(raw: string | null): number | null {
  const parsed = raw === null ? Number.NaN : Number(raw);
  return Number.isInteger(parsed) && parsed > 0 ? parsed : null;
}

/** Document list filters read from the address. */
export interface DocumentListFilters {
  /**
   * State that goes into the request.
   *
   * ⛔ `null` without a period and without a year, whatever is in the address: the document state outside a
   * period is undefined (`D-93`), and the server would answer `422`.
   */
  readonly state: DocumentStateFilter | null;

  /**
   * Only "mine" — created or submitted by me.
   *
   * ✎ D-450: `false` when a specific person (`owner`) is chosen: the server rejects both together with `422`, and an old link
   * with `mine=true` and a new `owner=` shows the person visible in the field.
   */
  readonly mine: boolean;

  /** ✎ D-450: only documents of this person (`owner=<id>` in the address; owner = document author); `null` — anyone's. */
  readonly owner: number | null;

  /**
   * Only documents with late edits (`IsLateEdit`, `D-70`).
   *
   * ⚠ Unlike `state`, it works WITHOUT a period — for any period, the
   * same as the `hasLateEdits` mark in the list row itself (`BE-09b`).
   */
  readonly hasLateEdits: boolean;

  /**
   * ✎ 10.11 "Reopened months": only documents with an active exception "closed month reopened for this document"
   * (`hasReopenedMonths=true` in the address). Server-side: for the list year, for a month, or (with neither) for any.
   */
  readonly hasReopenedMonths: boolean;

  /**
   * Only documents with stale methodology results ("Needs recalculation").
   *
   * ⛔ Like `state`, `false` without a period and without a year, whatever is in the address: the server would answer `422`.
   * ✎ g4: by year — stale in at least one period of the year.
   */
  readonly resultsStale: boolean;

  /**
   * Search by document key or name (`q`, `UI-18`). An empty string — no search.
   *
   * ⚠ Raw value from the address (the field shows it immediately); it goes into the request through
   * `useDebouncedFilter` on the page, so that typing does not fire a request per letter.
   */
  readonly q: string;

  /** Only documents of this project (`projectId`); `null` — all projects. */
  readonly projectId: number | null;

  /**
   * "Version" column: only documents with these template versions (exact match; `versions=1.0,2.3` in the address).
   *
   * ✎ SERVER filter: goes into the request as `templateVersions` and into the cache key; a change resets `cursor`.
   */
  readonly versions: readonly string[];

  /**
   * "Version" column: sort direction (`vsort=asc|desc` in the address → `sort=±templateVersion` in the request); `null` — by Id.
   * Not a filter. ✎ Server-side: the order is computed over the whole set, a change resets `cursor`.
   */
  readonly versionSort: VersionSort | null;

  /** Whether at least one filter narrows the list — what separates "nothing found" from "none". */
  readonly active: boolean;

  readonly setState: (state: DocumentStateFilter | null) => void;
  readonly setMine: (mine: boolean) => void;
  /** ✎ D-450: "Owner" in one transition — all / only mine / a specific person (the rest is removed from the address). */
  readonly setOwner: (owner: OwnerFilterValue) => void;
  readonly setHasLateEdits: (hasLateEdits: boolean) => void;
  readonly setHasReopenedMonths: (hasReopenedMonths: boolean) => void;
  readonly setResultsStale: (resultsStale: boolean) => void;
  readonly setQ: (q: string) => void;
  readonly setProjectId: (projectId: number | null) => void;
  readonly setVersions: (versions: readonly string[]) => void;
  readonly setVersionSort: (sort: VersionSort | null) => void;

  /** Clears all filters; the period stays — it belongs to the screen. Sorting is not a filter, it stays. */
  readonly reset: () => void;
}

/**
 * List filters — in the ADDRESS (`FR-14.29`), like the period.
 *
 * ⚠ Every change resets `cursor` in the same transition (`useUrlParamsSetter`):
 * the cursor belongs to the previous set, and with it the first page of the new set
 * would start from the middle.
 */
export function useDocumentListFilters(periodKey: number | null, year: number | null = null): DocumentListFilters {
  const [rawState] = useUrlState('state');
  const [rawMine] = useUrlState('mine');
  const [rawOwner] = useUrlState('owner');
  const [rawHasLateEdits] = useUrlState('hasLateEdits');
  const [rawHasReopenedMonths] = useUrlState('hasReopenedMonths');
  const [rawResultsStale] = useUrlState('resultsStale');
  const [rawQ] = useUrlState('q');
  const [rawProjectId] = useUrlState('projectId');
  const [rawVersions] = useUrlState('versions');
  const [rawVersionSort] = useUrlState('vsort');
  const setParams = useUrlParamsSetter();

  // ✎ Period clarity (item e): the state is defined for a YEAR too (`year`, the server filters by year), not only by month.
  const state = periodKey === null && year === null ? null : parseStateFilter(rawState);
  const owner = parseOwnerFilter(rawOwner);
  const mine = owner === null && rawMine === 'true';
  const hasLateEdits = rawHasLateEdits === 'true';
  const hasReopenedMonths = rawHasReopenedMonths === 'true';
  // ✎ g4 (coordinator 08.11): staleness is defined for a YEAR too (server: stale in at least one period of the year).
  const resultsStale = (periodKey !== null || year !== null) && rawResultsStale === 'true';
  const q = rawQ ?? '';
  const parsedProject = rawProjectId === null ? Number.NaN : Number(rawProjectId);
  const projectId = Number.isInteger(parsedProject) && parsedProject > 0 ? parsedProject : null;

  // A new array on every render would break dependencies; the string from the address is stable, so parse by it.
  const versions = useMemo(() => parseVersionsParam(rawVersions), [rawVersions]);
  const versionSort = parseVersionSort(rawVersionSort);

  const setVersions = useCallback(
    (next: readonly string[]) => {
      // Server filter: the cursor belongs to the previous set.
      setParams({ versions: versionsToParam(next), cursor: null });
    },
    [setParams],
  );

  const setVersionSort = useCallback(
    (next: VersionSort | null) => {
      // Server sorting: the cursor carries a position in the old order.
      setParams({ vsort: next, cursor: null });
    },
    [setParams],
  );

  const setState = useCallback(
    (next: DocumentStateFilter | null) => {
      setParams({ state: next, cursor: null });
    },
    [setParams],
  );

  const setMine = useCallback(
    (next: boolean) => {
      // ✎ D-450: "mine" clears the chosen person — the server rejects two "whose" together with `422`.
      setParams({ mine: next ? 'true' : null, owner: null, cursor: null });
    },
    [setParams],
  );

  const setOwner = useCallback(
    (next: OwnerFilterValue) => {
      setParams({
        mine: next === 'mine' ? 'true' : null,
        owner: typeof next === 'number' ? String(next) : null,
        cursor: null,
      });
    },
    [setParams],
  );

  const setHasLateEdits = useCallback(
    (next: boolean) => {
      setParams({ hasLateEdits: next ? 'true' : null, cursor: null });
    },
    [setParams],
  );

  const setHasReopenedMonths = useCallback(
    (next: boolean) => {
      setParams({ hasReopenedMonths: next ? 'true' : null, cursor: null });
    },
    [setParams],
  );

  const setResultsStale = useCallback(
    (next: boolean) => {
      setParams({ resultsStale: next ? 'true' : null, cursor: null });
    },
    [setParams],
  );

  const setQ = useCallback(
    (next: string) => {
      setParams({ q: next === '' ? null : next, cursor: null });
    },
    [setParams],
  );

  const setProjectId = useCallback(
    (next: number | null) => {
      setParams({ projectId: next, cursor: null });
    },
    [setParams],
  );

  const reset = useCallback(() => {
    setParams({
      state: null,
      mine: null,
      owner: null,
      hasLateEdits: null,
      hasReopenedMonths: null,
      resultsStale: null,
      q: null,
      projectId: null,
      versions: null,
      cursor: null,
    });
  }, [setParams]);

  return {
    state,
    mine,
    owner,
    hasLateEdits,
    hasReopenedMonths,
    resultsStale,
    q,
    projectId,
    versions,
    versionSort,
    active:
      state !== null ||
      mine ||
      owner !== null ||
      hasLateEdits ||
      hasReopenedMonths ||
      resultsStale ||
      q.trim() !== '' ||
      projectId !== null ||
      versions.length > 0,
    setState,
    setMine,
    setOwner,
    setHasLateEdits,
    setHasReopenedMonths,
    setResultsStale,
    setQ,
    setProjectId,
    setVersions,
    setVersionSort,
    reset,
  };
}
