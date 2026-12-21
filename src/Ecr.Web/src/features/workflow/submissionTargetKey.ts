import type { components } from '@/api/schema';

/** Submission target of a sheet for a period (`GET …/submission-target`). */
export type SubmissionTarget = components['schemas']['SubmissionTargetDto'];

/**
 * Response key of `GET …/submission-target` for a sheet and the period open on screen.
 *
 * ⚠ A separate prefix, not `['document', id, period]`: the submission goes to a DIFFERENT period than the open one (D-441),
 * and resetting the open period's key would not refresh this response. `SheetActions` resets
 * `['submission-target', id]` after every workflow action.
 *
 * ✎ perf-live-doc96 (budget D-132): a separate module without requests — the document page takes the key statically, and the request itself
 * (`fetchSubmissionTarget` with batching, `./api`) — by lazy import, outside the route weight.
 */
export function submissionTargetKey(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null = null,
): readonly unknown[] {
  return sheetCopyId === null
    ? ['submission-target', documentId, sheetDefId, periodKey]
    : ['submission-target', documentId, sheetDefId, periodKey, sheetCopyId];
}
