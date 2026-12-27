import { useMemo } from 'react';
import { queryOptions, useQuery, type QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { jittered } from '@/shared/polling/pollBackoff';
import { keepLast, lastSavedAtOf } from '../issues/savedEdits';
import { namedJobs, type DocumentCalcStatus } from './calcStatusModel';

/** The pace after the first fast part (`FastAwaitAfterSaveMs`): waiting for the job of an edit, and any job that waits or runs - every 3 s. */
export const CalcStatusPollMs = 3_000;

/**
 * ✎ fx-calc-issues-ui-1213 AC-3 (tester b67: the problem appeared after 7.5 s, target ≤ 5 s; human decision 13.12): every 1 s
 * just after an edit (`FastAwaitAfterSaveMs`), and while somebody waits for what they have asked for: the recalculation started here, the
 * newest values of the source.
 *
 * ✎ F80: before, every second as long as any job ran: about 31 requests per edit, and 1000 a second when 1000 people edit. The end of a run
 * longer than the fast part is now seen up to one `CalcStatusPollMs` later. The same for a run that begins long after the edit (it stood
 * in the queue, or somebody else has started it): nobody here waits for its first seconds.
 */
export const CalcStatusActivePollMs = 1_000;

/** For how long after an edit the state is asked every second (the job becomes visible after the server merge window; the run of a small document also ends in it). */
export const FastAwaitAfterSaveMs = 10_000;

/**
 * While results are stale — every 15 s: the quiet auto-recalculation after an edit (Q2) queues a job with a merge window
 * (`CalculationTrigger.EditDebounce`, 3 s since integ-issues-stale-header-2; before that 20 s), and the chip must show "Queued / Recalculating"
 * without human action.
 */
export const CalcStatusStalePollMs = 15_000;

/**
 * G17: up to date and nothing runs - once in two minutes (±20 %): somebody else may change a number. One question per open document page in that
 * time (1000 open pages: about 8 a second); a hidden page asks nothing (`refetchIntervalInBackground` is off) and asks when it is shown again.
 */
export const CalcStatusIdlePollMs = 120_000;

/**
 * The key is UNDER the card prefix `['document', id, period]`: recalculation on completion already resets this prefix
 * (`SheetActions`), so the chip updates without separate wiring.
 */
export const calcStatusKey = (documentId: number, periodKey: number) =>
  ['document', documentId, periodKey, 'calc-status'] as const;

/**
 * F80: which question the answer in the cache belongs to. An answer says what was true when the server read it, and answers do not come in the
 * order of the questions: `readAt` - the server read it not before this moment; `notBefore` - the formulas of an edit ended then, so an older
 * answer does not know yet which jobs they left behind.
 */
interface AnswerMoments {
  readonly readAt: number;
  readonly notBefore: number;
}

/** Documents and months of one tab are few; the oldest are forgotten. */
const MomentsLimit = 256;
const momentsByClient = new WeakMap<QueryClient, Map<string, AnswerMoments>>();

function momentsOf(client: QueryClient, documentId: number, periodKey: number): AnswerMoments {
  return momentsByClient.get(client)?.get(`${String(documentId)}:${String(periodKey)}`) ?? { readAt: 0, notBefore: 0 };
}

function noteMoments(client: QueryClient, documentId: number, periodKey: number, change: Partial<AnswerMoments>): void {
  const known = momentsByClient.get(client) ?? new Map<string, AnswerMoments>();
  momentsByClient.set(client, known);
  const key = `${String(documentId)}:${String(periodKey)}`;
  const next = { ...momentsOf(client, documentId, periodKey), ...change };
  known.delete(key);
  known.set(key, next);
  for (const oldest of known.keys()) {
    if (known.size <= MomentsLimit) break;
    known.delete(oldest);
  }
}

/** Whether the server read `a` before `b`, by its own clock; without the moments (an older server) nothing is known. */
function readEarlier(a: DocumentCalcStatus, b: DocumentCalcStatus | undefined): boolean {
  return a.readAt != null && b?.readAt != null && Date.parse(a.readAt) < Date.parse(b.readAt);
}

/**
 * The clock of the server was set back (a restored or replaced database): no answer waits so long on the server, and the oldest thing in one is
 * known for 4 s (`GetDocumentCalcStatusHandler.CacheLifetime`). Without this the state on the page would stay until the clock has caught up.
 */
const ClockSetBackMs = 10_000;

function clockSetBack(answer: DocumentCalcStatus, shown: DocumentCalcStatus | undefined): boolean {
  return answer.readAt != null && shown?.readAt != null && Date.parse(shown.readAt) - Date.parse(answer.readAt) > ClockSetBackMs;
}

/** Whether the page keeps what it shows: that was read later. An answer to a question asked after the shown one came can't be much older. */
function keepsShown(client: QueryClient, documentId: number, periodKey: number, answer: DocumentCalcStatus, askedAt: number): boolean {
  const state = client.getQueryState<DocumentCalcStatus>(calcStatusKey(documentId, periodKey));
  if (!readEarlier(answer, state?.data)) return false;

  return askedAt < (state?.dataUpdatedAt ?? 0) || !clockSetBack(answer, state?.data);
}

/** The formulas of an edit have ended, and no answer read after that is at hand: ask the server. */
export function askCalcStatusAgain(client: QueryClient, documentId: number, periodKey: number): void {
  noteMoments(client, documentId, periodKey, { notBefore: Date.now() });
  void client.invalidateQueries({ queryKey: calcStatusKey(documentId, periodKey), exact: true });
}

/** Whether the answer in the cache was read after the formulas of the last edit had ended. */
export function knowsJobsOfLastEdit(client: QueryClient, documentId: number, periodKey: number): boolean {
  const { readAt, notBefore } = momentsOf(client, documentId, periodKey);
  return readAt >= notBefore;
}

/** The one question about the calculation state, for everybody who shows it. */
export function calcStatusQuery(documentId: number, periodKey: number) {
  return queryOptions({
    queryKey: calcStatusKey(documentId, periodKey),
    queryFn: async ({ client }): Promise<DocumentCalcStatus> => {
      const askedAt = Date.now();
      const answer = await getCalcStatus(documentId, periodKey);
      // The state that came with the end of an edit's job (`settle`) is newer than this question.
      const newer = momentsOf(client, documentId, periodKey).readAt > askedAt ? client.getQueryData<DocumentCalcStatus>(calcStatusKey(documentId, periodKey)) : undefined;
      if (newer !== undefined) return newer;
      const shown = client.getQueryData<DocumentCalcStatus>(calcStatusKey(documentId, periodKey));
      if (shown !== undefined && keepsShown(client, documentId, periodKey, answer, askedAt)) return shown;
      noteMoments(client, documentId, periodKey, { readAt: askedAt });

      return answer;
    },
  });
}

/** `GET /documents/{id}/calc-status` — without browser cache (`no-store`, like the server). */
function getCalcStatus(documentId: number, periodKey: number): Promise<DocumentCalcStatus> {
  const query = new URLSearchParams({ periodKey: String(periodKey) });

  return apiFetch<DocumentCalcStatus>(`/api/v1/documents/${String(documentId)}/calc-status?${query.toString()}`, { cache: 'no-store' });
}

/**
 * ✎ integ-issues-stale-header AC-1 (tester b48 issues-fresh): for how long after saving cells the chip polls `calc-status` even
 * if the answer is "up to date, no jobs". The server queues the auto-recalculation job AFTER the formula pass of the edit, and the "staleness"
 * part comes from a 4 s cache (`GetDocumentCalcStatusHandler.CacheLifetime`) — the first request after saving still sees
 * "up to date". Before, polling stopped there, the edit job passed unnoticed, and the header, Issues and "Recalculating…"
 * stayed old until F5.
 */
export const AwaitRecalcAfterSaveMs = 20_000;

/**
 * ✎ fx-ux-b48-meds AC-1: auto-recalculation jobs followed by `settle` (see `followAutoRun` in `useCellPatch`) — for them the chip does not
 * poll `calc-status`. The entry lives while following; on a following failure it is removed and the chip returns to polling.
 */
export const followedAutoRuns = new Set<string>();

/**
 * ✎ integ-fx-grid-requests AC-1: the edit-job wait window (`AwaitRecalcAfterSaveMs`) closes as soon as a job is seen
 * AFTER this save (further — by jobs and staleness), and in a document never yet calculated
 * (`calculatedAt === null`: no methodologies or no run yet) it does not open at all — before, each edit
 * cost ~7 extra `GET calc-status` in 20 s.
 *
 * @param jobSeenFor The moment of the save after which a job was already seen (`null` — none).
 * @returns The `calc-status` polling interval; `false` — do not poll (no answer yet, or the jobs are followed another way).
 */
export function calcStatusPollMs(
  data: DocumentCalcStatus | undefined,
  localActive: boolean,
  savedAt: number | null,
  now: number,
  jobSeenFor: number | null = null,
): number | false {
  // ✎ fx-ux-b48-meds AC-1: all running jobs are followed by the long request `…/jobs/{id}/settle` (the server waits for the end and returns the state) —
  // polling `calc-status` every second for them would duplicate it (≈ 3-4 extra requests per edit). The end of a job puts the state into the cache.
  if (!localActive && data?.activeJobs.length && data.activeJobs.every((job) => followedAutoRuns.has(job.jobId))) return false;
  if (localActive || refreshRuns(data?.sourceRefresh)) return CalcStatusActivePollMs;
  const sinceSave = savedAt === null ? Number.POSITIVE_INFINITY : now - savedAt;
  const runs = namedJobs(data?.activeJobs).length > 0;
  const awaiting = sinceSave < AwaitRecalcAfterSaveMs && jobSeenFor !== savedAt && data?.calculatedAt !== null;
  if (runs || awaiting) return sinceSave < FastAwaitAfterSaveMs ? CalcStatusActivePollMs : CalcStatusPollMs;
  // Owed without a job (F199): at the slow pace, it may wait for hours.
  if (data?.resultsStale === true || (data?.activeJobs.length ?? 0) > 0) return CalcStatusStalePollMs;
  return data === undefined ? false : CalcStatusIdlePollMs;
}

/** The newest values of the source are on their way (a failure is the end of it, not a run). */
export const refreshRuns = (refresh: DocumentCalcStatus['sourceRefresh']): boolean => refresh != null && refresh.state !== 'Failed';

/** Document → the moment of the save after which `calc-status` already showed a job (`calcStatusPollMs`, `jobSeenFor`). The documents saved last, as there (I20). */
const jobSeenAfterSave = new Map<number, number>();

/**
 * ✎ perf phase 2: the edit job was seen not through `calc-status` but through `…/jobs/{id}/settle` (the server waited for its end) —
 * the `AwaitRecalcAfterSaveMs` window for the last save closes, otherwise the chip would poll "up to date" every 3 s for 20 s more.
 */
/** The moment of the save after which the document's job was already seen (`null` — no). */
export function jobSeenAfterSaveOf(documentId: number): number | null {
  return jobSeenAfterSave.get(documentId) ?? null;
}

export function markRecalcSeenAfterSave(documentId: number, savedAt: number | null): void {
  // ✎ review #1078 (4): only the save whose job was awaited; a newer save waits for ITS job.
  if (savedAt !== null && savedAt === lastSavedAtOf(documentId)) keepLast(jobSeenAfterSave, documentId, savedAt);
}

/**
 * ✎ review #1078 (3): the calculation state from a response whose request began at `askedAt` is put into the cache only if the cache was not
 * updated AFTER this request started (chip polling, another request) — an older snapshot does not overwrite a newer one.
 *
 * @returns Whether it was put.
 */
export function setCalcStatusIfNotNewer(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  data: DocumentCalcStatus,
  askedAt: number,
): boolean {
  const key = calcStatusKey(documentId, periodKey);
  const updatedAt = queryClient.getQueryState(key)?.dataUpdatedAt ?? 0;
  if (updatedAt > askedAt || keepsShown(queryClient, documentId, periodKey, data, askedAt)) return false;
  queryClient.setQueryData(key, data);
  noteMoments(queryClient, documentId, periodKey, { readAt: askedAt });
  return true;
}

/**
 * F80: the calculation state from the answer of `settle` about a job that has ENDED. The server read it after the end, so it knows the jobs
 * the edit has left behind; an answer the chip got while the server was waiting does not. Before, that one stayed («newer» by the time it
 * came), the wait window was closed (`markRecalcSeenAfterSave`), and the header learned of the run 15 s later or not at all.
 *
 * An answer can also stay long on its way: what the server has read later, by its own clock, is not put back.
 *
 * @returns `put`; `newer` - the page has a state read later, which knows those jobs too; `none` - the answer has no state (an older server).
 */
export function setCalcStatusOfEndedJob(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  data: DocumentCalcStatus,
): 'put' | 'newer' | 'none' {
  if (validCalcStatus(data) === undefined) return 'none';
  const key = calcStatusKey(documentId, periodKey);
  const shown = queryClient.getQueryData<DocumentCalcStatus>(key);
  const newer = readEarlier(data, shown);
  if (!newer) queryClient.setQueryData(key, data);
  noteMoments(queryClient, documentId, periodKey, { readAt: Date.now() });
  // When this answer was asked for says nothing (the server waits for the end of the job), so the next question decides.
  if (newer && clockSetBack(data, shown)) void queryClient.invalidateQueries({ queryKey: key, exact: true });
  return newer ? 'newer' : 'put';
}

/** ✎ DOCUX L4: the document's calculation state from the server; polled while there is a job or results are stale. */
export function useDocumentCalcStatus(documentId: number, periodKey: number, localActive: boolean): DocumentCalcStatus | undefined {
  return useCalcStatusAnswer(documentId, periodKey, localActive).data;
}

/** The same with the moment the answer came: what the server says in it was true then at the latest. */
export function useCalcStatusAnswer(
  documentId: number,
  periodKey: number,
  localActive: boolean,
): { readonly data: DocumentCalcStatus | undefined; readonly receivedAt: number } {
  const query = useQuery({
    ...calcStatusQuery(documentId, periodKey),
    retry: false,
    refetchInterval: (state) => {
      // ✎ ux-tester-b48-meds AC-5: the page of a deleted document (404) kept polling calc-status - the document does not exist, nothing to ask.
      if (isGone(state.state.error)) return false;
      const data = validCalcStatus(state.state.data);
      const savedAt = lastSavedAtOf(documentId);
      if (savedAt !== null && namedJobs(data?.activeJobs).length > 0) keepLast(jobSeenAfterSave, documentId, savedAt);

      const pace = calcStatusPollMs(data, localActive, savedAt, Date.now(), jobSeenAfterSaveOf(documentId));
      // Everybody who shows the state gets the same spread (one answer - one number), so their questions still are one request.
      return pace === false ? false : jittered(pace, state.state.dataUpdatedAt);
    },
  });

  return { data: validCalcStatus(query.data), receivedAt: query.dataUpdatedAt };
}

const NoMonths: ReadonlySet<number> = new Set();

/**
 * Approved months whose data was changed after the approval. Reads the answer the calculation chip asks for and never asks itself, so the
 * month strip costs no request.
 */
export function useApprovedChangedLater(documentId: number, periodKey: number): ReadonlySet<number> {
  const { data } = useQuery({ ...calcStatusQuery(documentId, periodKey), enabled: false });

  return useMemo(() => {
    const months = (validCalcStatus(data)?.staleMonths ?? []).filter((month) => !month.recalculable && month.lockedReason === 'approved');
    return months.length === 0 ? NoMonths : new Set(months.map((month) => month.periodKey));
  }, [data]);
}

/** `404 Not Found` from the server: the document (or period) does not exist - polling is pointless. */
export function isGone(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 404;
}

/** A response without the expected shape (older server, proxy, empty body) — "we do not know": the card fallback applies. */
export function validCalcStatus(data: DocumentCalcStatus | null | undefined): DocumentCalcStatus | undefined {
  return data !== null && data !== undefined && Array.isArray(data.activeJobs) && Array.isArray(data.staleMonths) ? data : undefined;
}
