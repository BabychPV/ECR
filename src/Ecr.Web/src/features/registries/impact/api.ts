import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Documents affected by a registry edit (`GET …/impact`, RT-25). */
export type RegistryImpactResponse = components['schemas']['RegistryImpactResponse'];

/** One affected document: the period, its state and the methodologies through which it depends. */
export type RegistryImpactItem = components['schemas']['RegistryImpactItemDto'];

/*
 * ⛔ The address is written in full, not assembled from a helper: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…`.
 */

/**
 * Which documents depend on the registry, in the months that can be recalculated.
 *
 * ⛔ The server leaves out a closed month after the end of the project window. This call does not queue a recalculation: it is only
 * a read, the action (`recalculate-impacted`) is enabled by the person separately.
 *
 * ⚠ `total` is the number of affected documents, `items` is cut by the page; `truncated` — the sample
 * hit the server ceiling, so the real number is larger than `total`.
 */
export function registryImpact(code: string): Promise<RegistryImpactResponse> {
  return apiFetch<RegistryImpactResponse>(`/api/v1/registries/${encodeURIComponent(code)}/impact`);
}

/** Start of the recalculation of affected: documents from `impact` (`null` — all available) and a mandatory reason. */
export type RecalculateImpactedRequest = components['schemas']['RecalculateImpactedRequest'];

/** `202`: one `jobId` for the whole set; the state — `GET /api/v1/jobs/{jobId}`. */
export type RecalculateImpactedAccepted = components['schemas']['JobAcceptedResponse'];

/**
 * Queues the recalculation of affected documents (`POST …/recalculate-impacted`, RT-25).
 *
 * ⛔ The recalculation is never automatic (`R-14`): the call is a person's action over the `registryImpact` list.
 * The server refuses a document with no month to recalculate with `422`; a job being "done" means "queued", not "recalculated".
 */
export function recalculateImpacted(
  code: string,
  body: RecalculateImpactedRequest,
): Promise<RecalculateImpactedAccepted> {
  return apiFetch<RecalculateImpactedAccepted>(
    `/api/v1/registries/${encodeURIComponent(code)}/recalculate-impacted`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    },
  );
}