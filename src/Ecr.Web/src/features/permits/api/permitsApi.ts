import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

import type {
  CreatePermitRequest,
  EndPermitRequest,
  Permit,
  PermitListParams,
  RenewPermitRequest,
  UpdatePermitRequest,
} from './types';

/*
 * ⛔ The address of each action is written out in full, not assembled from a helper: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…` with the method next to it
 * (Permits, PM-04; there is no UI yet — PM-07 adds it).
 *
 * Permit table rows are NOT read or written here: there are the common `/registries/{PRM_…}/rows?parentEntryId=`
 * (registry code — `Permit.tables[].registryCode`) and `entries/batch` for them. An expired permit in the grid is read-only — this is a
 * UI rule; the server does not block writes to the tables of an expired permit.
 */

type PermitPage = components['schemas']['PagedResultOfPermitListItemDto'];

/** List of permits of all accessible types. Right `Registry.View`. `422 ECR-PRM-0422` if the state or cursor is invalid. */
export function listPermits(params: PermitListParams = {}): Promise<PermitPage> {
  const query = new URLSearchParams();
  if (params.type) query.set('type', params.type);
  if (params.status) query.set('status', params.status);
  if (params.q) query.set('q', params.q);
  if (params.asOf) query.set('asOf', params.asOf);
  if (params.limit) query.set('limit', String(params.limit));
  if (params.cursor) query.set('cursor', params.cursor);
  const path = '/api/v1/permits';

  return apiFetch<PermitPage>(query.size > 0 ? `${path}?${query.toString()}` : path);
}

/** Permit: header, state at `asOf` (today by default), tables with totals. `404 ECR-PRM-0404` if it does not exist. */
export function getPermit(id: number, asOf?: string): Promise<Permit> {
  const path = `/api/v1/permits/${id}`;

  return apiFetch<Permit>(asOf ? `${path}?asOf=${encodeURIComponent(asOf)}` : path);
}

/**
 * Creates a permit as a DRAFT for a published type. `409 ECR-PRM-4095` — such a number with such a start already exists; `422
 * ECR-PRM-0422` — number, dates, type not published. Right `Registry.EditData`.
 */
export function createPermit(body: CreatePermitRequest): Promise<Permit> {
  return apiFetch<Permit>('/api/v1/permits', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Changes the header of a draft or valid permit. `409 ECR-PRM-4096` — the token is stale (`changed`) or the permit has expired
 * (`notEditable`); `409 ECR-PRM-4092` — overlap with another valid permit of the same number.
 */
export function updatePermit(id: number, body: UpdatePermitRequest): Promise<Permit> {
  return apiFetch<Permit>(`/api/v1/permits/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/** Deletes a draft together with its table rows. `409 ECR-PRM-4096` — not a draft (`notDraft`) or there are references (`inUse`). */
export function deletePermit(id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/permits/${id}`, { method: 'DELETE' });
}

/** Activates a draft. `409 ECR-PRM-4092` — overlap with a valid permit of the same number; `409 ECR-PRM-4096` — not a draft. */
export function activatePermit(id: number): Promise<Permit> {
  return apiFetch<Permit>(`/api/v1/permits/${id}/activate`, { method: 'POST' });
}

/** Terminates a valid permit early (reason ≥ 10 characters). `409 ECR-PRM-4096` (`notActive`), `422 ECR-PRM-0422`. */
export function endPermit(id: number, body: EndPermitRequest): Promise<Permit> {
  return apiFetch<Permit>(`/api/v1/permits/${id}/end`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Renews a permit: returns a NEW draft (start = end of the current one, rows copied). `409 ECR-PRM-4096`
 * (`notRenewable` for a draft), `409 ECR-PRM-4095` — already renewed.
 */
export function renewPermit(id: number, body?: RenewPermitRequest): Promise<Permit> {
  return apiFetch<Permit>(
    `/api/v1/permits/${id}/renew`,
    body
      ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }
      : { method: 'POST' },
  );
}
