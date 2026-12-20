import { apiFetch } from '@/api/client';
import type { components, paths } from '@/api/schema';

/** "Where used" of a permit: counters and places (`GET /api/v1/permits/{id}/usages`). */
export type PermitUsage = components['schemas']['PermitUsageDto'];

/** One place: a header field (`header`) or a table row cell (`cell`) of a document. */
export type PermitUsageItem = components['schemas']['PermitUsageItemDto'];

/** Request parameters as the contract describes them (`paths['/api/v1/permits/{id}/usages']`). */
export type PermitUsageQuery = NonNullable<paths['/api/v1/permits/{id}/usages']['get']['parameters']['query']>;

/**
 * Documents in which the permit is chosen as the value of a header field or table column (PERMIT-USAGE, plan item 3). The right
 * `Registry.View` and the read grant of the type's header registry; the response includes only documents of projects the reader
 * can see (`Document.View`). `periodKey` - only this period; `limit` 1..500 (the server gives 200 by default),
 * the counters count everything, `truncated` says the list is cut. `404 ECR-PRM-0404` if there is no permit.
 *
 * ⛔ The address is written in full, not assembled from a helper: the `EndpointCoverageTests` guard searches for a literal.
 */
export function getPermitUsages(id: number, query: PermitUsageQuery = {}): Promise<PermitUsage> {
  const params = new URLSearchParams();
  if (query.periodKey !== undefined) params.set('periodKey', String(query.periodKey));
  if (query.limit !== undefined) params.set('limit', String(query.limit));
  const path = `/api/v1/permits/${String(id)}/usages`;

  return apiFetch<PermitUsage>(params.size > 0 ? `${path}?${params.toString()}` : path);
}
