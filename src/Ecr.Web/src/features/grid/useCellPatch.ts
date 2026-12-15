import { refreshRequiredInputsAfterSave } from './requiredInputsServer';
import { useCallback, useEffect, useRef, useState } from 'react';
import { useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { EcrApiError, apiFetch } from '@/api/client';
import type { CellConflictDto, JobSettleResponse, JobStatus, PatchCellsRequest, PatchCellsResponse } from '@/api/types';
import { MoreConflictsExtension } from '@/api/types';
// ⚠ Правило «доки опитувати» береться з наявного модуля, а не пишеться вдруге:
// `jobFollow.ts` уже знає, які стани кінцеві, і саме він виник із двох копій
// цього правила, що розійшлися (`Q-234`). Тут інший лише ІНТЕРВАЛ — див.
// `RecalculationPollMs`.
import { jobRefetchInterval, outcomeOf, pollInterval, type JobOutcome } from '@/features/workflow/jobFollow';
import { formatTime } from '@/shared/format';
import { QueuedPollSteps, randomJittered, stepOf } from '@/shared/polling/pollBackoff';
import { applyFreshSlices, invalidateSlicesForPeriods, markDocumentPeriodStale } from './sliceCache';
import { settleQueryOf, type SettleFresh, freshOfSettle } from './settleFresh';
import { applyPatchLocally, patchCells, refreshStaleness } from './cellPatchRequest';
import { noteSettleRead, runEndAlreadyRead } from './sliceReadMarks';
import { refreshCalcIssues } from '@/features/calculationIssues/refreshIssues';
import { calcStatusKey, followedAutoRuns, markRecalcSeenAfterSave, setCalcStatusIfNotNewer } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import type { CalcActiveJob } from '@/features/documents/calcStatus/calcStatusModel';
import { lastSavedAtOf } from '@/features/documents/issues/savedEdits';

// Запит патча й застосування до кешу — у `cellPatchRequest.ts` (`D-132`); реекспорт для сітки й тестів.
export {
  applyPatchLocally,
  buildRequest,
  patchCells,
  refreshStaleness,
  sendPatchBeacon,
  type PendingEdit,
} from './cellPatchRequest';

/**
 * Задачі перерахунку, вже враховані в зрізах (N-1): одна задача - одна інвалідація. `'skipped'` - задача нічого
 * не записала (AN-108 / P2-02) і зрізів не чіпала; пізніше «невідомо що записано» по ній ще перечитає зрізи.
 */
const settledJobs = new Map<string, 'refetched' | 'skipped'>();

/**
 * Скільки задач пам'ятаємо як враховані (P2-07). ⛔ Карта росла на кожну задачу перерахунку весь вік вкладки
 * (оператор тримає її відкритою днями, правка = задача). Повтор рішення потрібен лише для недавніх задач
 * (сітка і слідкувач доганяють одну й ту саму), тож старіші забуваємо — за порядком вставлення.
 */
const SettledJobsLimit = 256;

/**
 * Задачі перерахунку документа за період, поставлені правками і ще не враховані в зрізах (AN-108 / P2-02),
 * з порядковим номером постановки. Слідкувач переходить на новішу задачу, не дочекавшись старішої, тож
 * «остання нічого не записала» ще не означає «нічого не записано»: записане старішою знає лише вона.
 */
const pendingRecalculations = new Map<string, Map<string, number>>();
let recalculationSeq = 0;

/** Коли задачу правки поставлено (`Date.now()`), за її id — для `runEndAlreadyRead` (AC-2); знімається при `settle`. */
const jobRegisteredAt = new Map<string, number>();

/**
 * PERF-16: стеля очікуваних задач. Запис знімається лише коли задача завершилась, а слідкувач, що здався
 * (довга черга, обрив), лишав його назавжди — у вкладці, відкритій днями, мапа росла б із кожною правкою.
 */
const PendingJobsPerKeyLimit = 64;
const PendingKeysLimit = 256;

/**
 * Позначка «стару задачу вилучено через стелю»: має порядковий номер 0, тобто старіша за будь-яку, тож завершення
 * наступної задачі бачить «є невраховане старіше» й перечитує зрізи (гірше не буде — лише зайвий перезапит).
 */
const OverflowJobId = '#overflow';

/** Запам'ятовує задачу перерахунку, поставлену правкою (AN-108 / P2-02). */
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

/** Лишає найновіші `PendingJobsPerKeyLimit` задач; про вилучені пам'ятає позначка `OverflowJobId`. */
function pruneJobs(jobs: Map<string, number>): void {
  if (jobs.size <= PendingJobsPerKeyLimit) return;
  const ordered = [...jobs].filter(([id]) => id !== OverflowJobId).sort((a, b) => a[1] - b[1]);
  for (const [id] of ordered.slice(0, ordered.length - (PendingJobsPerKeyLimit - 1))) jobs.delete(id);
  jobs.set(OverflowJobId, 0);
}

/** Тест: скільки задач чекає по ключу `документ:період` (для перевірки стелі). */
export function pendingRecalculationCount(documentId: number, periodKey: number): number {
  return pendingRecalculations.get(`${documentId}:${periodKey}`)?.size ?? 0;
}

/**
 * Прибирає задачу і всі СТАРІШІ за неї з очікуваних; повертає, чи серед старіших була хоч одна - тобто
 * чи лишився невідомий запис, який мусить перекрити інвалідація цієї.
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
 * N-1 (RC15): скидає зрізи документа за період ПІСЛЯ завершення перерахунку - один раз на задачу.
 * Повертає `false`, якщо цю задачу вже оброблено (сітка і фоновий слідкувач не дублюють запити).
 *
 * ⛔ AN-108 / P2-02: `writtenCount === 0` (сервер: перерахунок нічого не записав) - зрізи не чіпаються: власна
 * правка вже в кеші (`applyPatchLocally`), а перезапит усіх змонтованих зрізів (до 91) на кожне
 * автозбереження - найдорожчий наслідок PATCH. `null`/`undefined` (невідомо, старий сервер) - як раніше.
 * Невраховані старіші задачі того самого документа (слідкувач перейшов з них на цю) теж змушують перечитати.
 *
 * ⛔ L3: задача формул одна на ДОКУМЕНТ і пише в кілька періодів. `writtenPeriods` (непорожній) - зрізи САМЕ цих
 * періодів застарівають (а не лише періоду правки); період правки, куди нічого не записано, не перечитується.
 * Відсутній/порожній (старий сервер, старий конверт) - невідомо: перечитується період правки, як раніше.
 *
 * @param writtenCount `JobStatus.writtenCount` завершеної задачі.
 * @param writtenPeriods `JobStatus.writtenPeriods` завершеної задачі (`yyyyMM`).
 * @param calcStatusFresh ✎ perf phase 2: `calc-status` уже покладено в кеш відповіддю `…/settle`, прочитаною ПІСЛЯ кінця задачі —
 *   повторний запит не потрібен.
 * @param fresh ✎ fx-cell-commit-3-requests: зрізи, проблеми розрахунку й стан таблиць, які `…/settle` прочитав ПІСЛЯ кінця задачі, —
 *   стають у кеш замість перезапиту (коміт комірки ≤ 3 запити); чого відповідь не покриває — перечитується, як доти.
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
  // Уже враховано як «нічого не записала», і знову нічого нового - повтор ігнорується.
  if (previous === 'skipped' && nothingWritten) return false;
  // ⚠ Видалення перед записом — щоб оновлена задача стала найсвіжішою в порядку вставлення.
  settledJobs.delete(jobId);
  settledJobs.set(jobId, nothingWritten ? 'skipped' : 'refetched');
  while (settledJobs.size > SettledJobsLimit) {
    const oldest = settledJobs.keys().next();
    if (oldest.done === true) break;
    settledJobs.delete(oldest.value);
  }
  if (!nothingWritten) {
    const known = writtenPeriods !== undefined && writtenPeriods !== null && writtenPeriods.length > 0;
    // Невраховані старіші задачі (olderPending) знають про період правки лише те, що він міг змінитися.
    const periods = known ? (olderPending ? [...writtenPeriods, periodKey] : writtenPeriods) : [periodKey];
    const runAhead = methodologyRunAhead(queryClient, documentId, periodKey);
    const registeredAt = jobRegisteredAt.get(jobId) ?? null;
    // ✎ integ-fx-grid-requests AC-2: прогін методологій, що стартував ПІСЛЯ постановки цієї задачі, вже закінчився і перечитав зрізи
    // того самого періоду (`useDocumentIssues`) — другий раз ті самі запити не потрібні (ні зрізи, ні переліки).
    const alreadyRead = !runAhead && periods.every((period) => period === periodKey) && runEndAlreadyRead(documentId, periodKey, registeredAt);
    if (!alreadyRead) {
      // ✎ fx-cell-commit-3-requests: зрізи, прочитані `settle` після кінця задачі, — у кеш без окремого `GET …/compact`.
      const fromSettle = fresh?.slices != null && applyFreshSlices(queryClient, documentId, periods, fresh.slices, fresh.sliceUpdates);
      if (!fromSettle) void invalidateSlicesForPeriods(queryClient, documentId, periods);
      noteSettleRead(documentId, periodKey, runAhead);
      // ✎ DOCUX L1 (BUG-6): перерахунок записав нові значення — переліки проблем розрахунку документа теж застаріли.
      // ✎ integ-fx-grid-freshness AC-1: … якщо прогону методологій, що їх перепише, не видно в `calc-status`: його кінець сам
      // перечитує переліки і зрізи (`useDocumentIssues`) — тут вони ще проміжні (запит на правку менше, а не більше).
      if (!runAhead) refreshCalcIssues(queryClient, documentId, fresh ?? {});
    }
  }
  // ✎ integ-issues-stale-header-2 (тестер b57c, новий документ): задача формул ПРАВКИ ставить автоперерахунок методологій
  // усередині себе (`EditAutoRecalculation`, вікно злиття 3 с) — її кінець і є мить, коли він уже в черзі. Чип опитує
  // `calc-status` лише поки бачить задачу, а в документі, що ще не рахувався, вікна очікування після збереження немає
  // (`calcStatusPollMs`): єдиний запит після PATCH ішов ДО постановки, прогін проходив непомітно, і проблема з'являлась лише
  // після наступної правки. Один запит на задачу правки — і далі чип веде задачу сам (навіть якщо нічого не записала: правка
  // `KIND` формул не змінює, а правило методології — так).
  if (!calcStatusFresh) void queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, periodKey), exact: true });
  jobRegisteredAt.delete(jobId);
  return true;
}

/**
 * ✎ integ-fx-grid-freshness AC-1: чи стежить сторінка за прогоном розрахунку документа, що ще попереду (`calc-status` у кеші
 * має задачі, і запит хтось спостерігає — чип опитує його, доки задачі є, а `useDocumentIssues` ловить кінець).
 */
export function methodologyRunAhead(queryClient: QueryClient, documentId: number, periodKey: number): boolean {
  const query = queryClient.getQueryCache().find({ queryKey: ['document', documentId, periodKey, 'calc-status'], exact: true });
  const jobs = (query?.state.data as { activeJobs?: unknown } | undefined)?.activeJobs;

  return query !== undefined && query.isActive() && Array.isArray(jobs) && jobs.length > 0;
}

/** Скільки разів фоновий слідкувач питає про задачу (2 с * 60 = 2 хв). */
const FollowMaxPolls = 60;

/**
 * Загальна стеля життя слідкувача від першої задачі (AN-108 / P2-03): `attempt` скидається на кожну нову задачу,
 * тож за безперервного введення стеля спроб сама по собі не спрацьовувала ніколи.
 */
const FollowMaxMs = 10 * 60_000;

/**
 * PERF-08: пока остання відповідь — `Queued`, слідкувач не здається за 10 хв: довга черга (годину) не повинна
 * мовчки губити оновлення. Ціна — один запит на документ×період раз на ~15 с (з розкидом), а не раз на 2 с.
 */
const FollowMaxQueuedMs = 60 * 60_000;

/** Активні слідкувачі: ключ `документ:період` -> остання задача, за якою він стежить (`settle` — чекає сервер). */
const activeFollowers = new Map<string, { jobId: string; settle: boolean; savedAt: number | null }>();

/** ✎ perf phase 2: скільки сервер тримає `…/settle`, чекаючи кінця задачі (мс; стеля сервера — 20 000). */
export const SettleWaitMs = 15_000;

/**
 * ✎ perf phase 2 (комірка ≤ 3 запити): стан задачі правки, дочеканий на сервері (`GET …/jobs/{id}/settle`), — замість опитування
 * `GET /jobs/{id}` кожні 2 с і окремого `calc-status` після кінця: той, прочитаний сервером ПІСЛЯ задачі, кладеться в кеш одразу.
 */
async function settleJob(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  jobId: string,
  savedAt: number | null,
): Promise<{ job: JobStatus; fresh: SettleFresh }> {
  const askedAt = Date.now();
  // ✎ fx-cell-commit-3-requests: і що сторінка перечитала б по кінцю задачі (видимі зрізи, перелік проблем, стан таблиць).
  const asked = settleQueryOf(queryClient, documentId, periodKey);
  const settled = await apiFetch<JobSettleResponse>(
    `/api/v1/documents/${String(documentId)}/jobs/${encodeURIComponent(jobId)}/settle?periodKey=${String(periodKey)}&waitMs=${String(SettleWaitMs)}${asked.query}`,
  );
  // Задачу правки вже бачено (сервер дочекався її): вікно «чекаємо задачу після збереження» закрито — без 3-секундних calc-status.
  if (settled.job.state !== 'Queued' && settled.job.state !== 'Running') markRecalcSeenAfterSave(documentId, savedAt);
  // ✎ fx-ux-b48-meds AC-1: автоперерахунок методологій, який поставила ця задача правки, веде довгий `…/jobs/{id}/settle`, а не
  // щосекундне опитування `calc-status` (≈ 3-4 фонові запити на кожну правку). Реєструється ДО запису стану в кеш, щоб інтервал
  // опитування чипа (`calcStatusPollMs`) уже бачив задачу як ведену.
  const autoRuns = autoRunsToFollow(settled.calcStatus, jobId);
  for (const run of autoRuns) followedAutoRuns.add(run);
  setCalcStatusIfNotNewer(queryClient, documentId, periodKey, settled.calcStatus, askedAt);
  for (const run of autoRuns) void followAutoRun(queryClient, documentId, periodKey, run);
  return { job: settled.job, fresh: freshOfSettle(settled, asked, periodKey) };
}

/** Скільки сервер тримає `…/settle` задачі автоперерахунку за один запит (мс): відповідь зі станом (прогрес) — не рідше за цей інтервал. */
export const AutoRunSettleWaitMs = 5_000;

/** Скільки запитів `settle` на задачу автоперерахунку, перш ніж чип знову опитує сам (8 * 5 с = 40 с). */
const AutoRunMaxRounds = 8;

/** Свої задачі автоперерахунку (`auto`) у черзі чи в роботі, які ще ніхто не веде; задача самої правки (`editJobId`) — ні. */
function autoRunsToFollow(status: { readonly activeJobs?: readonly CalcActiveJob[] } | null | undefined, editJobId: string): string[] {
  const jobs = Array.isArray(status?.activeJobs) ? status.activeJobs : [];
  return jobs
    .filter((job) => job.own && job.kind === 'auto' && job.jobId !== editJobId && !followedAutoRuns.has(job.jobId))
    .map((job) => job.jobId);
}

/**
 * ✎ fx-ux-b48-meds AC-1: один довгий запит замість опитування. Сервер чекає кінця задачі (черга + прогін) до `AutoRunSettleWaitMs` і
 * віддає стан розрахунку, прочитаний ПІСЛЯ неї; кінець кладе «актуально» в кеш чипа, а `useDocumentIssues` ловить зміну й
 * перечитує переліки. Збій (404, мережа, довга черга) знімає стеження й будить чип — він знову опитує сам.
 */
async function followAutoRun(queryClient: QueryClient, documentId: number, periodKey: number, jobId: string): Promise<void> {
  let finished = false;
  try {
    for (let round = 0; round < AutoRunMaxRounds && !finished; round += 1) {
      const askedAt = Date.now();
      const answer = await apiFetch<JobSettleResponse>(
        `/api/v1/documents/${String(documentId)}/jobs/${encodeURIComponent(jobId)}/settle?periodKey=${String(periodKey)}&waitMs=${String(AutoRunSettleWaitMs)}`,
      );
      finished = answer.job.state !== 'Queued' && answer.job.state !== 'Running';
      if (finished) followedAutoRuns.delete(jobId);
      setCalcStatusIfNotNewer(queryClient, documentId, periodKey, answer.calcStatus, askedAt);
    }
  } catch {
    // Стеження не вдалося — нижче чип повертається до власного опитування.
  } finally {
    followedAutoRuns.delete(jobId);
    if (!finished) void queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, periodKey), exact: true });
  }
}

