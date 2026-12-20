import { EcrApiError, apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * Outcome of a trial read of one mapping value (`ФВ-13.17`).
 *
 * ⚠ An alias of the generated type, not an own declaration (`D-137`) — the same
 * technique as in `piafCatalogApi.ts`: a field the server adds tomorrow should
 * appear here by itself.
 */
export type SourcePathProbeResult = components['schemas']['SourcePathProbeResult'];

/**
 * Tries ONE mapping value in the real source, without recording the result
 * (`ФВ-13.17`).
 *
 * ⛔ The address is written out IN FULL as one literal — the same technique as in
 * `piafCatalogApi.fetchSourceCatalog`: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…`, and
 * an address assembled from parts does not exist for it.
 */
export function probeSourcePath(dataSourceId: number, path: string): Promise<SourcePathProbeResult> {
  return apiFetch<SourcePathProbeResult>(`/api/v1/data-sources/${dataSourceId}/probe`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ path }),
  });
}

/** "The path is not in the source catalog" — the same code as in `ErrorCodes.cs`. */
const ProbePathNotFoundCode = 'ECR-INT-0404';

/** The `messageKey` by which the server marks exactly this refusal (not "there is no source at all"). */
const ProbePathNotFoundKey = 'err.ECR-INT-0404.sourcePathNotFound';

/**
 * Whether this is the refusal "the path is not in the source catalog" — the server added to it
 * hints of the nearest names (`suggestions`, up to 5).
 *
 * ⚠ `messageKey` is checked, not just the code: `ECR-INT-0404` is the same
 * code as "the data source does not exist" (`DataSourceHandlers.NotFound`), and
 * they differ precisely by the key.
 */
export function isProbePathNotFound(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === ProbePathNotFoundCode &&
    error.problem.extensions2?.['messageKey'] === ProbePathNotFoundKey
  );
}

/**
 * Hints of the nearest names, if the refusal is exactly about a missing path; otherwise
 * an empty list.
 *
 * ⚠ `L10`: an empty list is an expected state (the path is not similar to
 * any name of this level), not a sign of failure. The hints block hides exactly this
 * empty value — the decision belongs to the display, not to this function.
 */
export function probeSuggestions(error: unknown): readonly string[] {
  if (!isProbePathNotFound(error)) return [];

  const raw = (error as EcrApiError).problem.extensions2?.['suggestions'];

  return Array.isArray(raw) ? raw.filter((item): item is string => typeof item === 'string') : [];
}
