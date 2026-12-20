import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/*
 * ✎ integ-source-delete-cascade: deleting a connection, a collection entity and a stream — consequence preview, soft delete to
 * the trash (202 + an erase job after retention), restore, the trash.
 *
 * ⛔ Addresses are written out in full (not assembled from a helper): the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for
 * literal `/api/v1/…` with the method next to it.
 */

export type SourceDeletionKind = components['schemas']['SourceDeletionKind'];
export type SourceDeleteImpact = components['schemas']['SourceDeleteImpactDto'];
export type SourceDeleteImpactGroup = components['schemas']['SourceDeleteImpactGroup'];
export type SourceDeleteImpactItem = components['schemas']['SourceDeleteImpactItem'];
export type SourceDeleteRequest = components['schemas']['SourceDeleteRequest'];
export type SourceDeleteAccepted = components['schemas']['SourceDeleteAccepted'];
export type SourceDeletion = components['schemas']['SourceDeletionView'];

/** The trash — one cache for all source screens (list, connection page). */
export const SourceDeletionsQueryKey = ['source-deletions'] as const;

/** Consequence preview — a key per object: an open dialog re-reads exactly it. */
export const deleteImpactKey = (kind: SourceDeletionKind, id: number) => ['source-delete-impact', kind, id] as const;

export function fetchDeleteImpact(kind: SourceDeletionKind, id: number): Promise<SourceDeleteImpact> {
  switch (kind) {
    case 'DataSource':
      return apiFetch<SourceDeleteImpact>(`/api/v1/data-sources/${id}/delete-impact`);
    case 'SourceEntity':
      return apiFetch<SourceDeleteImpact>(`/api/v1/sources/${id}/delete-impact`);
    case 'CalcSubject':
      return apiFetch<SourceDeleteImpact>(`/api/v1/calc-subjects/${id}/delete-impact`);
  }
}

/**
 * Soft delete. ⛔ `If-Match` — the version from THAT preview the person saw; `impactHash` — its hash: the list changed
 * — `409 deleteImpactChanged`, the dialog re-reads the consequences.
 */
export function deleteSourceObject(
  kind: SourceDeletionKind,
  id: number,
  version: string,
  body: SourceDeleteRequest,
): Promise<SourceDeleteAccepted> {
  const init = { headers: { 'If-Match': `"${version}"` }, body: JSON.stringify(body) };
  switch (kind) {
    case 'DataSource':
      return apiFetch<SourceDeleteAccepted>(`/api/v1/data-sources/${id}`, { method: 'DELETE', ...init });
    case 'SourceEntity':
      return apiFetch<SourceDeleteAccepted>(`/api/v1/sources/${id}`, { method: 'DELETE', ...init });
    case 'CalcSubject':
      return apiFetch<SourceDeleteAccepted>(`/api/v1/calc-subjects/${id}`, { method: 'DELETE', ...init });
  }
}

export function restoreSourceObject(kind: SourceDeletionKind, id: number): Promise<SourceDeletion> {
  switch (kind) {
    case 'DataSource':
      return apiFetch<SourceDeletion>(`/api/v1/data-sources/${id}/restore`, { method: 'POST' });
    case 'SourceEntity':
      return apiFetch<SourceDeletion>(`/api/v1/sources/${id}/restore`, { method: 'POST' });
    case 'CalcSubject':
      return apiFetch<SourceDeletion>(`/api/v1/calc-subjects/${id}/restore`, { method: 'POST' });
  }
}

export function listSourceDeletions(): Promise<SourceDeletion[]> {
  return apiFetch<SourceDeletion[]>('/api/v1/source-deletions');
}