/**
 * Чи стежить за задачею фоновий слідкувач (AN-108 / P2-03). Тоді сітка лише ЧИТАЄ кеш `['job', id]`, який
 * наповнює слідкувач, а не опитує той самий стан другим незалежним таймером.
 */
export function isFollowedJob(jobId: string): boolean {
  for (const follower of activeFollowers.values()) {
    if (follower.jobId === jobId) return true;
  }
  return false;
}

/** Чи прихована вкладка. */
function isHidden(): boolean {
  return typeof document !== 'undefined' && document.visibilityState === 'hidden';
}

/** Чекає, доки вкладка знову стане видимою (AN-108 / P2-03): прихована вкладка не опитує сервер. */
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
 * Фонове стеження за перерахунком, поставленим правкою (N-1).
 *
 * ⛔ Сітка, що поставила задачу, може розмонтуватися (перехід на іншу вкладку - «Contract»), і тоді її
 * власне стеження зникає разом з нею, а `staleTime` зрізів 5 хв лишає в кеші інших аркушів значення
 * ДО перерахунку (U3=200 замість 180). Слідкувач живе поза компонентом і по завершенні задачі
 * скидає зрізи всього документа за період.
 *
 * ⚠ Один слідкувач на документ і період: швидкі підряд правки не плодять цикли опитування, а лише
 * переводять наявного на НОВУ задачу (старіші перерахунки поглинаються останнім). Інвалідація - одна,
 * після завершення останньої задачі.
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
  // ✎ огляд #1078 (4): збереження, що поставило цю задачу (`noteSavedCells` іде ДО цього виклику) — його й позначає `settle`.
  const savedAt = lastSavedAtOf(documentId);
  if (existing) {
    existing.jobId = jobId;
    existing.savedAt = savedAt;
    if (options.settle === true) existing.settle = true;
    return;
  }
  const follower = { jobId, settle: options.settle === true, savedAt };
  activeFollowers.set(key, follower);
  void (async () => {
    let polledJob = follower.jobId;
    let settled = false;
    /** ✎ fx-cell-commit-3-requests: що приніс останній `settle` (для задачі `jobId`). */
    const lastFresh: { current: { jobId: string; fresh: SettleFresh } | null } = { current: null };
    try {
      const startedAt = Date.now();
      let attempt = 0;
      /** Скільки відповідей поспіль було `Queued` (для відкладання наступного запиту). */
      let queuedStreak = 0;
      let lastQueued = false;
      while (attempt < FollowMaxPolls && Date.now() - startedAt < (lastQueued ? FollowMaxQueuedMs : FollowMaxMs)) {
        // ⚠ Лише коли прихована: інакше перший запит іде синхронно зі стартом слідкувача, як і раніше.
        if (isHidden()) await untilVisible();
        if (follower.jobId !== polledJob) {
          polledJob = follower.jobId;
          attempt = 0;
          queuedStreak = 0;
        }
        // ⚠ Черга не з'їдає бюджет спроб: він міряє лише «Running»-опитування (≈ 2 хв), а чекання в черзі
        // обмежене часом (`FollowMaxQueuedMs`).
        if (!lastQueued) attempt += 1;
        const current = polledJob;
        const settle = follower.settle;
        const followedSave = follower.savedAt;
        const askedAt = Date.now();
        const job = await queryClient.fetchQuery({
          queryKey: ['job', current],
          queryFn: settle
            ? async () => {
                const answer = await settleJob(queryClient, documentId, periodKey, current, followedSave);
                lastFresh.current = { jobId: current, fresh: answer.fresh };
                return answer.job;
              }
            : () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(current)}`),
          staleTime: 0,
          retry: false,
        });
        // Поки опитували, з'явилась новіша задача: чекаємо на неї, а не скидаємо зрізи передчасно.
        if (follower.jobId !== current) continue;
        if (pollInterval(job.state) === false) {
          settled = true;
          const fresh = lastFresh.current?.jobId === current ? lastFresh.current.fresh : null;
          settleRecalculation(queryClient, current, documentId, periodKey, job.writtenCount, job.writtenPeriods, settle, fresh);
          return;
        }
        lastQueued = job.state === 'Queued';
        queuedStreak = lastQueued ? queuedStreak + 1 : 0;
        // ✎ perf phase 2: сервер уже чекав (`…/settle`) на задачу, що РАХУЄТЬСЯ, — питати знову одразу; відповів швидше за
        // секунду (не чекав) — як раніше. ⛔ Огляд #1078 (1): задача в ЧЕРЗІ — завжди відкладання 2→4→8→15 с, інакше
        // сторінка тримала б запит до сервера без перерви до 60 хв черги.
        if (settle && !lastQueued && Date.now() - askedAt >= 1_000) continue;
        // PERF-08: у черзі — 2→4→8→15 с, «Running» — ~2 с; розкид ±20 %, щоб клієнти не йшли в ногу.
        const delay = lastQueued ? stepOf(QueuedPollSteps, queuedStreak) : RecalculationPollMs;
        await new Promise((resolve) => setTimeout(resolve, randomJittered(delay)));
      }
    } catch {
      // Помилка опитування: слідкувач завершується, сітка (якщо змонтована) підхоплює стеження — див. `finally`.
    } finally {
      if (activeFollowers.get(key) === follower) activeFollowers.delete(key);
      // ⚠ AN-108 / P2-03: поки слідкувач жив, змонтована сітка свого таймера не тримала (`isFollowedJob`). Пішов,
      // не дочекавшись кінця, — один перезапит змусить спостерігача сітки перерахувати інтервал і стежити самому.
      if (!settled) {
        void queryClient.invalidateQueries({ queryKey: ['job', polledJob], exact: true });
        // ⛔ PERF-08: сітки може не бути (відкрито інший аркуш) — тоді ніхто не дочекається задачі, і зрізи
        // лишились би «свіжими» ще 5 хв з числами ДО перерахунку. Позначаємо їх застарілими БЕЗ перезапиту:
        // перечитаються при наступному показі; змонтована сітка підхопить задачу сама (рядок вище).
        void markDocumentPeriodStale(queryClient, documentId, periodKey);
      }
    }
  })();
}

/**
 * Видимий стан збереження (`B-35`, `#38`).
 *
 * ⛔ Оператор має бачити, чи дійшла його правка до сервера, а не здогадуватися
 * з відсутності помилки. Мовчазне автозбереження — небезпека, а не зручність:
 * саме так сформульований ризик у розборі `B-35`.
 */
export type SaveStatus = 'idle' | 'saving' | 'saved' | 'error';

/**
 * Хук пакетного збереження комірок.
 *
 * ⚠ Дебаунс ~500 мс і збереження перед закриттям вкладки — це `autosave.ts`
 * (`scheduleAutosave`, `useDocumentPending`), не цей хук: обидва механізми
 * працюють над `pending`-мапою ВСЬОГО документа (`pendingStore.ts`,
 * `D14-12`), а не над мапою однієї сітки, тож і живуть рівнем вище. Хук
 * натомість відповідає за ВИДИМИЙ підсумок: чи зберігається зараз, чи
 * збереглося, чи впало.
 */
export function useCellPatch(documentId: number): {
  patch: (request: PatchCellsRequest) => Promise<PatchCellsResponse>;
  /** Версії рядків після останнього успішного збереження. */
  rowVersions: Record<string, string>;
  isPending: boolean;

  /**
   * Розбіжності останньої відмови `ECR-CELL-0409` (`BE-06`).
   *
   * ⛔ Було `unknown[]` — і саме тому інтерфейс показував лише ЛІЧИЛЬНИК
   * («змінено комірок: 3»). Тип, який нічого не обіцяє, не дає чого показати:
   * щоб намалювати «їхнє значення 12.40 · A. Serikbayev · 14:02», треба знати,
   * що ці поля існують.
   */
  conflicts: CellConflictDto[];

  /**
   * Скільки розбіжних комірок сервер НЕ вмістив у перелік (стеля — 100).
   *
   * ⚠ `0` — усе вмістилося. Мовчати про решту не можна: людина, яка бачить сто
   * рядків із трьохсот, вважає, що бачить усі.
   */
  moreConflicts: number;
  /** Видимий індикатор для оператора — не лише лічильник незбереженого. */
  status: SaveStatus;

  /**
   * Задача перерахунку, поставлена ОСТАННІМ успішним патчем; `null` — стежити
   * нема за чим (`BE-05`).
   *
   * ⚠ Останній, а не перший: кожен наступний патч того самого зрізу ставить
   * СВІЙ перерахунок, і показувати стан уже витісненої задачі означало б
   * повідомити «перераховано» про числа, які відтоді змінилися ще раз.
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

      try {
        const response = await patchCells(documentId, request);

        // ⚠ Версії оновлюються З ВІДПОВІДІ. Без цього наступний патч піде зі
        // старим `baseVersion` і отримає 409 на власних змінах — конфлікт із
        // самим собою, який неможливо пояснити користувачеві.
        versions.current = { ...versions.current, ...response.rowVersions };

        applyPatchLocally(queryClient, request, response);
        refreshStaleness(queryClient, documentId, request.periodKey, request.rows.map((row) => row.rowKey), request, Boolean(response.recalculationJobId));
      refreshRequiredInputsAfterSave(queryClient, documentId, request.tableInstanceId, request.rows.map((row) => row.rowKey), request.rows.flatMap((row) => row.cells.map((cell) => cell.columnCode)));

        // ⚠ `BE-05`: `null` у відповіді означає «перерахунку не поставлено»
        // (гілка відкладання `DAT-05`) — і тоді стеження ЗНІМАЄТЬСЯ, а не
        // лишається на попередній задачі: її результат уже не описує те, що
        // зараз у зрізі. `?? null` навмисно: поле необов'язкове в контракті,
        // тож `undefined` зі старішого сервера має читатися так само.
        setRecalculationJobId(response.recalculationJobId ?? null);
        if (response.recalculationJobId) {
          followRecalculation(queryClient, response.recalculationJobId, documentId, request.periodKey, { settle: true });
        }

        // ⚠ «Збережено» показується ТИМЧАСОВО, а не назавжди: індикатор, який
        // ніколи не гасне, оператор перестає читати за перший же день, і він
        // перестає відповідати на питання «чи зберігся мій щойновведений
        // рядок». Дві секунди — досить, щоб побачити, і мало, щоб набриднути.
        setStatus('saved');
        savedTimer.current = setTimeout(() => setStatus('idle'), 2000);

        return response;
      } catch (error) {
        // ⛔ Конфлікт не «вирішується» мовчазним перезаписом: перелік
        // розбіжностей іде в діалог порівняння, і рішення ухвалює людина.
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
    },
    [documentId, queryClient],
  );

  // ⚠ Таймер живе в `ref`, а не лише всередині `patch`: компонент може
  // розмонтуватися між «збережено» і спливанням двох секунд (перехід на іншу
  // таблицю), і виклик `setStatus` на розмонтованому хуку — попередження
  // React, яке нічого корисного не робить, лише шумить у консолі.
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
 * Скільки розбіжних комірок сервер не вмістив у перелік (`BE-06`).
 *
 * ⛔ Число приходить РЯДКОМ — така конвенція розширень `ProblemDetails` на
 * сервері (у шаблон каталогу підставляються лише поля типу `string`). Тому
 * `Number(...)`, а не приведення типу: `'37' as number` скомпілювалося б і дало
 * б рядок там, де далі стоїть арифметика.
 *
 * ⚠ Усе, що не розбирається в скінченне число (поля немає, старіший сервер,
 * чужий формат), — це `0`, тобто «про решту нічого не відомо». Показати `NaN`
 * у реченні «і ще N комірок» було б гірше за мовчання.
 */
export function moreConflictsOf(error: EcrApiError): number {
  const raw = error.problem.extensions2?.[MoreConflictsExtension];
  const parsed = Number(raw);

  return Number.isFinite(parsed) && parsed > 0 ? parsed : 0;
}

/**
 * Як часто питати стан перерахунку, поставленого правкою комірки.
 *
 * ⛔ Не `PollMs` із `jobFollow.ts` (1.5 с), і це свідоме розходження, а не
 * недогляд. Ті задачі оператор запускає РУКАМИ і дивиться на кнопку, доки вони
 * йдуть; ця ж ставиться сама на кожне автозбереження — тобто в найгарячішому
 * циклі роботи, де відкрита вкладка опитує фон постійно. Директива називає
 * стелю прямо: інтервал ≥ 2 с.
 *
 * ⚠ Що вважати кінцевим станом — вирішує `pollInterval` із того ж
 * `jobFollow.ts`, а не власна копія переліку станів: саме розходження двох
 * копій цього правила й коштувало `Q-234`.
 */
export const RecalculationPollMs = 2000;

/** Видимий підсумок перерахунку для статус-рядка сітки. */
interface RecalculationStatus {
  /** Стан задачі; `undefined` — відповіді ще немає. */
  state: string | undefined;

  /** Що показати оператору; `null` — стежити нема за чим. */
  outcome: JobOutcome | null;

  /**
   * Коли перерахунок завершився, `ГГ:ХХ`; `null` — ще йде або нема за чим
   * стежити.
   */
  finishedAt: string | null;

  /**
   * Скільки комірок записав завершений перерахунок (`JobStatus.writtenCount`, AN-108 / P2-02);
   * `null` — ще йде або невідомо.
   */
  writtenCount: number | null;

  /** Періоди (`yyyyMM`), де перерахунок записав комірки (`JobStatus.writtenPeriods`, L3); `null` - невідомо. */
  writtenPeriods: number[] | null;
}

/**
 * Стежить за задачею перерахунку, поставленою правкою комірки (`BE-05`).
 *
 * ⛔ Головне, чого тут НЕМАЄ: жодного `invalidateQueries` зрізу. Це прямий
 * припис директиви, і він захищає вже виконану роботу — `CL-01…03` прибрали
 * перезапит найважчого `GET` системи з кожного успішного збереження. Повернути
 * його «лише на час перерахунку» означало б повернути його на кожне
 * автозбереження, бо перерахунок ставиться саме ним.
 *
 * ⚠ Опитування зупиняється на кінцевому стані (`pollInterval` → `false`):
 * нескінченне опитування готової задачі — це запит раз на дві секунди від
 * КОЖНОЇ відкритої вкладки документа, назавжди.
 *
 * ⚠ `retry: false` і `outcomeOf(..., isError)`: відмова читання — це НЕ «ще
 * виконується». Без цього розрізнення статус-рядок показував би
 * «перераховується» вічно на задачі, стан якої просто не віддали (`Q-156`,
 * той самий дефект, від якого `outcomeOf` рятує кнопку експорту).
 */
export function useRecalculationStatus(jobId: string | null): RecalculationStatus {
  /*
   * ⛔ Порожній рядок прирівняний до `null`, і це не перестраховка. Сервер
   * каже «перерахунку не поставлено» саме `null`-ом (`BE-05`), але рядок
   * нульової довжини, який колись міг би приїхати замість нього, зібрав би
   * адресу `/api/v1/jobs/` — тобто ПЕРЕЛІК задач замість стану однієї, під
   * правом `System.ViewHealth`, якого в редактора немає. Замість мовчазного
   * стеження ні за чим оператор побачив би 403 на кожне збереження.
   */
  const active = jobId !== null && jobId.length > 0 ? jobId : null;

  const job = useQuery({
    // ⚠ Ключ той самий за формою, що в решті екранів, які стежать за задачами
    // (`ExportButton`, `SnapshotsPage`): один `jobId` — один запис у кеші,
    // навіть якщо на нього дивляться з двох місць одночасно.
    queryKey: ['job', active],

    // ⚠ `encodeURIComponent` обов'язковий: `jobId` має вигляд
    // `IFormulaRecalculationJob#42`, а `#` в URL ПОЧИНАЄ ФРАГМЕНТ —
    // незакодований він обрізає шлях до `/api/v1/jobs/IFormulaRecalculationJob`,
    // і сервер чесно відповідає 404. Саме на цьому падав крок 17 `smoke.ps1`.
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(active ?? '')}`),
    enabled: active !== null,
    // ⛔ AN-108 / P2-03: за задачею, яку веде фоновий слідкувач (`followRecalculation`), сітка НЕ тримає
    // другого таймера на той самий ключ — лише читає кеш, який той наповнює. Інтервал перераховується на
    // кожне оновлення запиту, тож коли слідкувач піде без кінцевого стану, сітка підхопить опитування сама.
    // PERF-08: ≥ 2 с на «Running»; поки задача в черзі — 2→4→8→15 с, усе з розкидом ±20 %.
    refetchInterval: (query) =>
      active !== null && isFollowedJob(active) ? false : jobRefetchInterval(query, RecalculationPollMs),
    retry: false,
  });

  const outcome = active === null ? null : outcomeOf(job.data?.state, job.isError);

  /*
   * ⚠ Час завершення — КЛІЄНТСЬКИЙ, і це названо вголос: `JobStatus` несе
   * `state`/`percent`/`message`/`error` і не несе жодної позначки часу
   * (`IBackgroundJobScheduler.cs`). Тому «14:02» означає «коли це побачив цей
   * екран», а не «коли воркер закрив прогін». Різниця — один інтервал
   * опитування, і для рядка «перераховано о…» вона не має ціни; вигадувати
   * точніше з наявних даних ніяк.
   */
  /*
   * ⚠ У стані лежить МОМЕНТ, а не готовий рядок. Напис складається при
   * рендері, бо `formatTime` бере мову з каталогу: збережений рядок пережив
   * би перемикання мови і лишився б у записі попередньої.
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

  // ⚠ Нова задача гасить час попередньої НЕГАЙНО, ще до її першої відповіді:
  // інакше «перераховано о 14:02» висіло б поруч із правкою, зробленою о 14:05.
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
 * Момент чужої правки, часом інтерфейсу (`BE-06`).
 *
 * ⛔ `null` на вході — це `null` на виході, а не поточний час і не порожній
 * рядок. Сервер каже `null` рівно тоді, коли автора й моменту встановити не
 * вдалося, і підставити тут «зараз» означало б повернути той самий дефект,
 * який `BE-06` і прибирає, — лише на клієнті.
 *
 * ✎ 2026-09-19. Тут і в статус-рядку перерахунку стояв власний `clockLabel`,
 * що складав `ГГ:ХХ` вручну, і його коментар пояснював це так: «`D15-09`
 * забороняє `toLocale*()` без явної локалі, а явної локалі тут узяти ніде:
 * `kz` не є тегом BCP-47, і `Intl` на ньому кидає `RangeError`».
 *
 * ⛔ Перша половина правдива, друга — ні. Місце, де локаль береться, існує і
 * називається `shared/format`: `formatLocale()` зводить мову продукту до
 * чинного тегу (`kz` → `kk`), а `formatTime()` через нього й іде. Що воно НЕ
 * кидає саме на `kz`, доводить `shared/format/__tests__/locale.test.ts`
 * (`не кидає на мові, якої немає в BCP-47`).
 *
 * ⚠ Ціна тієї неправди була видима: `formatTime` під `en` дає `2:05 PM`
 * (`datetime.test.ts`), а `clockLabel` — завжди `14:05`. Тобто на одному
 * екрані англійського інтерфейсу момент чужої правки й момент перерахунку
 * писалися 24-годинним записом, а кожна інша позначка часу — 12-годинним.
 * Рівно те, чого цей самий коментар і застерігався уникати: «два різні
 * написи часу на одному екрані читалися б як два різні поняття».
 */
export function conflictTimeLabel(iso: string | null): string | null {
  if (iso === null) return null;

  const at = new Date(iso);

  return Number.isNaN(at.getTime()) ? null : formatTime(at);
}
