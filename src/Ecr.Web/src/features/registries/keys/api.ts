import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';

/** Request of the live key duplicate check (`POST …/keys/check`, RT-11). */
export type RegistryKeyCheckRequest = components['schemas']['RegistryKeyCheckRequest'];

/** Check result: how many entries were checked, how many duplicate groups, examples. */
export type RegistryKeyCheckResponse = components['schemas']['RegistryKeyCheckResponse'];

/** One key value that several entries already have. */
export type RegistryKeyDuplicate = components['schemas']['RegistryKeyDuplicateDto'];

/*
 * ⛔ The address is written in full, not assembled from a helper: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…`
 * together with the method next to it (see `features/registries/api.ts`).
 */

/**
 * A live check of duplicates of the future key on existing entries — BEFORE
 * saving the description (FEATURE-REGISTRY-TABLES §4.5, `AC-4`).
 *
 * ⛔ The server checks with the same algorithm as the key publication: "groups 0" here
 * means that publication will not refuse with `409 existingDuplicates` on the same
 * data. The examples should be shown exactly from here, not awaiting a refusal: the person
 * must see WHICH entries interfere before pressing "Publish".
 */
export function checkRegistryKey(
  code: string,
  body: RegistryKeyCheckRequest,
): Promise<RegistryKeyCheckResponse> {
  return apiFetch<RegistryKeyCheckResponse>(
    `/api/v1/registries/${encodeURIComponent(code)}/keys/check`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    },
  );
}

/** Refusal code "composite key conflict" (`ECR-REG-4092`). */
const KEY_CONFLICT = 'ECR-REG-4092';

/** Refusal case: the key is published on data that already has duplicates. */
const EXISTING_DUPLICATES = 'err.ECR-REG-4092.existingDuplicates';

/**
 * Duplicate examples from a description publication refusal (`409 existingDuplicates`).
 *
 * ⛔ `null`, not an empty list, when the refusal is different: "no examples" is
 * a statement about data that the server did not make in THAT refusal. The same code
 * `ECR-REG-4092` is carried by `keyTaken` too (an entry write), and there there are no examples by
 * meaning.
 */
export function existingDuplicates(error: unknown): readonly RegistryKeyDuplicate[] | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== KEY_CONFLICT) {
    return null;
  }

  const extensions = error.problem.extensions2;
  if (extensions?.['messageKey'] !== EXISTING_DUPLICATES) return null;

  const sample = extensions['sample'];
  return Array.isArray(sample) ? (sample as RegistryKeyDuplicate[]) : [];
}
