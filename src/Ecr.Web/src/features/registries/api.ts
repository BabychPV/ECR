import { useMutation, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { CreateRegistryDto, RegistryDefDto, RegistryEntryImportReport } from '@/api/types';

/**
 * How long the Lookup registry entries on the document screen count as fresh: returning to the tab earlier does not
 * re-download the registry (up to 50k entries), later — one refetch on focus.
 *
 * ⛔ AN-108 / P2-04: one constant for ALL observers of the key `queryKeys.registries.entries(code)` on the document
 * page (grid, header). TanStack Query computes freshness per observer, and a focus refetch
 * fires if even one is stale: a header with the 30 s default reduced the grid's 5 min to nothing.
 */
export const LookupEntriesStaleTimeMs = 5 * 60_000;

/** "Where used" — the single shape of `GET /…/usage` (directive №15). */
export type UsageResponse = components['schemas']['UsageResponse'];

/*
 * ⛔ The address in EACH function is written in full, not assembled from a helper.
 * The guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks in the client code for
 * exactly the literals `/api/v1/…` with the method next to them; a prefix extracted
 * into a helper would make the action "unreachable from the UI" for the guard.
 */

/**
 * Creates a registry container — **without a single field** (directive №11, T4).
 *
 * ⛔ Fields are created by a separate action, by the same constructor that already edits
 * an existing registry (`FR-8.12`): the first field is almost always key, and this decision
 * nobody has decided yet.
 */
export function createRegistry(body: CreateRegistryDto): Promise<RegistryDefDto> {
  return apiFetch<RegistryDefDto>('/api/v1/registries', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/**
 * Where a registry DEFINITION is used (`BE-24`): template columns, fields
 * of neighbouring registries, methodology substances, source entities.
 *
 * ⛔ This is a different question from `entryReferences` below: that one says why ONE entry
 * could not be removed, and this one — what will break if the registry is touched as a whole.
 *
 * ⚠ `total` and the length of `items` are different numbers: the list is cut to the twenty
 * first, the counter is honest.
 */
export function registryUsage(code: string): Promise<UsageResponse> {
  return apiFetch<UsageResponse>(`/api/v1/registries/${encodeURIComponent(code)}/usage`);
}

/**
 * Documents in whose cells or header ONE registry entry stands (FR-8.14), — only those visible to the reader
 * (`Document.View` in the project). The kind of each row is `document`; `total` — all such documents.
 */
export function registryEntryUsage(code: string, entryId: number): Promise<UsageResponse> {
  return apiFetch<UsageResponse>(`/api/v1/registries/${encodeURIComponent(code)}/entries/${entryId}/usage`);
}

/** Refusal code "data references the entry" (`FR-8.6`, `FR-8.7`). */
const ENTRY_IN_USE = 'ECR-REG-0409';

/**
 * How many cells reference an entry that was refused deletion.
 *
 * ⛔ Returns `null`, not `0`, when the refusal is different or there is no counter in it.
 * Zero here would be a lie of the same kind as "0 remarks" for a document that was
 * never checked: it asserts a fact the server did not state.
 */
export function entryReferences(error: unknown): number | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== ENTRY_IN_USE) {
    return null;
  }

  const references = error.problem.extensions2?.['references'];

  return typeof references === 'number' ? references : null;
}

/** The kind of reference to an entry and how many such references there are (`V-08`). */
interface EntryReferenceKind {
  readonly kind: string;
  readonly count: number;
}

/**
 * Who exactly references an entry whose deletion was refused: cells, other
 * registry entries, methodology constants… (`referenceKinds` in the refusal).
 *
 * ⛔ V-08: the bare number ("3 references") does not say where to go to fix it. An empty
 * list is a refusal without a breakdown (old server), and then the screen stays with
 * the number alone and does not invent a kind.
 */
export function entryReferenceKinds(error: unknown): readonly EntryReferenceKind[] {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== ENTRY_IN_USE) {
    return [];
  }

  const kinds = error.problem.extensions2?.['referenceKinds'];
  if (kinds === null || typeof kinds !== 'object') return [];

  return Object.entries(kinds as Record<string, unknown>)
    .filter((pair): pair is [string, number] => typeof pair[1] === 'number' && pair[1] > 0)
    .map(([kind, count]) => ({ kind, count }));
}

/**
 * Imports registry entries from CSV (`BE-24`, step 3).
 *
 * ⚠ One endpoint for both the preview and the apply call: the contract does NOT
 * carry a preview token, unlike `ImportPanel.tsx` (that document import), and
 * distinguishes the intent by the boolean `dryRun` itself. The second call confirms the intent
 * by re-reading THE SAME file — there is no token here at all that could be presented
 * instead of the file.
 *
 * ⛔ The response is ALWAYS `200`: row errors (`RegistryEntryImportReport.errors`)
 * are data for whoever imports, not an HTTP refusal. `EcrApiError` arises here
 * only on `403`/`404`/`422` (right, registry, file columns) — before the
 * server manages to read even one data row.
 */
export function importRegistryEntries(
  code: string,
  file: File,
  dryRun: boolean,
): Promise<RegistryEntryImportReport> {
  const form = new FormData();

  // ⚠ The field name is `file`, as in `ImportPanel.tsx`: the controller accepts
  // `IFormFile file`, and any other name gives 400 with an empty body.
  form.append('file', file);

  return apiFetch<RegistryEntryImportReport>(
    `/api/v1/registries/${encodeURIComponent(code)}/entries/import?dryRun=${dryRun ? 'true' : 'false'}`,
    { method: 'POST', body: form },
  );
}

/**
 * Deletes a registry entry (`FR-8.6`, directive №15 `BE-01`).
 *
 * ⛔ The handler existed on the server and had no consumer in the UI:
 * an entry could be deleted only by hand in the database.
 *
 * ⚠ There is deliberately NO `onError` here. The refusal `ECR-REG-0409` is not a failure but
 * an answer on the merits: data references the entry, and the right next action is to
 * close it with a date (`POST …/validity`), not to repeat the same request.
 * This must be shown by a dialog that knows about both actions; a "something went wrong" banner
 * with a "retry" button would suggest exactly what will not work.
 *
 * ⚠ `code` in the path is not decorative: the server checks that the entry belongs to the registry
 * and answers `404` for a foreign one.
 */
export function useDeleteRegistryEntry(code: string): UseMutationResult<void, Error, number> {
  const queryClient = useQueryClient();

  return useMutation<void, Error, number>({
    /*
     * ⚠ `handled` is a declaration for the safety net in `app/queryClient.ts`:
     * the refusal is shown by the dialog, reading `remove.error` in render
     * (`RegistriesPage.tsx:98`, `:387`), not the `onError` callback. Without this
     * line the net would see a mutation without a handler and add a second toast on top of
     * the explanation — exactly the duplication it was meant to guard against.
     */
    meta: { handled: true },
    mutationFn: (entryId: number) =>
      apiFetch<void>(
        `/api/v1/registries/${encodeURIComponent(code)}/entries/${entryId}`,
        { method: 'DELETE' },
      ),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.entries(code) });
    },
  });
}
