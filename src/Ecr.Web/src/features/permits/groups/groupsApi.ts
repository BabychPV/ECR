import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/*
 * ⛔ The address of each action is written in full (the `/api/v1/…` literal together with the method next to it): this is how the guard reads it
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` (Permits, type groups, PRMG).
 */

export type PermitGroupDto = components['schemas']['PermitGroupDto'];
export type PermitGroupTypeDto = components['schemas']['PermitGroupTypeDto'];
export type CreatePermitGroupRequest = components['schemas']['CreatePermitGroupRequest'];
export type UpdatePermitGroupRequest = components['schemas']['UpdatePermitGroupRequest'];
export type ReplacePermitGroupTypesRequest = components['schemas']['ReplacePermitGroupTypesRequest'];

const Json = { 'Content-Type': 'application/json' } as const;

/** All permit type groups (code, names and description in languages, composition, activity, usage). Permission `Registry.View`. */
export function listPermitGroups(): Promise<PermitGroupDto[]> {
  return apiFetch<PermitGroupDto[]>('/api/v1/permit-groups');
}

/** A group by code with the `rowVersion` token. `404 ECR-PRM-0405` if there is no group. Permission `Registry.View`. */
export function getPermitGroup(code: string): Promise<PermitGroupDto> {
  return apiFetch<PermitGroupDto>(`/api/v1/permit-groups/${encodeURIComponent(code)}`);
}

/**
 * Creates a group (and its hidden registry `PRMG_<code>`). `409 ECR-PRM-4097` - the code (or registry code) is taken;
 * `422 ECR-PRM-0422` - `messageKey` says the case (`permitGroupNameRequired`, `permitGroupCodeInvalid`, …).
 * Permission `Permit.EditType`.
 */
export function createPermitGroup(body: CreatePermitGroupRequest): Promise<PermitGroupDto> {
  return apiFetch<PermitGroupDto>('/api/v1/permit-groups', {
    method: 'POST',
    headers: Json,
    body: JSON.stringify(body),
  });
}

/** Name, description and activity of the group (deactivation - `isActive: false`). `409 ECR-PRM-4099` - the token is stale. */
export function updatePermitGroup(code: string, body: UpdatePermitGroupRequest): Promise<PermitGroupDto> {
  return apiFetch<PermitGroupDto>(`/api/v1/permit-groups/${encodeURIComponent(code)}`, {
    method: 'PUT',
    headers: Json,
    body: JSON.stringify(body),
  });
}

/** Replaces the group's composition entirely (published types in display order). `409 ECR-PRM-4099`, `422 ECR-PRM-0422`. */
export function replacePermitGroupTypes(code: string, body: ReplacePermitGroupTypesRequest): Promise<PermitGroupDto> {
  return apiFetch<PermitGroupDto>(`/api/v1/permit-groups/${encodeURIComponent(code)}/types`, {
    method: 'PUT',
    headers: Json,
    body: JSON.stringify(body),
  });
}

/** Deletes a group not used by templates. `409 ECR-PRM-4098` - in use (only deactivate). */
export function deletePermitGroup(code: string): Promise<void> {
  return apiFetch<void>(`/api/v1/permit-groups/${encodeURIComponent(code)}`, { method: 'DELETE' });
}
