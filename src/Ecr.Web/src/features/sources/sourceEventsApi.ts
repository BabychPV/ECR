import { apiEnqueue, apiFetch } from '@/api/client';
import type { AcceptedJob } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * Client of the source events API (PI Event Frames → dynamic table rows): template catalog, probe, event mapping,
 * event table and "Fetch from PI now" (HSE301 A6, `FEATURE-HSE301-VIEW` §4.7).
 *
 * ⚠ Only functions and types, no UI: the screens ("PI events" tab on the source page, the event mapping form)
 * are done separately, against this contract. The file is not imported from routes, so the `DocumentPage` chunk budget does not move.
 *
 * ⛔ Every URL is written out IN FULL as a single literal: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for
 * the `/api/v1/…` literal, and a URL assembled from parts does not exist for it (the same approach as in `piafProbeApi.ts`).
 */

/** Source event template with attributes (`GET …/event-templates`). */
export type SourceEventTemplate = components['schemas']['SourceEventTemplate'];

/** Event mapping "template → dynamic document table" with fields and value correspondences. */
export type SourceEventMap = components['schemas']['SourceEventMapDto'];

/**
 * Request fields that may be `null` are optional in the body: the generated type requires them explicitly (the server returns
 * `nullable` as "required but empty"), while on input a missing field the server reads the same as `null`.
 */
type NullableOptional<T> = {
  [K in keyof T as null extends T[K] ? K : never]?: T[K];
} & {
  [K in keyof T as null extends T[K] ? never : K]: T[K];
};

/** Event mapping field "attribute → column" in the request. */
export type SourceEventFieldInput = NullableOptional<
  components['schemas']['SourceEventFieldInput']
>;

/** Event mapping creation. */
export type CreateSourceEventMapRequest = Omit<
  NullableOptional<components['schemas']['CreateSourceEventMapCommand']>,
  'fields'
> & { fields: SourceEventFieldInput[] };

/** Full replacement of event mapping settings (`isActive: false` is a pause). */
export type UpdateSourceEventMapRequest = Omit<
  NullableOptional<components['schemas']['UpdateSourceEventMapCommand']>,
  'fields'
> & { fields: SourceEventFieldInput[] };

/** What the event probe should read. */
export type ProbeSourceEventsRequest = NullableOptional<
  components['schemas']['SourceEventProbeRequest']
>;

/** Result of a trial event read. */
export type ProbeSourceEventsResult = components['schemas']['SourceEventProbeResult'];

/** Event table row: the "event ↔ document row" link with state. */
export type SourceEventRow = components['schemas']['SourceEventRowDto'];

/** Event table page. */
export type SourceEventsPage = components['schemas']['PagedResultOfSourceEventRowDto'];

/** Event sync state (`Synced`, `Open`, `Missing`, `PeriodClosed`, `PeriodChanged`, `PeriodNotOpen`, `Unmapped`, `RowLimit`). */
export type SourceEventLinkStatus = components['schemas']['SourceEventLinkStatus'];

/** Event table filters; everything is optional. */
export interface SourceEventsQuery {
  /** Only this mapping. */
  mapId?: number;
  /** Only this document. */
  documentId?: number;
  /** Only these states; empty means all. */
  status?: readonly SourceEventLinkStatus[];
  /** Event start not earlier than (UTC, ISO). */
  fromUtc?: string;
  /** Event start earlier than (UTC, ISO). */
  toUtc?: string;
  /** Only this period (`YYYYMM`). */
  periodKey?: number;
  /** Cursor of the next page (`nextCursor` of the previous one). */
  cursor?: string;
  /** Page size 1..500; default 50. */
  limit?: number;
}

/** Source event template catalog; without a configured query the server refuses with `422 ECR-INT-0422`. */
export function fetchEventTemplates(dataSourceId: number): Promise<SourceEventTemplate[]> {
  return apiFetch<SourceEventTemplate[]>(`/api/v1/data-sources/${dataSourceId}/event-templates`);
}

