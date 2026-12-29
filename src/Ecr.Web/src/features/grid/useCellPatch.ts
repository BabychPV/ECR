import { refreshRequiredInputsAfterSave } from './requiredInputsServer';
import { useCallback, useEffect, useRef, useState } from 'react';
import { useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { EcrApiError, apiFetch } from '@/api/client';
import type { CellConflictDto, JobSettleResponse, JobStatus, PatchCellsRequest, PatchCellsResponse } from '@/api/types';
import { MoreConflictsExtension } from '@/api/types';
// ⚠ The "keep polling until" rule is taken from an existing module, not written a second time:
// `jobFollow.ts` already knows which states are terminal, and it arose from two copies
// of this rule that diverged (`Q-234`). Only the INTERVAL differs here — see
// `RecalculationPollMs`.
import { jobRefetchInterval, outcomeOf, pollInterval, type JobOutcome } from '@/features/workflow/jobFollow';
import { formatTime } from '@/shared/format';
import { QueuedPollSteps, randomJittered, stepOf } from '@/shared/polling/pollBackoff';
import { applyFreshSlices, invalidateSlicesForPeriods, markDocumentPeriodStale } from './sliceCache';
import { settleQueryOf, type SettleFresh, freshOfSettle } from './settleFresh';
import { afterSaved } from './afterSaved';
import { applyPatchLocally, patchCells, refreshStaleness } from './cellPatchRequest';
import { noteSettleRead, runEndAlreadyRead } from './sliceReadMarks';
import { noteSliceRead } from './sliceReadTime';
import { refreshDividedNumbers } from '@/features/permits/history/permitHistoryRead';
import { whenRefreshIssues } from '@/features/calculationIssues/refreshIssuesPiece';
import { isYearLayout } from '@/features/documents/yearLayout';
import { FormulasKind, namedJobs } from '@/features/documents/calcStatus/calcStatusModel';
import { askCalcStatusAgain, followedAutoRuns, markRecalcSeenAfterSave, setCalcStatusIfNotNewer, setCalcStatusOfEndedJob } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { noteJobFollowed } from '@/features/documents/calcStatus/followedJobs';
import { lastSavedAtOf } from '@/features/documents/issues/savedEdits';

// The patch request and its application to the cache are in `cellPatchRequest.ts` (`D-132`); re-exported for the grid and tests.
export {
  applyPatchLocally,
  buildRequest,
  patchCells,
  refreshStaleness,
  sendPatchBeacon,
  type PendingEdit,
} from './cellPatchRequest';

/**
 * Recalculation jobs already accounted for in slices (N-1): one job - one invalidation. `'skipped'` - the job wrote nothing
 * (AN-108 / P2-02) and did not touch slices; later, "unknown what was written" for it will still re-read the slices.
 */
const settledJobs = new Map<string, 'refetched' | 'skipped'>();

/**
 * How many jobs we remember as accounted for (P2-07). ⛔ The map grew with every recalculation job for the whole life of the tab
 * (an operator keeps it open for days, an edit = a job). Repeating a decision is needed only for recent jobs
 * (the grid and the follower catch up with the same one), so older ones are forgotten — in insertion order.
 */
const SettledJobsLimit = 256;

/**
 * Document recalculation jobs for a period, queued by edits and not yet accounted for in slices (AN-108 / P2-02),
 * with a queueing sequence number. The follower moves to a newer job without waiting for the older one, so
 * "the last one wrote nothing" does not yet mean "nothing was written": only the older job knows what it wrote.
 */
const pendingRecalculations = new Map<string, Map<string, number>>();
let recalculationSeq = 0;

/** When the edit's job was queued (`Date.now()`), by its id — for `runEndAlreadyRead` (AC-2); cleared on `settle`. */
const jobRegisteredAt = new Map<string, number>();

/**
 * PERF-16: ceiling of expected jobs. An entry is removed only when the job completes, and a follower that gave up
 * (long queue, disconnect) left it forever — in a tab open for days the map would grow with every edit.
 */
const PendingJobsPerKeyLimit = 64;
const PendingKeysLimit = 256;

/**
 * Mark "an old job was evicted due to the ceiling": it has sequence number 0, i.e. older than any, so the completion of
 * the next job sees "there is an unaccounted older one" and re-reads the slices (it will not get worse — only an extra re-request).
 */
const OverflowJobId = '#overflow';

/** Remembers a recalculation job queued by an edit (AN-108 / P2-02). */
function registerRecalculation(jobId: string, documentId: number, periodKey: number): void {
  const key = `${documentId}:${periodKey}`;
  const jobs = pendingRecalculations.get(key) ?? new Map<string, number>();
  if (!jobs.has(jobId)) jobs.set(jobId, (recalculationSeq += 1));
  if (!jobRegisteredAt.has(jobId)) {
    jobRegisteredAt.set(jobId, Date.now());
    while (jobRegisteredAt.size > SettledJobsLimit) {
      const oldest = jobRegisteredAt.keys().next();
      if (oldest.done === true) break;
      jobRegisteredAt.delete(oldest.value);
    }
  }
  pruneJobs(jobs);
  pendingRecalculations.set(key, jobs);
  while (pendingRecalculations.size > PendingKeysLimit) {
    const oldest = pendingRecalculations.keys().next();
    if (oldest.done === true || oldest.value === key) break;
    pendingRecalculations.delete(oldest.value);
  }
}

/** Keeps the newest `PendingJobsPerKeyLimit` jobs; the evicted ones are remembered by the `OverflowJobId` mark. */
function pruneJobs(jobs: Map<string, number>): void {
  if (jobs.size <= PendingJobsPerKeyLimit) return;
  const ordered = [...jobs].filter(([id]) => id !== OverflowJobId).sort((a, b) => a[1] - b[1]);
  for (const [id] of ordered.slice(0, ordered.length - (PendingJobsPerKeyLimit - 1))) jobs.delete(id);
  jobs.set(OverflowJobId, 0);
}

/** Test: how many jobs wait per `document:period` key (for checking the ceiling). */
export function pendingRecalculationCount(documentId: number, periodKey: number): number {
  return pendingRecalculations.get(`${documentId}:${periodKey}`)?.size ?? 0;
}

/**
 * Removes the job and all OLDER ones from the expected set; returns whether there was at least one among the older ones - i.e.
 * whether an unknown entry remained that this invalidation must cover.
 */
function takeRecalculation(jobId: string, documentId: number, periodKey: number): boolean {
  const key = `${documentId}:${periodKey}`;
  const jobs = pendingRecalculations.get(key);
  if (jobs === undefined) return false;
  const own = jobs.get(jobId);
  let olderPending = false;
  for (const [id, seq] of [...jobs]) {
    if (id === jobId || (own !== undefined && seq < own)) {
      if (id !== jobId) olderPending = true;
      jobs.delete(id);
    }
  }
  if (jobs.size === 0) pendingRecalculations.delete(key);
  return olderPending;
}

/**
 * Months a job wrote → periods whose slices the page keeps.
 *
 * ⛔ fx-year-page-stale-after-job: a "year" document keeps ALL months of the year in slices of the page's own month (the anchor), while the
 * job names each month. Opened on January, a written November matched no slice: the fresh answer of `settle` was dropped, nothing was
 * re-read, and the old number stood under "Recalculated". Any written month of the page's year IS the page - once, however many there are.
 */
function pagePeriodsOf(queryClient: QueryClient, documentId: number, periodKey: number, written: readonly number[]): readonly number[] {
  const card = queryClient.getQueryData<{ readonly templateLayout?: string | null; readonly periodKind?: string | null }>(
    ['document', documentId, periodKey],
  );
  if (!isYearLayout(card?.templateLayout, card?.periodKind)) return written;
  const yearOf = (period: number): number => Math.trunc(period / 100);

  return [...new Set(written.map((period) => (yearOf(period) === yearOf(periodKey) ? periodKey : period)))];
}

/**
 * N-1 (RC15): resets the document's slices for the period AFTER the recalculation completes - once per job.
 * Returns `false` if this job has already been handled (the grid and the background follower do not duplicate requests).
 *
 * ⛔ AN-108 / P2-02: `writtenCount === 0` (server: the recalculation wrote nothing) - slices are not touched: the
 * own edit is already in the cache (`applyPatchLocally`), and re-requesting all mounted slices (up to 91) on each
 * autosave is the most expensive consequence of PATCH. `null`/`undefined` (unknown, old server) - as before.
 * Unaccounted older jobs of the same document (the follower moved from them to this one) also force a re-read.
 *
 * ⛔ L3: the formulas job is one per DOCUMENT and writes into several periods. `writtenPeriods` (non-empty) - the slices of EXACTLY these
 * periods go stale (not only the edit's period); the edit's period, where nothing was written, is not re-read.
 * Missing/empty (old server, old envelope) - unknown: the edit's period is re-read, as before.
 *
 * @param writtenCount `JobStatus.writtenCount` of the completed job.
 * @param writtenPeriods `JobStatus.writtenPeriods` of the completed job (`yyyyMM`).
 * @param calcStatusFresh ✎ perf phase 2: `calc-status` has already been put into the cache by the `…/settle` response, read AFTER the job ended —
 *   no repeat request needed.
 * @param fresh ✎ fx-cell-commit-3-requests: slices, calculation problems and the table state that `…/settle` read AFTER the job ended —
 *   go into the cache instead of a re-request (cell commit ≤ 3 requests); whatever the response does not cover is re-read, as before.
 */
export function settleRecalculation(
  queryClient: QueryClient,
  jobId: string,
  documentId: number,
  periodKey: number,
  writtenCount?: number | null,
  writtenPeriods?: readonly number[] | null,
  calcStatusFresh = false,
  fresh: SettleFresh | null = null,
): boolean {
  const previous = settledJobs.get(jobId);
  if (previous === 'refetched') return false;
  const olderPending = takeRecalculation(jobId, documentId, periodKey);
  const nothingWritten = writtenCount === 0 && !olderPending;
  // Already accounted for as "wrote nothing", and again nothing new - the repeat is ignored.
  if (previous === 'skipped' && nothingWritten) return false;
  // ⚠ Delete before write — so that an updated job becomes the freshest in insertion order.
  settledJobs.delete(jobId);
  settledJobs.set(jobId, nothingWritten ? 'skipped' : 'refetched');
  while (settledJobs.size > SettledJobsLimit) {
    const oldest = settledJobs.keys().next();
    if (oldest.done === true) break;
    settledJobs.delete(oldest.value);
  }
  if (!nothingWritten) {
    const known = writtenPeriods !== undefined && writtenPeriods !== null && writtenPeriods.length > 0;
    // Unaccounted older jobs (olderPending) know about the edit's period only that it might have changed.
    const periods = known ? pagePeriodsOf(queryClient, documentId, periodKey, olderPending ? [...writtenPeriods, periodKey] : writtenPeriods) : [periodKey];
    const runAhead = methodologyRunAhead(queryClient, documentId, periodKey, jobId);
    const registeredAt = jobRegisteredAt.get(jobId) ?? null;
    // ✎ integ-fx-grid-requests AC-2: a methodology run that started AFTER this job was queued has already finished and re-read the slices
    // of the same period (`useDocumentIssues`) — the same requests are not needed a second time (neither slices nor lists).
    const alreadyRead = !runAhead && periods.every((period) => period === periodKey) && runEndAlreadyRead(documentId, periodKey, registeredAt);
    if (!alreadyRead) {
      // ✎ fx-cell-commit-3-requests: slices read by `settle` after the job ended — into the cache without a separate `GET …/compact`.
      // No run ahead: nothing is read again after this, these slices are the final ones.
      if (!runAhead) for (const slice of fresh?.slices ?? []) noteSliceRead(slice, Date.now());
      const fromSettle = fresh?.slices != null && applyFreshSlices(queryClient, documentId, periods, fresh.slices, fresh.sliceUpdates);
      if (!fromSettle) void invalidateSlicesForPeriods(queryClient, documentId, periods);
      noteSettleRead(documentId, periodKey, runAhead);
      // ✎ DOCUX L1 (BUG-6): the recalculation wrote new values — the document's calculation-problem lists are stale too.
      // ✎ integ-fx-grid-freshness AC-1: … if the methodology run that will overwrite them is not visible in `calc-status`: its end itself
      // re-reads the lists and slices (`useDocumentIssues`) — here they are still intermediate (one request fewer per edit, not more).
      if (!runAhead) whenRefreshIssues(queryClient, documentId, (module) => module.refreshCalcIssues(queryClient, documentId, fresh ?? {}));
    }
  }
  // ✎ integ-issues-stale-header-2 (tester b57c, new document): the formulas job of an EDIT queues a methodology auto-recalculation
  // inside itself (`EditAutoRecalculation`, 3 s merge window) — its end is the moment it is already in the queue. The chip polls
  // `calc-status` only while it sees a job, and in a document that has not been calculated yet there is no post-save wait window
  // (`calcStatusPollMs`): the only request after PATCH went BEFORE queueing, the run passed unnoticed, and the problem appeared only
  // after the next edit. One request per edit job — and then the chip drives the job itself (even if it wrote nothing: an edit
  // does not change the formulas `KIND`, but a methodology rule does).
  if (!calcStatusFresh) askCalcStatusAgain(queryClient, documentId, periodKey);
  // F199: the state of another month may name this job too, and its chip does not ask while somebody follows the job (`followedAutoRuns`).
  for (const query of queryClient.getQueryCache().findAll({ queryKey: ['document', documentId] })) {
    const [, , month, part] = query.queryKey;
    if (part !== 'calc-status' || typeof month !== 'number' || month === periodKey) continue;
    const jobs = (query.state.data as { activeJobs?: unknown } | undefined)?.activeJobs;
    if (Array.isArray(jobs) && jobs.some((job: { readonly jobId?: string } | null) => job?.jobId === jobId)) askCalcStatusAgain(queryClient, documentId, month);
  }
  jobRegisteredAt.delete(jobId);
  return true;
}

/**
 * ✎ integ-fx-grid-freshness AC-1: whether the page follows a document calculation run that is still ahead (`calc-status` in the cache
 * has jobs besides the one that has just `ended`, and someone is observing the request — the chip polls it while jobs exist, and `useDocumentIssues` catches the end).
 */
export function methodologyRunAhead(queryClient: QueryClient, documentId: number, periodKey: number, ended: string | null = null): boolean {
  const query = queryClient.getQueryCache().find({ queryKey: ['document', documentId, periodKey, 'calc-status'], exact: true });
  const jobs = (query?.state.data as { activeJobs?: unknown } | undefined)?.activeJobs;

  return (
    query !== undefined &&
    query.isActive() &&
    Array.isArray(jobs) &&
    namedJobs(jobs as readonly { readonly jobId?: string }[]).some((job) => ended === null || job.jobId !== ended)
  );
}

/** How many times the background follower asks about a job (2 s * 60 = 2 min). */
const FollowMaxPolls = 60;

/**
 * Overall ceiling of the follower's life from the first job (AN-108 / P2-03): `attempt` resets on every new job,
 * so with continuous input the attempt ceiling alone never fired.
 */
const FollowMaxMs = 10 * 60_000;

/**
 * PERF-08: while the last response is `Queued`, the follower does not give up after 10 min: a long queue (an hour) must not
 * silently lose the update. The cost — one request per document×period about every 15 s (with spread), not every 2 s.
 */
const FollowMaxQueuedMs = 60 * 60_000;

/** Active followers: key `document:period` -> the latest job it follows (`settle` — the server waits). */
const activeFollowers = new Map<string, { jobId: string; settle: boolean; savedAt: number | null }>();

/** ✎ perf phase 2: how long the server holds `…/settle`, waiting for the job to end (ms; server ceiling — 20 000). */
export const SettleWaitMs = 15_000;

/**
 * ✎ perf phase 2 (cell ≤ 3 requests): the state of the edit's job, awaited on the server (`GET …/jobs/{id}/settle`), — instead of polling
 * `GET /jobs/{id}` every 2 s and a separate `calc-status` after the end: the one read by the server AFTER the job is put into the cache immediately.
 */
async function settleJob(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  jobId: string,
  savedAt: number | null,
): Promise<{ job: JobStatus; fresh: SettleFresh; statusTaken: boolean; next: string | null }> {
  const askedAt = Date.now();
  // ✎ fx-cell-commit-3-requests: and what the page would re-read at the end of the job (visible slices, problem list, table state).
  const asked = settleQueryOf(queryClient, documentId, periodKey);
  const settled = await apiFetch<JobSettleResponse>(
    `/api/v1/documents/${String(documentId)}/jobs/${encodeURIComponent(jobId)}/settle?periodKey=${String(periodKey)}&waitMs=${String(SettleWaitMs)}${asked.query}`,
  );
  // The edit's job has already been seen (the server waited for it): the "waiting for the job after save" window is closed — without 3-second calc-status calls.
  const ended = settled.job.state !== 'Queued' && settled.job.state !== 'Running';
  if (ended) markRecalcSeenAfterSave(documentId, savedAt);
  // ✎ fx-ux-b48-meds AC-1: the methodology auto-recalculation queued by this edit's job is followed by the follower with the same `…/settle` (a long request, not
  // `calc-status` every second: ≈ 3-4 background requests per edit). Registered BEFORE writing the state to the cache — the chip's interval already sees the job as followed.
  // F199: without such a run the formulas of another edit are followed, one job at a time (its own `settle` names the next). Only when the job
  // asked about has ended and no newer save has taken the follower: two live jobs would send it to and fro without a pause. A job that the
  // follower of another month already has is left to it: it re-reads every month the job wrote.
  const own = (settled.calcStatus?.activeJobs ?? []).filter((run) => run.own && run.jobId !== jobId && !isFollowedJob(run.jobId));
  const next = ended && isFollowedJob(jobId)
    ? ((own.find((run) => run.kind === 'auto') ?? own.find((run) => run.kind === FormulasKind))?.jobId ?? null)
    : null;
  if (next !== null) followedAutoRuns.add(next);
  const put = ended
    ? setCalcStatusOfEndedJob(queryClient, documentId, periodKey, settled.calcStatus)
    : setCalcStatusIfNotNewer(queryClient, documentId, periodKey, settled.calcStatus, askedAt) ? 'put' : 'none';
  const fresh = freshOfSettle(settled, asked, periodKey);
  // The server reads the slices after `calcStatus`: they are newer than what the page has just learned from it. If the page knows a newer
  // state, only the start of the request is sure.
  const readAt = put === 'put' ? Date.now() : askedAt;
  for (const slice of fresh.slices ?? []) noteSliceRead(slice, readAt);
  return { job: settled.job, fresh, statusTaken: put !== 'none', next };
}

/**
 * Whether the background follower follows the job (AN-108 / P2-03). Then the grid only READS the `['job', id]` cache, which
 * the follower fills, and does not poll the same state with a second independent timer.
 */
export function isFollowedJob(jobId: string): boolean {
  for (const follower of activeFollowers.values()) {
    if (follower.jobId === jobId) return true;
  }
  return false;
}

/** Whether the tab is hidden. */
function isHidden(): boolean {
  return typeof document !== 'undefined' && document.visibilityState === 'hidden';
}

/** Waits until the tab becomes visible again (AN-108 / P2-03): a hidden tab does not poll the server. */
function untilVisible(): Promise<void> {
  return new Promise((resolve) => {
    const onChange = (): void => {
      if (document.visibilityState === 'hidden') return;
      document.removeEventListener('visibilitychange', onChange);
      resolve();
    };
    document.addEventListener('visibilitychange', onChange);
  });
}

/**
 * Background following of a recalculation queued by an edit (N-1).
 *
 * ⛔ The grid that queued the job may unmount (switching to another tab - "Contract"), and then its
 * own following disappears with it, while the slices' `staleTime` of 5 min leaves in the cache of other sheets the values
 * BEFORE the recalculation (U3=200 instead of 180). The follower lives outside the component and on job completion
 * resets the slices of the whole document for the period.
 *
 * ⚠ One follower per document and period: quick successive edits do not breed polling loops, but only
 * switch the existing one to the NEW job (older recalculations are absorbed by the last). Invalidation is one,
 * after the last job completes.
 */
export function followRecalculation(
  queryClient: QueryClient,
  jobId: string,
  documentId: number,
  periodKey: number,
  options: { settle?: boolean } = {},
): void {
  const key = `${documentId}:${periodKey}`;
  registerRecalculation(jobId, documentId, periodKey);
  const existing = activeFollowers.get(key);
  // ✎ review #1078 (4): the save that queued this job (`noteSavedCells` goes BEFORE this call) — it is the one `settle` marks.
  const savedAt = lastSavedAtOf(documentId);
  if (existing) {
    existing.jobId = jobId;
    existing.savedAt = savedAt;
    if (options.settle === true) existing.settle = true;
    return;
  }
  const follower = { jobId, settle: options.settle === true, savedAt };
  activeFollowers.set(key, follower);
  const endFollowed = noteJobFollowed(documentId);
  void (async () => {
    let polledJob = follower.jobId;
    /** F199: `calc-status` names the job of the edit too; while `settle` waits for it, the chip need not ask (`followedAutoRuns`). */
    let ownEntry: string | null = null;
    let settled = false;
    /** ✎ fx-cell-commit-3-requests: what the last `settle` brought (for job `jobId`). */
    const lastFresh: { current: { jobId: string; fresh: SettleFresh; statusTaken: boolean; next: string | null } | null } = { current: null };
    try {
      const startedAt = Date.now();
      let attempt = 0;
      /** How many responses in a row were `Queued` (for delaying the next request). */
      let queuedStreak = 0;
      let lastQueued = false;
      while (attempt < FollowMaxPolls && Date.now() - startedAt < (lastQueued ? FollowMaxQueuedMs : FollowMaxMs)) {
        // ⚠ Only when hidden: otherwise the first request goes synchronously with the follower's start, as before.
        if (isHidden()) await untilVisible();
        if (follower.jobId !== polledJob) {
          if (ownEntry === polledJob) followedAutoRuns.delete(polledJob);
          polledJob = follower.jobId;
          attempt = 0;
          queuedStreak = 0;
        }
        // ⚠ The queue does not eat the attempt budget: it measures only "Running" polls (≈ 2 min), and waiting in the queue
        // is limited by time (`FollowMaxQueuedMs`).
        if (!lastQueued) attempt += 1;
        const current = polledJob;
        const settle = follower.settle;
        if (settle && !followedAutoRuns.has(current)) {
          followedAutoRuns.add(current);
          ownEntry = current;
        }
        const followedSave = follower.savedAt;
        const askedAt = Date.now();
        const job = await queryClient.fetchQuery({
          queryKey: ['job', current],
          queryFn: settle
            ? async () => {
                const answer = await settleJob(queryClient, documentId, periodKey, current, followedSave);
                lastFresh.current = { jobId: current, fresh: answer.fresh, statusTaken: answer.statusTaken, next: answer.next };
                return answer.job;
              }
            : () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(current)}`),
          staleTime: 0,
          retry: false,
        });
        // While we were polling, a newer job appeared: we wait for it and do not reset the slices prematurely.
        const answered = lastFresh.current?.jobId === current ? lastFresh.current : null;
        const next = answered?.next ?? null;
        if (follower.jobId !== current) {
          if (next !== null && !isFollowedJob(next)) followedAutoRuns.delete(next);
          continue;
        }
        if (pollInterval(job.state) === false) {
          settled = true;
          settleRecalculation(
            queryClient, current, documentId, periodKey, job.writtenCount, job.writtenPeriods, answered?.statusTaken ?? false, answered?.fresh ?? null,
          );
          // F199: only now the next job - what this one wrote, in its month and in others, is known to nobody else.
          if (next === null || isFollowedJob(next)) return;
          settled = false;
          lastQueued = false;
          followRecalculation(queryClient, next, documentId, periodKey, { settle: true });
          if (ownEntry === current) followedAutoRuns.delete(current);
          ownEntry = next;
          continue;
        }
        lastQueued = job.state === 'Queued';
        queuedStreak = lastQueued ? queuedStreak + 1 : 0;
        // ✎ perf phase 2: the server has already waited (`…/settle`) for the job that is RUNNING — ask again immediately; if it answered faster than
        // a second (did not wait) — as before. ⛔ Review #1078 (1): a job in the QUEUE — always a delay of 2→4→8→15 s, otherwise the
        // page would hold a request to the server without a break for up to 60 min of queue.
        if (settle && !lastQueued && Date.now() - askedAt >= 1_000) continue;
        // PERF-08: in the queue — 2→4→8→15 s, "Running" — ~2 s; ±20% spread so that clients do not go in lockstep.
        const delay = lastQueued ? stepOf(QueuedPollSteps, queuedStreak) : RecalculationPollMs;
        await new Promise((resolve) => setTimeout(resolve, randomJittered(delay)));
      }
    } catch {
      // Polling error: the follower ends, the grid (if mounted) takes over following — see `finally`.
    } finally {
      if (activeFollowers.get(key) === follower) activeFollowers.delete(key);
      endFollowed();
      followedAutoRuns.delete(polledJob);
      // ⚠ AN-108 / P2-03: while the follower lived, the mounted grid did not hold its own timer (`isFollowedJob`). It left
      // without waiting for the end — one re-request will make the grid's observer recompute the interval and follow by itself.
      if (!settled) {
        void queryClient.invalidateQueries({ queryKey: ['job', polledJob], exact: true });
        // ⛔ PERF-08: the grid may be absent (another sheet is open) — then nobody will wait for the job, and the slices
        // would stay "fresh" for another 5 min with numbers from BEFORE the recalculation. We mark them stale WITHOUT a re-request:
        // they are re-read on next show; a mounted grid will pick up the job itself (line above).
        void markDocumentPeriodStale(queryClient, documentId, periodKey);
      }
    }
  })();
}

/**
 * Visible save state (`B-35`, `#38`).
 *
 * ⛔ The operator must see whether their edit reached the server, not guess
 * from the absence of an error. Silent autosave is a danger, not a convenience:
 * that is exactly how the risk is formulated in the `B-35` analysis.
 */
export type SaveStatus = 'idle' | 'saving' | 'saved' | 'error';

/**
 * Batch cell save hook.
 *
 * ⚠ The ~500 ms debounce and saving before the tab closes are `autosave.ts`
 * (`scheduleAutosave`, `useDocumentPending`), not this hook: both mechanisms
 * work over the `pending` map of the WHOLE document (`pendingStore.ts`,
 * `D14-12`), not over one grid's map, so they live a level higher. The hook
 * is instead responsible for the VISIBLE summary: whether it is saving now, whether
 * it was saved, whether it failed.
 */
export function useCellPatch(documentId: number): {
  patch: (request: PatchCellsRequest) => Promise<PatchCellsResponse>;
  /** Row versions after the last successful save. */
  rowVersions: Record<string, string>;
  isPending: boolean;

  /**
   * Discrepancies of the last `ECR-CELL-0409` failure (`BE-06`).
   *
   * ⛔ It used to be `unknown[]` — and that is why the interface showed only a COUNTER
   * ("cells changed: 3"). A type that promises nothing gives nothing to show:
   * to draw "their value 12.40 · A. Serikbayev · 14:02" you need to know
   * that these fields exist.
   */
  conflicts: CellConflictDto[];

  /**
   * How many conflicting cells the server did NOT fit into the list (ceiling — 100).
   *
   * ⚠ `0` — everything fit. Staying silent about the rest is not acceptable: a person who sees a hundred
   * rows out of three hundred assumes they see all.
   */
  moreConflicts: number;
  /** A visible indicator for the operator — not only the unsaved counter. */
  status: SaveStatus;

  /**
   * The recalculation job queued by the LAST successful patch; `null` — there is nothing
   * to follow (`BE-05`).
   *
   * ⚠ The last, not the first: every subsequent patch of the same slice queues
   * ITS OWN recalculation, and showing the state of an already superseded job would mean
   * reporting "recalculated" about numbers that have changed once more since.
   */
  recalculationJobId: string | null;
} {
  const queryClient = useQueryClient();
  const [isPending, setPending] = useState(false);
  const [conflicts, setConflicts] = useState<CellConflictDto[]>([]);
  const [moreConflicts, setMoreConflicts] = useState(0);
  const [status, setStatus] = useState<SaveStatus>('idle');
  const [recalculationJobId, setRecalculationJobId] = useState<string | null>(null);
  const savedTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const versions = useRef<Record<string, string>>({});

  const patch = useCallback(
    async (request: PatchCellsRequest): Promise<PatchCellsResponse> => {
      setPending(true);
      setConflicts([]);
      setMoreConflicts(0);
      setStatus('saving');
      if (savedTimer.current !== null) clearTimeout(savedTimer.current);

      let response: PatchCellsResponse;
      try {
        response = await patchCells(documentId, request);
      } catch (error) {
        // ⛔ A conflict is not "resolved" by a silent overwrite: the list of
        // discrepancies goes into the comparison dialog, and the decision is made by the person.
        if (error instanceof EcrApiError && error.isConflict) {
          setConflicts(error.conflicts as CellConflictDto[]);
          setMoreConflicts(moreConflictsOf(error));
        }

        setStatus('error');
        void documentId;
        throw error;
      } finally {
        setPending(false);
      }

      // ⛔ F58: from here on the value IS saved - nothing below may turn it into a refusal (`afterSaved.ts`).
      // ⚠ Versions are updated FROM THE RESPONSE. Without this the next patch would go with
      // a stale `baseVersion` and get 409 on its own changes — a conflict with
      // itself that cannot be explained to the user.
      versions.current = { ...versions.current, ...response.rowVersions };

      afterSaved(queryClient, request, [
        () => applyPatchLocally(queryClient, request, response),
        () => refreshStaleness(queryClient, documentId, request.periodKey, request.rows.map((row) => row.rowKey), request, Boolean(response.recalculationJobId)),
        () => refreshRequiredInputsAfterSave(queryClient, documentId, request.tableInstanceId, request.rows.map((row) => row.rowKey), request.rows.flatMap((row) => row.cells.map((cell) => cell.columnCode))),
        () => refreshDividedNumbers(queryClient, documentId, request),

        () => {
          // ⚠ `BE-05`: `null` in the response means "no recalculation was queued"
          // (the `DAT-05` deferral branch) — and then following is CLEARED, not
          // left on the previous job: its result no longer describes what
          // is in the slice now. `?? null` deliberately: the field is optional in the contract,
          // so `undefined` from an older server must read the same way.
          setRecalculationJobId(response.recalculationJobId ?? null);
          if (response.recalculationJobId) {
            followRecalculation(queryClient, response.recalculationJobId, documentId, request.periodKey, { settle: true });
          }
        },
      ]);

      // ⚠ "Saved" is shown TEMPORARILY, not forever: an indicator that
      // never goes out is something the operator stops reading by the first day, and it
      // stops answering the question "was my just-entered row saved".
      // Two seconds is enough to see it and little enough not to annoy.
      setStatus('saved');
      savedTimer.current = setTimeout(() => setStatus('idle'), 2000);

      return response;
    },
    [documentId, queryClient],
  );

  // ⚠ The timer lives in a `ref`, not only inside `patch`: the component may
  // unmount between "saved" and the two seconds expiring (switching to another
  // table), and a `setStatus` call on an unmounted hook is a React
  // warning that does nothing useful and only makes noise in the console.
  useEffect(() => () => {
    if (savedTimer.current !== null) clearTimeout(savedTimer.current);
  }, []);

  return {
    patch,
    rowVersions: versions.current,
    isPending,
    conflicts,
    moreConflicts,
    status,
    recalculationJobId,
  };
}

/**
 * How many conflicting cells the server did not fit into the list (`BE-06`).
 *
 * ⛔ The number arrives as a STRING — this is the convention of `ProblemDetails` extensions on
 * the server (only `string`-typed fields are substituted into the catalog template). Hence
 * `Number(...)`, not a type cast: `'37' as number` would compile and give
 * a string where arithmetic follows.
 *
 * ⚠ Everything that does not parse into a finite number (no field, older server,
 * foreign format) is `0`, i.e. "nothing is known about the rest". Showing `NaN`
 * in the sentence "and N more cells" would be worse than silence.
 */
export function moreConflictsOf(error: EcrApiError): number {
  const raw = error.problem.extensions2?.[MoreConflictsExtension];
  const parsed = Number(raw);

  return Number.isFinite(parsed) && parsed > 0 ? parsed : 0;
}

/**
 * How often to ask for the state of the recalculation queued by a cell edit.
 *
 * ⛔ Not `PollMs` from `jobFollow.ts` (1.5 s), and this is a deliberate divergence, not
 * an oversight. Those jobs the operator starts BY HAND and watches the button while they
 * run; this one is queued by itself on every autosave — i.e. in the hottest
 * work loop, where an open tab polls the background constantly. The directive names
 * the ceiling directly: interval ≥ 2 s.
 *
 * ⚠ What counts as a terminal state is decided by `pollInterval` from the same
 * `jobFollow.ts`, not by a separate copy of the state list: the divergence of two
 * copies of this rule is exactly what cost `Q-234`.
 */
export const RecalculationPollMs = 2000;

/** Visible recalculation summary for the grid status line. */
interface RecalculationStatus {
  /** Job state; `undefined` — no response yet. */
  state: string | undefined;

  /** What to show the operator; `null` — there is nothing to follow. */
  outcome: JobOutcome | null;

  /**
   * When the recalculation finished, `HH:MM`; `null` — still running or nothing
   * to follow.
   */
  finishedAt: string | null;

  /**
   * How many cells the finished recalculation wrote (`JobStatus.writtenCount`, AN-108 / P2-02);
   * `null` — still running or unknown.
   */
  writtenCount: number | null;

  /** Periods (`yyyyMM`) where the recalculation wrote cells (`JobStatus.writtenPeriods`, L3); `null` - unknown. */
  writtenPeriods: number[] | null;
}

/**
 * Follows the recalculation job queued by a cell edit (`BE-05`).
 *
 * ⛔ The main thing NOT here: no `invalidateQueries` of a slice. This is a direct
 * directive requirement, and it protects work already done — `CL-01…03` removed
 * the re-request of the system's heaviest `GET` from every successful save. Bringing
 * it back "only for the duration of a recalculation" would mean bringing it back for every
 * autosave, because the recalculation is queued by it.
 *
 * ⚠ Polling stops at a terminal state (`pollInterval` → `false`):
 * endless polling of a finished job is a request every two seconds from
 * EVERY open document tab, forever.
 *
 * ⚠ `retry: false` and `outcomeOf(..., isError)`: a read failure is NOT "still
 * running". Without this distinction the status line would show
 * "recalculating" forever on a job whose state was simply not returned (`Q-156`,
 * the same defect `outcomeOf` saves the export button from).
 */
export function useRecalculationStatus(jobId: string | null): RecalculationStatus {
  /*
   * ⛔ An empty string is treated as `null`, and this is not overcaution. The server
   * says "no recalculation was queued" exactly with `null` (`BE-05`), but a zero-length
   * string that might one day arrive instead would build the address
   * `/api/v1/jobs/` — i.e. the LIST of jobs instead of the state of one, under the
   * `System.ViewHealth` right, which the editor does not have. Instead of silently
   * following nothing the operator would see a 403 on every save.
   */
  const active = jobId !== null && jobId.length > 0 ? jobId : null;

  const job = useQuery({
    // ⚠ The key is the same in form as in the other screens that follow jobs
    // (`ExportButton`, `SnapshotsPage`): one `jobId` — one cache entry,
    // even if it is viewed from two places at once.
    queryKey: ['job', active],

    // ⚠ `encodeURIComponent` is mandatory: `jobId` looks like
    // `IFormulaRecalculationJob#42`, and `#` in a URL STARTS A FRAGMENT —
    // unencoded it truncates the path to `/api/v1/jobs/IFormulaRecalculationJob`,
    // and the server honestly answers 404. This is exactly what step 17 of `smoke.ps1` failed on.
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(active ?? '')}`),
    enabled: active !== null,
    // ⛔ AN-108 / P2-03: for a job led by the background follower (`followRecalculation`), the grid does NOT hold
    // a second timer on the same key — it only reads the cache that the follower fills. The interval is recomputed on
    // every query update, so when the follower leaves without a terminal state, the grid picks up polling by itself.
    // PERF-08: ≥ 2 s on "Running"; while the job is queued — 2→4→8→15 s, all with ±20% spread.
    refetchInterval: (query) =>
      active !== null && isFollowedJob(active) ? false : jobRefetchInterval(query, RecalculationPollMs),
    retry: false,
  });

  const outcome = active === null ? null : outcomeOf(job.data?.state, job.isError);

  /*
   * ⚠ The completion time is the CLIENT's, and this is said out loud: `JobStatus` carries
   * `state`/`percent`/`message`/`error` and carries no timestamp
   * (`IBackgroundJobScheduler.cs`). So "14:02" means "when this screen
   * saw it", not "when the worker closed the run". The difference is one polling
   * interval, and for the line "recalculated at…" it costs nothing; inventing
   * anything more precise from the available data is not possible.
   */
  /*
   * ⚠ The state holds a MOMENT, not a ready string. The label is composed at
   * render time because `formatTime` takes the language from the catalog: a stored string would survive
   * a language switch and stay in the previous language's record.
   */
  const [finishedAt, setFinishedAt] = useState<Date | null>(null);
  const markedFor = useRef<string | null>(null);

  useEffect(() => {
    if (active === null) {
      setFinishedAt(null);
      markedFor.current = null;

      return;
    }

    if (outcome === null || outcome === 'running') return;
    if (markedFor.current === active) return;

    markedFor.current = active;
    setFinishedAt(new Date());
  }, [active, outcome]);

  // ⚠ A new job clears the previous one's time IMMEDIATELY, before its first response:
  // otherwise "recalculated at 14:02" would hang next to an edit made at 14:05.
  const shown = markedFor.current === active ? finishedAt : null;

  return {
    state: job.data?.state,
    outcome,
    finishedAt: shown === null ? null : formatTime(shown),
    writtenCount: job.data?.writtenCount ?? null,
    writtenPeriods: job.data?.writtenPeriods ?? null,
  };
}

/**
 * The moment of someone else's edit, in interface time (`BE-06`).
 *
 * ⛔ `null` in is `null` out, not the current time and not an empty
 * string. The server says `null` exactly when the author and moment could not be established,
 * and substituting "now" here would bring back the very defect
 * `BE-06` removes — only on the client.
 *
 * ✎ 2026-09-19. Here and in the recalculation status line there was its own `clockLabel`
 * that composed `HH:MM` by hand, and its comment explained it like this: "`D15-09`
 * forbids `toLocale*()` without an explicit locale, and there is nowhere to take an explicit locale from here:
 * `kz` is not a BCP-47 tag, and `Intl` throws `RangeError` on it".
 *
 * ⛔ The first half is true, the second is not. A place where the locale is taken exists and
 * is called `shared/format`: `formatLocale()` reduces the product language to a
 * valid tag (`kz` → `kk`), and `formatTime()` goes through it. That it does NOT
 * throw on `kz` is proven by `shared/format/__tests__/locale.test.ts`
 * (`does not throw on a language that is not in BCP-47`).
 *
 * ⚠ The price of that untruth was visible: `formatTime` under `en` gives `2:05 PM`
 * (`datetime.test.ts`), while `clockLabel` always gave `14:05`. So on one
 * screen of the English interface the moment of someone else's edit and the moment of recalculation
 * were written in 24-hour notation, while every other timestamp was 12-hour.
 * Exactly what this very comment warned against: "two different
 * time notations on one screen would read as two different concepts".
 */
export function conflictTimeLabel(iso: string | null): string | null {
  if (iso === null) return null;

  const at = new Date(iso);

  return Number.isNaN(at.getTime()) ? null : formatTime(at);
}
