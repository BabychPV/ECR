import { keepPreviousData, useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { copyParam, fetchSubmissionTarget } from './api';
import { submissionTargetKey, type SubmissionTarget } from './submissionTargetKey';

// Apart from `api.ts`: what the sheet actions ask the server; the grid does not need it (chunk budget).

/** Body of a sheet recall (`BE-31`). */
export type RecallSheetRequest = components['schemas']['RecallSheetRequest'];

/**
 * Whether the CURRENT user can recall the sheet: the author of the submission, level `Submit`,
 * no route step signed. The decision is the server's; the client does not guess it.
 *
 * ⚠ The key is under the prefix `['document', id, period]` for the same reason as
 * the history: any workflow action resets this response too.
 */
export function useRecallAvailability(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  enabled: boolean,
  sheetCopyId: number | null = null,
): UseQueryResult<components['schemas']['RecallAvailabilityDto']> {
  return useQuery({
    queryKey: ['document', documentId, periodKey, 'recall', sheetDefId, sheetCopyId],
    queryFn: () =>
      apiFetch<components['schemas']['RecallAvailabilityDto']>(
        `/api/v1/documents/${String(documentId)}/recall?sheetDefId=${String(sheetDefId)}&periodKey=${String(periodKey)}${sheetCopyId === null ? '' : `&sheetCopyId=${String(sheetCopyId)}`}`,
      ),
    enabled,
  });
}

/** Whether the current user can edit values of a submitted sheet (D-442/D-445); the type comes from the generated schema. */
export type ApproverEditAvailability = components['schemas']['ApproverEditAvailabilityDto'];

/**
 * ✎ debt D-445: whether this user's edit of a SUBMITTED sheet will pass on the server: only the approver
 * of the current route step. The decision is the server's, by the same rule as the write; the client does not guess it (step role,
 * route, grant are known only to the server). The response is only for the screen form: the write checks the rule anyway.
 *
 * ⚠ The key is under the prefix `['document', id, period]`, like `useRecallAvailability`: approval of a step moves
 * the queue on, and `SheetActions` resets exactly this prefix after each action.
 *
 * @param enabled the request is made only for a submitted sheet (`editsDeferToServer`).
 */
export function useApproverEditAvailability(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  enabled: boolean,
  sheetCopyId: number | null = null,
): UseQueryResult<ApproverEditAvailability> {
  return useQuery({
    queryKey:
      sheetCopyId === null
        ? ['document', documentId, periodKey, 'approver-edit', sheetDefId]
        : ['document', documentId, periodKey, 'approver-edit', sheetDefId, sheetCopyId],
    queryFn: () =>
      apiFetch<ApproverEditAvailability>(
        `/api/v1/documents/${String(documentId)}/approver-edit?sheetDefId=${String(sheetDefId)}&periodKey=${String(periodKey)}${copyParam(sheetCopyId)}`,
      ),
    enabled,
  });
}

/**
 * Submission target period (D-441): the earliest unsubmitted `Open`/`Grace`, the next one, open periods to choose from
 * and statuses of the monthly columns. The decision is the server's: the period state for submission is EFFECTIVE (by dates).
 *
 * ✎ D-441 "skeleton flicker": when the sheet or period changes (new key), the response of the PREVIOUS key remains
 * (`keepPreviousData`), so the action row is not replaced by a skeleton for one request. ⛔ This response is only for the row FORM:
 * `isPlaceholderData === true` means "the target is still of another sheet/period", and submitting by it is not allowed:
 * `useSheetActions` then disables "Submit" (`submit.checking`) and takes the target only from non-placeholder data.
 */
export function useSubmissionTarget(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null = null,
  /** ✎ submitted-months AC-3: yearly layout: states of ALL months are re-read (polling watches only the anchor). */
  refetchMs: number | false = false,
): UseQueryResult<SubmissionTarget> {
  return useQuery({
    queryKey: submissionTargetKey(documentId, sheetDefId, periodKey, sheetCopyId),
    queryFn: () => fetchSubmissionTarget(documentId, sheetDefId, periodKey, sheetCopyId),
    placeholderData: keepPreviousData,
    refetchInterval: refetchMs,
  });
}
