import {
  keepPreviousData,
  useInfiniteQuery,
  useQuery,
  type UseInfiniteQueryResult,
  type InfiniteData,
  type UseQueryResult,
} from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { submissionTargetKey, type SubmissionTarget } from './submissionTargetKey';

/** Event of the sheet state transition journal (`BE-11b`); the type comes from the generated schema. */
export type WorkflowEvent = components['schemas']['WorkflowEventDto'];

/**
 * Journal of document transitions for a period, newest first.
 *
 * ⚠ The key starts with `['document', id, period]` on purpose: `SheetActions`
 * resets exactly this prefix after each action, so a submission just made
 * appears in the expanded history without a separate link between components.
 *
 * @param enabled the request is made only when the block is expanded.
 */
export function useWorkflowHistory(
  documentId: number,
  periodKey: number,
  enabled: boolean,
  sheetCopyId: number | null = null,
  year = false,
): UseQueryResult<WorkflowEvent[]> {
  return useQuery({ ...workflowHistoryQuery(documentId, periodKey, sheetCopyId, year), enabled });
}

/** ✎ RS: the event belongs to this sheet — same code AND same copy (`null`/absent = the original). */
export function isEventOfSheet(event: WorkflowEvent, sheetCode: string, sheetCopyId: number | null): boolean {
  return event.sheetCode === sheetCode && (event.sheetCopyId ?? null) === (sheetCopyId ?? null);
}

/**
 * ✎ LIVE-STATUS: key and reader of the transition log — ONE pair for `useWorkflowHistory` and the live banner
 * ("Status changed by …" reads the author from the same cache entry; no second key for the same data).
 */
export function workflowHistoryQuery(
  documentId: number,
  periodKey: number,
  sheetCopyId: number | null = null,
  year = false,
) {
  return {
    // ✎ RS: a copy has its own entry; the original's key and URL are unchanged (no param = originals only).
    // ✎ LAND-YEAR L7b: `year` — events of every month of the year (a `YearWithMonthColumns` document), each with its
    // `periodKey`; an entry of its own under the same `['document', id, period]` prefix (workflow actions reset it too).
    queryKey: (year
      ? ['document', documentId, periodKey, 'workflow-history-year', sheetCopyId]
      : sheetCopyId === null
        ? ['document', documentId, periodKey, 'workflow-history']
        : ['document', documentId, periodKey, 'workflow-history', sheetCopyId]) as readonly unknown[],
    queryFn: () =>
      apiFetch<WorkflowEvent[]>(
        `/api/v1/documents/${String(documentId)}/workflow/history?periodKey=${String(periodKey)}${copyParam(sheetCopyId)}${year ? '&year=true' : ''}`,
      ),
    // Going through the months of a year reads the same answer; every workflow action resets it by its key.
    ...(year ? { staleTime: 30_000 } : {}),
  };
}

function copyParam(sheetCopyId: number | null): string {
  return sheetCopyId === null ? '' : `&sheetCopyId=${String(sheetCopyId)}`;
}

/** Row of the sheet action log (a cell edit by a person or a process action); the type comes from the generated schema. */
export type SheetActivityItem = components['schemas']['SheetActivityItem'];

/** Page of the sheet action log. */
export type SheetActivityPage = components['schemas']['SheetActivityPage'];

/** Page size of the sheet log in the History panel. */
export const SheetActivityPageSize = 50;

/**
 * Log of actions on a sheet for a period (History panel, "Sheet log" mode): value edits by people and process actions with
 * a comment, newest first, keyset by 50.
 *
 * ⚠ The key is under the prefix `['document', id, period]`: any workflow action (`SheetActions`) resets it,
 * so a rejection just made appears in the log without a link between components.
 *
 * @param includeSystem add system value changes (recalculation, integration); by default only human actions.
 * @param enabled the request is made only when the panel shows this mode.
 */
