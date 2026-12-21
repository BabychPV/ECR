import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/*
 * ⛔ The address of each action is written in full (a `/api/v1/…` literal with the method next to it): that is how the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` (Permits, PM-08e) reads it.
 */

export type PermitListDto = components['schemas']['PermitListDto'];
export type PermitListUseDto = components['schemas']['PermitListUseDto'];
export type PermitListDetail = components['schemas']['PermitListDetailDto'];
export type PermitListValue = components['schemas']['PermitListValueDto'];
export type PermitListChange = components['schemas']['PermitListItemChange'];

/**
 * All permit pick lists in ONE request: shared registries, "type-only" lists, tables of the same permit — with
 * consumer columns and a value counter. The `Registry.View` permission. Replaces reading each type's definition separately.
 */
export function listPermitLists(): Promise<PermitListDto[]> {
  return apiFetch<PermitListDto[]>('/api/v1/permit-lists');
}

/** /** A list with values by key (`shared:…`, `type:…`, `permit:…`). `404 ECR-PRM-0404` if there is no such list. */
export function getPermitList(key: string): Promise<PermitListDetail> {
  return apiFetch<PermitListDetail>(`/api/v1/permit-lists/${encodeURIComponent(key)}`);
}

/**
 * Adds, changes and removes list values (all or nothing). A shared registry — the `Registry.EditData` permission, "type-only"
 * — `Permit.EditType` (`403` otherwise); a table of the same permit — `422 ECR-PRM-0422`.
 */
export function changePermitListItems(key: string, changes: readonly PermitListChange[]): Promise<PermitListDetail> {
  return apiFetch<PermitListDetail>(`/api/v1/permit-lists/${encodeURIComponent(key)}/items`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ changes }),
  });
}
