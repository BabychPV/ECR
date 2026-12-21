import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

import type {
  CreatePermitTypeRequest,
  PermitType,
  PermitTypeListParams,
  PermitTypeUsage,
  PublishPermitTypeRequest,
  ReplacePermitTypeRequest,
} from './types';

/*
 * ⛔ The address of each action is written in full, not assembled from a helper: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the `/api/v1/…` literal together with the method next to it
 * (Permits, PM-03; there is no UI yet — PM-06/PM-08 will add it).
 */

type PermitTypePage = components['schemas']['PagedResultOfPermitTypeListItemDto'];

/** List of permit types with pages (cursor — the code of the last type). Permission `Registry.View`. */
export function listPermitTypes(params: PermitTypeListParams = {}): Promise<PermitTypePage> {
  const query = new URLSearchParams();
  if (params.category) query.set('category', params.category);
  if (params.status) query.set('status', params.status);
  if (params.q) query.set('q', params.q);
  if (params.limit) query.set('limit', String(params.limit));
  if (params.cursor) query.set('cursor', params.cursor);
  const path = '/api/v1/permit-types';

  return apiFetch<PermitTypePage>(query.size > 0 ? `${path}?${query.toString()}` : path);
}

/** Full type definition (the draft, if any). `404 ECR-PRM-0404` if there is no such type. */
export function getPermitType(code: string): Promise<PermitType> {
  return apiFetch<PermitType>(`/api/v1/permit-types/${encodeURIComponent(code)}`);
}

/**
 * How many permits the type has and how many rows in each of its PUBLISHED tables (counts only).
 * Permission `Registry.View`; `404 ECR-PRM-0404` if there is no such type.
 */
export function getPermitTypeUsage(code: string): Promise<PermitTypeUsage> {
  return apiFetch<PermitTypeUsage>(`/api/v1/permit-types/${encodeURIComponent(code)}/usage`);
}

/** Creates a type as a draft. `409 ECR-PRM-4091` — the code is taken. Permission `Permit.EditType`. */
export function createPermitType(body: CreatePermitTypeRequest): Promise<PermitType> {
  return apiFetch<PermitType>('/api/v1/permit-types', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Replaces the DRAFT definition entirely. `409 ECR-PRM-4093` — the `rowVersion` token is stale or there is no open
 * draft; `422 ECR-PRM-0422` — the composition does not hold together (`messageKey` says which case).
 */
export function replacePermitType(code: string, body: ReplacePermitTypeRequest): Promise<PermitType> {
  return apiFetch<PermitType>(`/api/v1/permit-types/${encodeURIComponent(code)}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/** Deletes a never-published type without permits. `409 ECR-PRM-4094` — published or has permits. */
export function deletePermitType(code: string): Promise<void> {
  return apiFetch<void>(`/api/v1/permit-types/${encodeURIComponent(code)}`, { method: 'DELETE' });
}

/** Publishes the draft atomically (header + all tables). Permission `Permit.PublishType`. */
export function publishPermitType(code: string, body: PublishPermitTypeRequest): Promise<PermitType> {
  return apiFetch<PermitType>(`/api/v1/permit-types/${encodeURIComponent(code)}/publish`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/** Opens a draft of a new version of a published type. `409 ECR-PRM-4093` — a draft already exists or the type is not published. */
export function openPermitTypeVersion(code: string): Promise<PermitType> {
  return apiFetch<PermitType>(`/api/v1/permit-types/${encodeURIComponent(code)}/new-version`, {
    method: 'POST',
  });
}
