import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Registry hierarchy: levels (NAE plan N1). */
export type RegistryHierarchy = components['schemas']['RegistryHierarchyDto'];
export type RegistryLevel = components['schemas']['RegistryLevelDto'];
/** Registry tree: a flat list of nodes. */
export type RegistryTree = components['schemas']['RegistryTreeDto'];
export type RegistryTreeNode = components['schemas']['RegistryTreeNodeDto'];
type MoveBody = components['schemas']['MoveRegistryEntryRequest'];
type MoveResult = components['schemas']['MoveRegistryEntryResponse'];
type RetireBody = components['schemas']['RetireRegistryEntryRequest'];
type RetireResult = components['schemas']['RetireRegistryEntryResponse'];
type UnretireBody = components['schemas']['UnretireRegistryEntryRequest'];
type UnretireResult = components['schemas']['UnretireRegistryEntryResponse'];

/*
 * ⛔ The addresses are written in full, not assembled from a helper: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…` together with the method next to it.
 */

/** Levels of a hierarchical registry. */
export function getRegistryHierarchy(code: string): Promise<RegistryHierarchy> {
  return apiFetch<RegistryHierarchy>(`/api/v1/registries/${encodeURIComponent(code)}/hierarchy`);
}

/**
 * The tree as a flat list (the client assembles it by `parentEntryId`).
 *
 * ⚠ `q` empty - the parameter is not sent: without `q` the server returns the whole tree, while `q=` as an empty string is extra noise in the log.
 */
export function getRegistryTree(code: string, includeRetired: boolean, q: string): Promise<RegistryTree> {
  const query = new URLSearchParams();
  if (includeRetired) query.set('includeRetired', 'true');
  if (q.trim() !== '') query.set('q', q.trim());
  const suffix = query.size > 0 ? `?${query.toString()}` : '';

  // ⚠ The suffix is appended AFTER the address literal: the path guard reads the template as `…/tree{p}` and would not find the action.
  return apiFetch<RegistryTree>(`/api/v1/registries/${encodeURIComponent(code)}/tree` + suffix);
}

/**
 * Moving a node (a new parent and/or the order among siblings).
 *
 * ⚠ A forbidden place (level order, cycle, depth) - `422 ECR-REG-0422`.
 */
export function moveRegistryEntry(code: string, id: number, body: MoveBody): Promise<MoveResult> {
  return apiFetch<MoveResult>(`/api/v1/registries/${encodeURIComponent(code)}/entries/${String(id)}/move`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Soft retirement of a node: the validity window is closed, the node is not deleted.
 *
 * ⚠ A node with live children without `cascade` - `409 ECR-REG-0409 nodeHasLiveChildren`.
 */
export function retireRegistryEntry(code: string, id: number, body: RetireBody): Promise<RetireResult> {
  return apiFetch<RetireResult>(`/api/v1/registries/${encodeURIComponent(code)}/entries/${String(id)}/retire`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Returning a closed node (human 04.11): the validity window is opened, the children stay closed.
 *
 * ⚠ A closed ancestor without `withAncestors` - `409 ECR-REG-0409 parentRetired` (`ancestorIds`); the taken NAE number -
 * `409 ECR-REG-4094 naeCodeTaken`; the registry key - `409 ECR-REG-4092`.
 */
export function unretireRegistryEntry(code: string, id: number, body: UnretireBody): Promise<UnretireResult> {
  return apiFetch<UnretireResult>(`/api/v1/registries/${encodeURIComponent(code)}/entries/${String(id)}/unretire`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Final deletion of a closed or deleted entry, if it is not used anywhere.
 *
 * ⚠ An active entry - `409 ECR-REG-0409 purgeActive` (close it first); a used one - `409 ECR-REG-0409 entryUsed` with `referenceKinds`.
 */
export function purgeRegistryEntry(code: string, id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/registries/${encodeURIComponent(code)}/entries/${String(id)}/purge`, {
    method: 'DELETE',
  });
}
