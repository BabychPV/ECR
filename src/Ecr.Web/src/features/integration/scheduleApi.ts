import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Collection schedule for a source entity (ФВ-14.3). */
export type CollectionSchedule = components['schemas']['CollectionScheduleView'];
type CreateCollectionScheduleBody = components['schemas']['CreateCollectionScheduleRequest'];
type UpdateCollectionScheduleBody = components['schemas']['UpdateCollectionScheduleRequest'];

/*
 * ⛔ Addresses are written out in full, not assembled from a helper — the same technique
 * as `features/notifications/api.ts`: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…`
 * with the method next to it.
 *
 * Consumer — the "Schedule" tab in the connection drawer (`CollectionScheduleTab.tsx`
 * via `useCollectionSchedules.ts`).
 */

/**
 * `If-Match` with the version of the row read before the edit.
 *
 * ⛔ The header is mandatory for change and delete: the server answers
 * `409 ECR-JOB-0409` if the schedule was changed in the meantime, and `422` if there is no
 * header at all. Exactly the `rowVersion` of the row that was shown to the
 * user must be passed — not one re-read right before saving.
 */
function ifMatch(rowVersion: string): HeadersInit {
  return { 'If-Match': `"${rowVersion}"` };
}

/**
 * Options of the collection schedule list.
 *
 * ⚠ The index signature is not carelessness: without it the type is "weak" (all fields
 * optional), and TypeScript does not allow passing the function as `queryFn` —
 * the react-query context "has no properties in common". Foreign fields (the same
 * context) are ignored; `dataSource` is taken only as a string.
 */
interface ListCollectionSchedulesOptions {
  /** Connection code: only the schedules of this connection's entities (the row field `dataSourceCode`). */
  dataSource?: string;
  [ignored: string]: unknown;
}

/**
 * Collection schedules. Filtered by the server, up to the list ceiling; an unknown code —
 * an empty list, not an error; empty or only spaces — no filter.
 *
 * ⛔ Options as an object, not a positional string: the function is passed to `useQuery`
 * directly as `queryFn`, and react-query puts ITS OWN context as the first argument
 * (`{ queryKey, signal, meta }`). A positional parameter would take it for a code
 * and send `?dataSource=[object Object]`; the context has no `dataSource` field,
 * so here it simply gives no filter.
 */
export function listCollectionSchedules(options?: ListCollectionSchedulesOptions): Promise<CollectionSchedule[]> {
  const dataSource = typeof options?.dataSource === 'string' ? options.dataSource : '';
  return apiFetch<CollectionSchedule[]>(
    dataSource.trim()
      ? `/api/v1/collection-schedules?dataSource=${encodeURIComponent(dataSource)}`
      : '/api/v1/collection-schedules',
  );
}

/**
 * Creates a schedule for a source entity that does not have one yet.
 *
 * ⛔ Without `If-Match`: creation overwrites nothing, and there is nowhere to take
 * the version of a row that does not exist yet. An entity with an existing schedule — `409`
 * (`ECR-JOB-0409`), not a second row: two schedules per entity mean
 * double collection.
 */
export function createCollectionSchedule(
  body: CreateCollectionScheduleBody,
): Promise<CollectionSchedule> {
  return apiFetch<CollectionSchedule>('/api/v1/collection-schedules', {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** Changes the cron and enables/disables the schedule. An invalid cron — `422`, BEFORE the write. */
export function updateCollectionSchedule(
  id: number,
  body: UpdateCollectionScheduleBody,
  rowVersion: string,
): Promise<CollectionSchedule> {
  return apiFetch<CollectionSchedule>(`/api/v1/collection-schedules/${id}`, {
    method: 'PUT',
    headers: ifMatch(rowVersion),
    body: JSON.stringify(body),
  });
}

/** Removes the schedule; the server itself removes the job from the scheduler. */
export function deleteCollectionSchedule(id: number, rowVersion: string): Promise<void> {
  return apiFetch<void>(`/api/v1/collection-schedules/${id}`, {
    method: 'DELETE',
    headers: ifMatch(rowVersion),
  });
}
