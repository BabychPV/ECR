import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Sync policy of the reference from AF for the collection entity (`D-212`). */
export type RegistrySyncPolicy = components['schemas']['SetRegistrySyncPolicyRequest'];
export type RegistryMissingPolicy = components['schemas']['RegistryMissingPolicy'];
export type SourceEntityWithPolicy = components['schemas']['SourceEntityDto'];

/*
 * ⛔ The URL is written out in full, not assembled from a helper: the same approach
 * as `features/integration/sourceEntityApi.ts`: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the `/api/v1/…` literal
 * with the method next to it.
 *
 * The consumer is the `RegistrySyncPolicyModal.tsx` form from the Entities tab of the connection
 * drawer (`SourceEntitiesTab.tsx`, D-212 PR-8).
 */

/**
 * Replaces the reference sync policy as a whole (`PUT`, not a patch).
 *
 * ⚠ The entity is not bound to a reference: `422 ECR-REQ-0422`
 * (`registrySyncPolicyNotBound`); without the right to the reference data: `403`.
 */
export function setRegistrySyncPolicy(
  sourceEntityId: number,
  policy: RegistrySyncPolicy,
): Promise<SourceEntityWithPolicy> {
  return apiFetch<SourceEntityWithPolicy>(`/api/v1/sources/${sourceEntityId}/registry/policy`, {
    method: 'PUT',
    body: JSON.stringify(policy),
  });
}