/** Trial read of template events without writing; window defaults to 30 days, ceiling 20 events (up to 100). */
export function probeSourceEvents(
  dataSourceId: number,
  request: ProbeSourceEventsRequest,
): Promise<ProbeSourceEventsResult> {
  return apiFetch<ProbeSourceEventsResult>(`/api/v1/data-sources/${dataSourceId}/probe-events`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Entity event table: newer by start first; invisible documents do not exist. */
export function fetchSourceEvents(
  sourceEntityId: number,
  query: SourceEventsQuery = {},
): Promise<SourceEventsPage> {
  const params = new URLSearchParams();
  if (query.mapId !== undefined) params.set('mapId', String(query.mapId));
  if (query.documentId !== undefined) params.set('documentId', String(query.documentId));
  for (const status of query.status ?? []) params.append('status', status);
  if (query.fromUtc !== undefined) params.set('fromUtc', query.fromUtc);
  if (query.toUtc !== undefined) params.set('toUtc', query.toUtc);
  if (query.periodKey !== undefined) params.set('periodKey', String(query.periodKey));
  if (query.cursor !== undefined) params.set('cursor', query.cursor);
  if (query.limit !== undefined) params.set('limit', String(query.limit));

  // ⚠ The query string goes after the literal `?`: the guard cuts it off and sees a clean URL; the server accepts an empty query (`…events?`).
  return apiFetch<SourceEventsPage>(
    `/api/v1/sources/${sourceEntityId}/source-events?${params.toString()}`,
  );
}

/**
 * "Fetch from PI now": enqueues the entity's event synchronization (`202`, `jobId`). A repeated click
 * merges with the existing job; without an active event mapping, `422`.
 *
 * D-464: confirm the bulk removal of events that disappeared from PI, which the previous run blocked by the limit
 * (`JobStatus.eventRemovalBlocked`); the same right, the trace is in the structural change log.
 * ✎ Audit 31.10 (G3): the confirmation is not a bare flag but what was SHOWN to the person (`eventRemovalBlocked.perMap`: mapping and
 * candidates) in the `confirmRemovals` body; the server deletes beyond the limit only in these mappings and no more than was shown.
 */
export function syncSourceEvents(
  sourceEntityId: number,
  confirmRemovals?: readonly SourceEventRemovalConfirmation[],
): Promise<AcceptedJob> {
  return apiEnqueue(
    `/api/v1/sources/${sourceEntityId}/source-events/sync`,
    confirmRemovals !== undefined && confirmRemovals.length > 0 ? { confirmRemovals } : undefined,
  );
}

/** ✎ Audit 31.10 (G3): one confirmed block: the mapping and how many rows were shown to the person. */
export type SourceEventRemovalConfirmation = components['schemas']['SourceEventRemovalConfirmation'];

/** D-464: removal limit block from the sync summary (`JobStatus.eventRemovalBlocked`); `null` means it was not blocked. */
export type SourceEventRemovalBlock = components['schemas']['SourceEventRemovalBlock'];

/** Event mappings; with `sourceEntityId`, only that entity's. */
export function fetchSourceEventMaps(sourceEntityId?: number): Promise<SourceEventMap[]> {
  const params = new URLSearchParams();
  if (sourceEntityId !== undefined) params.set('sourceEntityId', String(sourceEntityId));

  return apiFetch<SourceEventMap[]>(`/api/v1/source-event-maps?${params.toString()}`);
}

/** One event mapping. */
export function fetchSourceEventMap(id: number): Promise<SourceEventMap> {
  return apiFetch<SourceEventMap>(`/api/v1/source-event-maps/${id}`);
}

/** Creates an event mapping; `$start` and `$end` are required on Date columns. */
export function createSourceEventMap(
  request: CreateSourceEventMapRequest,
): Promise<SourceEventMap> {
  return apiFetch<SourceEventMap>('/api/v1/source-event-maps', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Full replacement of event mapping settings: volume mode, narrowing, fields, pause. */
export function updateSourceEventMap(
  id: number,
  request: UpdateSourceEventMapRequest,
): Promise<SourceEventMap> {
  return apiFetch<SourceEventMap>(`/api/v1/source-event-maps/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Deletes an event mapping with nothing synchronized; with links `409 ECR-INT-0409`, the way out is a pause. */
export function deleteSourceEventMap(id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/source-event-maps/${id}`, {
    method: 'DELETE',
  });
}