export function useSheetActivity(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  includeSystem: boolean,
  enabled: boolean,
  year = false,
): UseInfiniteQueryResult<InfiniteData<SheetActivityPage, string | null>> {
  return useInfiniteQuery({
    // ✎ LAND-YEAR L7b: `year` — the log of every month of the year merged by time, each row with its `periodKey`
    // (a `YearWithMonthColumns` document); without it the key and the URL are as before.
    queryKey: year
      ? ['document', documentId, periodKey, 'sheet-activity', sheetDefId, includeSystem, 'year']
      : ['document', documentId, periodKey, 'sheet-activity', sheetDefId, includeSystem],
    queryFn: ({ pageParam }: { pageParam: string | null }) =>
      apiFetch<SheetActivityPage>(
        `/api/v1/documents/${String(documentId)}/sheets/${String(sheetDefId)}/activity`
          + `?periodKey=${String(periodKey)}&includeSystem=${String(includeSystem)}&limit=${String(SheetActivityPageSize)}`
          + (year ? '&year=true' : '')
          + (pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor ?? null,
    enabled,
  });
}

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

/** What "Submit" will submit on a sheet (D-441); the type comes from the generated schema. */
export { submissionTargetKey, type SubmissionTarget };

/** Sheet state for the period of a monthly column: `Submitted`/`Approved` are marked in the header. */
export type MonthColumnStatus = components['schemas']['MonthColumnStatusDto'];

/** Submission target of one sheet as a separate request (the server's exact refusal, if there is one). */
function fetchOneSubmissionTarget(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null,
): Promise<SubmissionTarget> {
  return apiFetch<SubmissionTarget>(
    `/api/v1/documents/${String(documentId)}/submission-target?sheetDefId=${String(sheetDefId)}&periodKey=${String(periodKey)}${copyParam(sheetCopyId)}`,
  );
}

/** Item of the compact batch response `GET …/submission-targets/compact`. */
type CompactTargetItem = components['schemas']['CompactSubmissionTargetItemDto'];
type CompactTarget = components['schemas']['CompactSubmissionTargetDto'];

/**
 * ✎ perf-doc93: the full target (same as `GET …/submission-target`) from the compact one: the server returns the month state once per month
 * (`monthStates`), and the month columns are in `monthColumnCodes`; `monthColumns` are the columns of the `monthTables` tables with the state of their
 * month, in the order of `monthColumnCodes` (the same way the server assembles it, `CompactSubmissionTargetDto.Expand`).
 */
export function expandCompactTarget(compact: CompactTarget): SubmissionTarget {
  const byMonth = new Map(compact.monthStates.map((state) => [state.periodKey % 100, state]));
  const tables = new Set(compact.monthTables);
  const monthColumns = (compact.monthColumnCodes ?? []).flatMap((code) => {
    const state = tables.has(code.tableDefId) ? byMonth.get(code.monthNumber) : undefined;
    return state === undefined
      ? []
      : [
          {
            tableDefId: code.tableDefId,
            columnCode: code.columnCode,
            monthNumber: code.monthNumber,
            periodKey: state.periodKey,
            sheetStatus: state.sheetStatus,
            canDecide: state.canDecide,
            canRecall: state.canRecall,
            canReturn: state.canReturn,
            unapprovedSourcePeriodKey: state.unapprovedSourcePeriodKey ?? null,
          },
        ];
  });

  return {
    targetPeriodKey: compact.targetPeriodKey ?? null,
    nextPeriodKey: compact.nextPeriodKey ?? null,
    periods: compact.periods,
    monthColumns,
    anchorUnapprovedSourcePeriodKey: compact.anchorUnapprovedSourcePeriodKey ?? null,
    monthColumnCodes: compact.monthColumnCodes ?? null,
  } as SubmissionTarget;
}

interface PendingTarget {
  readonly sheetDefId: number;
  readonly sheetCopyId: number | null;
  readonly resolve: (value: SubmissionTarget) => void;
  readonly reject: (reason: unknown) => void;
}

const pendingTargets = new Map<string, { documentId: number; periodKey: number; items: PendingTarget[] }>();

/**
 * ✎ perf-live-doc96: sheet submission target: requests made in one tick (tabs, grid, Issues of a yearly document
 * ask for ALL sheets together) go as ONE `GET …/submission-targets/compact`, not one request per sheet. Cache keys, responses and
 * refusals for each sheet are the same as before: a sheet without a target in the batch (the server would have refused) and any failure
 * of the batch are asked separately, so the person sees the same error. A single sheet is a separate request right away.
 *
 * ⚠ Reason: Land (20 sheets) sent 20 requests on opening through the background queue (≤ 2 at a time), ~2.8 s of network tail on
 * live (tester b59c).
 */
export function fetchSubmissionTarget(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null = null,
): Promise<SubmissionTarget> {
  return new Promise<SubmissionTarget>((resolve, reject) => {
    const batchKey = `${String(documentId)}|${String(periodKey)}`;
    let batch = pendingTargets.get(batchKey);
    if (batch === undefined) {
      batch = { documentId, periodKey, items: [] };
      pendingTargets.set(batchKey, batch);
      // A microtask, not a timer: collects requests of the same render tick and does not depend on the tests' fake timers.
      void Promise.resolve().then(() => flushSubmissionTargets(batchKey));
    }
    batch.items.push({ sheetDefId, sheetCopyId, resolve, reject });
  });
}

function sheetRefKey(sheetDefId: number, sheetCopyId: number | null): string {
  return `${String(sheetDefId)}|${String(sheetCopyId ?? 0)}`;
}

function settleAlone(documentId: number, periodKey: number, item: PendingTarget): void {
  fetchOneSubmissionTarget(documentId, item.sheetDefId, periodKey, item.sheetCopyId).then(item.resolve, item.reject);
}

async function flushSubmissionTargets(batchKey: string): Promise<void> {
  const batch = pendingTargets.get(batchKey);
  pendingTargets.delete(batchKey);
  if (batch === undefined) return;
  const { documentId, periodKey, items } = batch;

  const unique = new Map<string, { sheetDefId: number; sheetCopyId: number | null }>();
  for (const item of items) unique.set(sheetRefKey(item.sheetDefId, item.sheetCopyId), item);
  if (unique.size <= 1) {
    for (const item of items) settleAlone(documentId, periodKey, item);
    return;
  }

  // ✎ perf-phase2 (review #1077): in chunks of `SubmissionTargetsChunk` sheets, so a hundred sheets in the query string do not hit
  // the URL length limit and do not silently fall into N separate requests. Chunks go in parallel; a chunk failure affects only its sheets separately.
  const refs = [...unique.values()];
  const chunks: (typeof refs)[] = [];
  for (let start = 0; start < refs.length; start += SubmissionTargetsChunk) chunks.push(refs.slice(start, start + SubmissionTargetsChunk));
  const replies = await Promise.all(chunks.map((chunk) => fetchTargetsChunk(documentId, periodKey, chunk)));
  const byKey = new Map<string, SubmissionTarget>();
  for (const reply of replies) for (const [key, target] of reply) byKey.set(key, target);

  for (const item of items) {
    const target = byKey.get(sheetRefKey(item.sheetDefId, item.sheetCopyId));
    if (target === undefined) settleAlone(documentId, periodKey, item);
    else item.resolve(target);
  }
}

/** The most sheets in one `GET …/submission-targets/compact` (the server accepts ≤ 200; the query string stays short). */
export const SubmissionTargetsChunk = 50;

/** One part of the batch; a failure or a non-array yields empty (those sheets are asked separately). */
async function fetchTargetsChunk(
  documentId: number,
  periodKey: number,
  refs: readonly { sheetDefId: number; sheetCopyId: number | null }[],
): Promise<Map<string, SubmissionTarget>> {
  const params = new URLSearchParams({ periodKey: String(periodKey) });
  for (const ref of refs) params.append('sheetDefId', String(ref.sheetDefId));
  if (refs.some((ref) => ref.sheetCopyId !== null)) {
    for (const ref of refs) params.append('sheetCopyId', String(ref.sheetCopyId ?? 0));
  }

  const byKey = new Map<string, SubmissionTarget>();
  try {
    // ✎ perf-doc93: compact form (Land, 20 sheets: 3.0 MB → 0.9 MB), expanded into the same target.
    const reply = await apiFetch<CompactTargetItem[]>(
      `/api/v1/documents/${String(documentId)}/submission-targets/compact?${params.toString()}`,
    );
    if (Array.isArray(reply)) {
      for (const entry of reply) {
        const target = entry.target != null ? expandCompactTarget(entry.target) : entry.full ?? null;
        if (target !== null) byKey.set(sheetRefKey(entry.sheetDefId, entry.sheetCopyId ?? null), target);
      }
    }
  } catch {
    // any chunk failure: its sheets separately (the same refusal as before)
  }

  return byKey;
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
