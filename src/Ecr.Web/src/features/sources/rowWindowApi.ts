import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * Client of the PI row-window bindings API (`ext.RowWindowMap`): "source attribute → column, window = row"
 * (HSE301 A1, `FEATURE-HSE301-VIEW` §4.4).
 *
 * ⚠ Only functions and types, no UI; the file is not imported from routes, so the `DocumentPage` chunk budget does not
 * move.
 *
 * ⛔ Every URL is written out IN FULL as a single literal: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for
 * the `/api/v1/…` literal.
 *
 * ⚠ Decimal in the contract is a string (`minPercentGood`): both in the response and in the request.
 */

/** Binding with column codes, sources and `rowVersion`. */
export type RowWindowMap = components['schemas']['RowWindowMapDto'];

/** Window folding method. */
export type RowWindowSummary = components['schemas']['RowWindowSummaryKind'];

/** Binding source "selector value → attribute". */
export type RowWindowSourceInput = components['schemas']['RowWindowSourceInput'];

/**
 * Request fields that may be `null` are optional in the body: the generated type requires them explicitly, and a missing field the server
 * reads the same as `null`.
 */
type NullableOptional<T> = {
  [K in keyof T as null extends T[K] ? K : never]?: T[K];
} & {
  [K in keyof T as null extends T[K] ? never : K]: T[K];
};

/** Binding creation. */
export type CreateRowWindowMapRequest = Omit<
  NullableOptional<components['schemas']['CreateRowWindowMapCommand']>,
  'sources'
> & { sources: RowWindowSourceInput[] };

/** Full replacement of binding settings (`isActive: false` is a pause). */
export type UpdateRowWindowMapRequest = Omit<
  NullableOptional<components['schemas']['UpdateRowWindowMapCommand']>,
  'sources'
> & { sources: RowWindowSourceInput[] };

/** Bindings of a source entity; without `sourceEntityId`, all. */
export function fetchRowWindowMaps(sourceEntityId?: number): Promise<RowWindowMap[]> {
  const params = new URLSearchParams();
  if (sourceEntityId !== undefined) params.set('sourceEntityId', String(sourceEntityId));

  // ⚠ The query string goes after the literal `?`: the guard cuts it off and sees a clean URL.
  return apiFetch<RowWindowMap[]>(`/api/v1/row-window-maps?${params.toString()}`);
}

/** One binding. */
export function fetchRowWindowMap(id: number): Promise<RowWindowMap> {
  return apiFetch<RowWindowMap>(`/api/v1/row-window-maps/${id}`);
}

/** Creates a binding (`201`). */
export function createRowWindowMap(request: CreateRowWindowMapRequest): Promise<RowWindowMap> {
  return apiFetch<RowWindowMap>('/api/v1/row-window-maps', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Full replacement of settings: window, selector, folding, thresholds, sources, pause; `rowVersion` is optimistic locking. */
export function updateRowWindowMap(id: number, request: UpdateRowWindowMapRequest): Promise<RowWindowMap> {
  return apiFetch<RowWindowMap>(`/api/v1/row-window-maps/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Deletes a binding without provenance; with provenance `409 ECR-INT-0409`, the way out is a pause. */
export function deleteRowWindowMap(id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/row-window-maps/${id}`, {
    method: 'DELETE',
  });
}
