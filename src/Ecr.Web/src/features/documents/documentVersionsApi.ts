import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * Document versions and the difference between them (`ФВ-5.22`).
 *
 * ⛔ A "version" is a SUBMISSION SNAPSHOT (`calc.SubmissionSnapshot`); no other saved
 * document versions exist. So the list is empty not because something broke,
 * but because the document has never been submitted — and this must be said in words
 * (`DocumentVersionCompare`), not with an empty list.
 *
 * ⚠ Types come from the generated schema (`D-137`). A handwritten copy of the response shape
 * would silently diverge from the server: a field the server does not return would give
 * `undefined` where the compiler promised a string.
 */
export type DocumentVersion = components['schemas']['DocumentVersionDto'];
export type DocumentCompare = components['schemas']['DocumentCompareDto'];
export type CellChange = components['schemas']['CellChangeDto'];
export type RowChange = components['schemas']['RowChangeDto'];

/**
 * A changed document header field (`ФВ-9.4`) — the same style as `CellChange`:
 * value as a string, type is the `null|date|bool|ref|unit` convention. Without a human-readable
 * field name (`Label`): the contract deliberately carries only the code (comment on
 * `HeaderFieldChangeDto` in `schema.d.ts`), the client resolves the name itself
 * (`HeaderChangesBlock`, `DocumentVersionCompare.tsx`).
 */
export type HeaderFieldChange = components['schemas']['HeaderFieldChangeDto'];

/**
 * The `to` value meaning "current document state", rather than a saved snapshot.
 *
 * ⛔ A string, not `null` or `0`: that is how the server accepts it
 * (`?to=current`), and it rejects any other value with
 * `ECR-DOC-0422 .compareVersion`. A second representation of the same thing ("empty
 * means current") would diverge from the server at the first change.
 */
export const CurrentState = 'current';

/** What we compare with: a saved version or the current state. */
export type CompareTarget = number | typeof CurrentState;

/**
 * Address of the version list for a period.
 *
 * ⛔ Exactly one parameter — `periodKey`. The ceiling (200) is set by the SERVER, and the client
 * has no right to ask for more or for less: a `?limit=…` added here would
 * silently change the behaviour described by the contract, and it could be verified
 * only on the server.
 *
 * ⚠ A separate function, not a string at the call site, precisely so a test can verify
 * the address CHARACTER BY CHARACTER — otherwise an "extra parameter" would be caught only by a reviewer's eye.
 */
export function documentVersionsUrl(documentId: number, periodKey: number): string {
  return `/api/v1/documents/${String(documentId)}/versions?periodKey=${String(periodKey)}`;
}

/**
 * Address of the difference between two versions.
 *
 * ⚠ The same reason as above: the ceiling of each list (1000 entries) and the
 * `truncated` flag are computed by the server. The client only names the two versions.
 */
export function documentCompareUrl(
  documentId: number,
  from: number,
  to: CompareTarget,
): string {
  return `/api/v1/documents/${String(documentId)}/compare?from=${String(from)}&to=${String(to)}`;
}

/**
 * Document submission snapshots for a period, newest first (the ceiling of 200 is on the server).
 *
 * ⚠ The key is under the `['document', id, period]` prefix — as in the transition log
 * (`features/workflow/api.ts`): any workflow action resets this
 * prefix, so a just-made submission appears in the list without a separate
 * link between components.
 *
 * @param enabled the request runs only when the block is expanded (`L2`).
 */
export function useDocumentVersions(
  documentId: number,
  periodKey: number,
  enabled: boolean,
): UseQueryResult<DocumentVersion[]> {
  return useQuery({
    queryKey: ['document', documentId, periodKey, 'versions'],
    queryFn: () => apiFetch<DocumentVersion[]>(documentVersionsUrl(documentId, periodKey)),
    enabled,
  });
}

/**
 * Difference between two versions.
 *
 * ⛔ `from` as a separate state, not "the first of the list": the comparison is started by a person,
 * and a silent choice on their behalf would mean the screen shows a difference nobody
 * asked for.
 *
 * @param from source version; `null` — the comparison has not been requested yet.
 */
export function useDocumentCompare(
  documentId: number,
  from: number | null,
  to: CompareTarget,
): UseQueryResult<DocumentCompare> {
  return useQuery({
    queryKey: ['document', documentId, 'compare', from, to],
    queryFn: () => apiFetch<DocumentCompare>(documentCompareUrl(documentId, from ?? 0, to)),
    enabled: from !== null,

    /*
     * ⛔ Retry is disabled deliberately. Failures of this endpoint are `404`
     * (`ECR-DOC-0404`, no such version) and `422` (`ECR-DOC-0422`, versions of different
     * periods or an unparsable value); neither of them will change on
     * retry, and three attempts turn an instant response into a wait,
     * after which the person sees the same text.
     */
    retry: false,
  });
}

/** A document header field together with its current value (`GET …/documents/{id}/header`). */
export type DocumentHeaderField = components['schemas']['DocumentHeaderFieldDto'];

/** Address of the document header (`DocumentHeaderPanel.tsx` — the same one, here read-only). */
function documentHeaderUrl(documentId: number): string {
  return `/api/v1/documents/${String(documentId)}/header`;
}

/**
 * Header fields of the current template version — only for RESOLVING a code into a human-readable name
 * in `HeaderChangesBlock` (`DocumentVersionCompare.tsx`, `ФВ-9.4`).
 * `HeaderFieldChangeDto` carries only the code (the same symmetry as `CellChangeDto`
 * for a column), while `GET …/header` already returns `code` together with a localized
 * `label` — the same contract as `HeaderFieldDefDto`
 * (`GET …/template-versions/{id}/header-fields`, `headerFieldApi.ts`), which is
 * managed by ANOTHER session (the admin editor); it must NOT be resolved here: this
 * document's `templateVersionId` never passes through the client anywhere (`DocumentPage`,
 * `DocumentSummary` of the contract), and the live fields of the current version are the best
 * available approximation. A field removed from the template version is naturally absent
 * here — the caller falls back to the raw code (`HeaderChangesBlock`).
 *
 * ⚠ A separate query from `DocumentHeaderPanel.tsx` (a different cache key, not the same
 * `['document-header', documentId]`): a shared key would mean two
 * independent files silently agree BETWEEN THEMSELVES on the response shape under the same
 * `useQuery` key — should it ever diverge,
 * neither of them would know about it.
 *
 * @param enabled the request runs only when the comparison's `headerChanges` is
 * non-empty (`L2`) — resolving the name is not needed while there is nothing to resolve.
 */
export function useDocumentHeaderFields(
  documentId: number,
  enabled: boolean,
): UseQueryResult<DocumentHeaderField[]> {
  return useQuery({
    queryKey: ['document', documentId, 'header-fields-for-compare'],
    queryFn: () =>
      apiFetch<components['schemas']['DocumentHeaderDto']>(documentHeaderUrl(documentId)).then(
        (dto) => dto.fields,
      ),
    enabled,
  });
}
