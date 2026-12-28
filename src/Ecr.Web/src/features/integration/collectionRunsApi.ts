import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * Collection run log (FR-5.23) — `GET /api/v1/collection-runs` and
 * `GET /api/v1/collection-runs/{id}`.
 *
 * ⛔ The right is the same as for `/admin/sources` (`Integration.View` OR
 * `Integration.Manage`, `routes.ts:adminSources`): the server
 * (`ListCollectionRunsHandler`/`GetCollectionRunHandler`) requires exactly the
 * same pair of rights as `ListDataSourcesHandler`. So the log lives as a SECTION on
 * the same page (`SourcesPage.tsx`), not its own route: its own
 * route would introduce a NEW `labelKey` key in `routes.ts`, and
 * `EndpointCoverageTests.RouteLabelKeys` (`tests/Ecr.Architecture.Tests`) —
 * a file outside the list allowed for this task — statically lists every
 * key of this registry. A new key not added there fails the guard
 * `Перелік_ключів_через_змінну_не_застарів`, and this task cannot
 * add it. A section on the existing route does not need this at all.
 */
export type CollectionRunView = components['schemas']['CollectionRunView'];
export type CollectionRunDetail = components['schemas']['CollectionRunDetail'];
type CollectionRunPage = components['schemas']['PagedResultOfCollectionRunView'];

/** Run states — exactly the server list (`ListCollectionRunsHandler.KnownStates`). */
export const CollectionRunStates = ['Running', 'Succeeded', 'Degraded', 'Failed'] as const;

/** Log filter — all fields optional, `null`/an absent field does not go into the request. */
export interface CollectionRunFilters {
  readonly dataSource?: number | null | undefined;
  readonly entity?: number | null | undefined;
  readonly state?: string | null | undefined;

  /** UTC, inclusive (`ISO 8601`). */
  readonly from?: string | null | undefined;

  /** UTC, exclusive (`ISO 8601`). */
  readonly to?: string | null | undefined;
}

/** Default page size — the same as the server takes on `limit=0`. */
const CollectionRunsDefaultLimit = 50;

/**
 * The list query key — a stable array of filter fields, WITHOUT the cursor.
 *
 * ⚠ `useInfiniteQuery` (`CollectionRunsPanel.tsx`) itself is responsible for the cursor
 * through `pageParam`: one key for the whole set of filter pages, otherwise changing the
 * page would create a separate independent request instead of "read on".
 */
export function collectionRunsQueryKey(filters: CollectionRunFilters): readonly unknown[] {
  return [
    'collectionRuns',
    filters.dataSource ?? null,
    filters.entity ?? null,
    filters.state ?? null,
    filters.from ?? null,
    filters.to ?? null,
  ];
}

/** Query key of one run's details. */
export function collectionRunDetailQueryKey(id: number): readonly unknown[] {
  return ['collectionRunDetail', id];
}

/** A log page, newest first. */
export function listCollectionRuns(
  filters: CollectionRunFilters,
  cursor: string | null,
): Promise<CollectionRunPage> {
  const query = new URLSearchParams();

  if (filters.dataSource !== null && filters.dataSource !== undefined) {
    query.set('dataSource', String(filters.dataSource));
  }
  if (filters.entity !== null && filters.entity !== undefined) {
    query.set('entity', String(filters.entity));
  }
  if (filters.state !== null && filters.state !== undefined && filters.state.length > 0) {
    query.set('state', filters.state);
  }
  if (filters.from !== null && filters.from !== undefined && filters.from.length > 0) {
    query.set('from', filters.from);
  }
  if (filters.to !== null && filters.to !== undefined && filters.to.length > 0) {
    query.set('to', filters.to);
  }
  if (cursor !== null && cursor.length > 0) {
    query.set('cursor', cursor);
  }
  query.set('limit', String(CollectionRunsDefaultLimit));

  return apiFetch<CollectionRunPage>(`/api/v1/collection-runs?${query.toString()}`);
}

/** A run with the error text and coverage (up to 500 intervals). */
export function getCollectionRunDetail(id: number): Promise<CollectionRunDetail> {
  return apiFetch<CollectionRunDetail>(`/api/v1/collection-runs/${id}`);
}

/*
 * Coverage log events (ІНТ-3.3, `D-118`) —
 * `GET /api/v1/collection-runs/coverage-events`: an interval was collected, but did not
 * land in the cells. The right is the same as for the run log.
 */
export type CoverageEventView = components['schemas']['CoverageEventView'];
type CoverageEventPage = components['schemas']['PagedResultOfCoverageEventView'];

/** Event statuses — exactly the server list (`CollectionCoverage.KnownStatuses`). */
export const CoverageEventStatuses = [
  'SkippedPointCeiling',
  'SkippedPeriodClosed',
  'SkippedWriteConflict',
  'SkippedNeedsConfirmation',
  'ConflictKeptManual',
  // Reference sync (RegistrySyncJob, S5): events without a period (`periodKey = null`).
  'RegistryDiverged',
  'RegistryConflictKeptManual',
  'RegistrySourceMissing',
  'RegistryElementUnlinked',
  'RegistryValueRejected',
  'RegistryPendingUpdate',
  // Collection: the source refused to return the interval data with a catalog code (`CollectionRunner`);
  // the interval stays a gap, the reason is an envelope in `details`.
  'SourceDataRefused',
  // Reference sync from AF under the D-212 policy (PR-3): auto-create, disable and
  // re-enable of a record, rule violation, re-binding by path.
  'RegistryAutoCreated',
  'RegistryDeactivated',
  'RegistryReactivated',
  'RegistryRuleViolation',
  'RegistryExternalKeyRelinked',
  // Collection: a scheduled run skipped due to the schedule dependency (FR-13.15) — a delay, not a loss.
  'SkippedDependency',
  // Materialization of a finished period (D2-02): a number written with incomplete coverage /
  // no usable points, the cell not updated.
  'PartialCoverage',
  'SkippedNoData',
] as const;
export type CoverageEventStatus = (typeof CoverageEventStatuses)[number];

/** Filter of the events: a reason, one connection, one item. */
export interface CoverageEventFilters {
  readonly status: string | null;
  readonly dataSource: number | null;
  readonly entity: number | null;
}

/** Event query key — without a cursor, for the same reason as {@link collectionRunsQueryKey}. */
export function coverageEventsQueryKey(filters: CoverageEventFilters): readonly unknown[] {
  return ['coverageEvents', filters.status, filters.dataSource, filters.entity];
}

/** A page of coverage log events, newest first. */
export function listCoverageEvents(
  { status, dataSource, entity }: CoverageEventFilters,
  cursor: string | null,
): Promise<CoverageEventPage> {
  const query = new URLSearchParams();

  if (status !== null && status.length > 0) {
    query.set('status', status);
  }
  if (dataSource !== null) query.set('dataSource', String(dataSource));
  if (entity !== null) query.set('entity', String(entity));
  if (cursor !== null && cursor.length > 0) {
    query.set('cursor', cursor);
  }
  query.set('limit', String(CollectionRunsDefaultLimit));

  return apiFetch<CoverageEventPage>(`/api/v1/collection-runs/coverage-events?${query.toString()}`);
}
