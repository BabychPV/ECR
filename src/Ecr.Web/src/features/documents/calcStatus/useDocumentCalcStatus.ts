import { useQuery, type QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { lastSavedAtOf } from '../issues/savedEdits';
import type { DocumentCalcStatus } from './calcStatusModel';

/** Вікно очікування задачі правки після першої швидкої частини (`FastAwaitAfterSaveMs`) — кожні 3 с. */
export const CalcStatusPollMs = 3_000;

/**
 * ✎ fx-calc-issues-ui-1213 AC-3 (тестер b67: проблема з'являлась через 7,5 с, ціль ≤ 5 с; рішення людини 13.12): поки задача
 * в черзі чи рахується (стан сервера: переживає перезавантаження, видно чужі й нічні задачі) — кожну 1 с; одна ітерація
 * опитування з 3 с давала до 3 с зайвого чекання після кінця прогону.
 */
export const CalcStatusActivePollMs = 1_000;

/** Скільки після збереження вікно очікування задачі правки опитує щосекунди (задача стає видимою через вікно злиття сервера). */
export const FastAwaitAfterSaveMs = 10_000;

/**
 * Поки результати застарілі — раз на 15 с: тихий автоперерахунок після правки (Q2) ставить задачу з вікном злиття
 * (`CalculationTrigger.EditDebounce`, 3 с з integ-issues-stale-header-2; доти 20 с), і чип має показати «Queued / Recalculating»
 * без дії людини.
 */
export const CalcStatusStalePollMs = 15_000;

/**
 * Ключ — ПІД префіксом картки `['document', id, період]`: перерахунок на завершенні вже скидає цей префікс
 * (`SheetActions`), тож чип оновлюється без окремої проводки.
 */
export const calcStatusKey = (documentId: number, periodKey: number) =>
  ['document', documentId, periodKey, 'calc-status'] as const;

/** `GET /documents/{id}/calc-status` — без кешу браузера (`no-store`, як і сервер). */
export function getCalcStatus(documentId: number, periodKey: number): Promise<DocumentCalcStatus> {
  const query = new URLSearchParams({ periodKey: String(periodKey) });

  return apiFetch<DocumentCalcStatus>(`/api/v1/documents/${String(documentId)}/calc-status?${query.toString()}`, { cache: 'no-store' });
}

/**
 * ✎ integ-issues-stale-header AC-1 (тестер b48 issues-fresh): скільки після збереження комірок чип опитує `calc-status`, навіть
 * якщо відповідь «актуально, задач немає». Задачу автоперерахунку сервер ставить ПІСЛЯ проходу формул правки, а частину
 * «застарілість» віддає з кешу 4 с (`GetDocumentCalcStatusHandler.CacheLifetime`) — перший запит після збереження ще бачить
 * «актуально». Доти опитування на цьому зупинялося, задача правки проходила непомітно, і шапка, Issues й «Recalculating…»
 * лишались старими до F5.
 */
export const AwaitRecalcAfterSaveMs = 20_000;

/**
 * ✎ fx-ux-b48-meds AC-1: задачі автоперерахунку, за якими стежить `settle` (див. `followAutoRun` у `useCellPatch`), — для них чип не
 * опитує `calc-status`. Запис живе, поки йде стеження; при збої стеження знімається, і чип повертається до опитування.
 */
export const followedAutoRuns = new Set<string>();

/**
 * ✎ integ-fx-grid-requests AC-1: вікно очікування задачі правки (`AwaitRecalcAfterSaveMs`) закривається, щойно побачено задачу
 * ПІСЛЯ цього збереження (далі — за задачами й застарілістю), а в документі, який ще жодного разу не рахувався
 * (`calculatedAt === null`: методологій немає чи прогону не було), не відкривається взагалі — раніше кожна правка
 * коштувала ~7 зайвих `GET calc-status` за 20 с.
 *
 * @param jobSeenFor Момент збереження, після якого вже бачили задачу (`null` — ні).
 * @returns Інтервал опитування `calc-status`; `false` — не опитувати.
 */
export function calcStatusPollMs(
  data: DocumentCalcStatus | undefined,
  localActive: boolean,
  savedAt: number | null,
  now: number,
  jobSeenFor: number | null = null,
): number | false {
  // ✎ fx-ux-b48-meds AC-1: усі задачі, що йдуть, веде довгий запит `…/jobs/{id}/settle` (сервер чекає кінця й віддає стан) —
  // опитування `calc-status` щосекунди для них дублювало б його (≈ 3-4 зайві запити на правку). Кінець задачі кладе стан у кеш.
  if (!localActive && data !== undefined && data.activeJobs.length > 0 && data.activeJobs.every((job) => followedAutoRuns.has(job.jobId))) return false;
  if (localActive || (data?.activeJobs.length ?? 0) > 0) return CalcStatusActivePollMs;
  const awaiting = savedAt !== null && now - savedAt < AwaitRecalcAfterSaveMs && jobSeenFor !== savedAt && data?.calculatedAt !== null;
  if (awaiting) return now - savedAt < FastAwaitAfterSaveMs ? CalcStatusActivePollMs : CalcStatusPollMs;
  return data?.resultsStale === true ? CalcStatusStalePollMs : false;
}

/** Документ → момент збереження, після якого `calc-status` уже показував задачу (`calcStatusPollMs`, `jobSeenFor`). */
const jobSeenAfterSave = new Map<number, number>();

/**
 * ✎ perf phase 2: задачу правки побачено не через `calc-status`, а через `…/jobs/{id}/settle` (сервер дочекався її кінця) —
 * вікно `AwaitRecalcAfterSaveMs` для останнього збереження закривається, інакше чип ще 20 с опитував би «актуально» кожні 3 с.
 */
/** Момент збереження, після якого задачу документа вже бачили (`null` — ні). */
export function jobSeenAfterSaveOf(documentId: number): number | null {
  return jobSeenAfterSave.get(documentId) ?? null;
}

export function markRecalcSeenAfterSave(documentId: number, savedAt: number | null): void {
  // ✎ огляд #1078 (4): лише збереження, чию задачу дочекались; новіше збереження чекає СВОЮ задачу.
  if (savedAt !== null && savedAt === lastSavedAtOf(documentId)) jobSeenAfterSave.set(documentId, savedAt);
}

/**
 * ✎ огляд #1078 (3): стан розрахунку з відповіді, запит якої почався о `askedAt`, кладеться в кеш, лише якщо кеш не
 * оновився ПІСЛЯ старту цього запиту (опитування чипа, інший запит) — старіший знімок не перезаписує новіший.
 *
 * @returns Чи покладено.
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
  if (updatedAt > askedAt) return false;
  queryClient.setQueryData(key, data);
  return true;
}

/** ✎ DOCUX L4: стан розрахунку документа із сервера; опитується, поки є задача або результати застарілі. */
export function useDocumentCalcStatus(documentId: number, periodKey: number, localActive: boolean): DocumentCalcStatus | undefined {
  const query = useQuery({
    queryKey: calcStatusKey(documentId, periodKey),
    queryFn: () => getCalcStatus(documentId, periodKey),
    retry: false,
    refetchInterval: (state) => {
      // ✎ ux-tester-b48-meds AC-5: сторінка видаленого документа (404) далі опитувала calc-status - документа немає, питати нічого.
      if (isGone(state.state.error)) return false;
      const data = validCalcStatus(state.state.data);
      const savedAt = lastSavedAtOf(documentId);
      if (savedAt !== null && (data?.activeJobs.length ?? 0) > 0) jobSeenAfterSave.set(documentId, savedAt);

      return calcStatusPollMs(data, localActive, savedAt, Date.now(), jobSeenAfterSaveOf(documentId));
    },
  });

  return validCalcStatus(query.data);
}

/** `404 Not Found` від сервера: документа (чи періоду) немає - опитування безглузде. */
export function isGone(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 404;
}

/** Відповідь без очікуваної форми (старший сервер, проксі, порожнє тіло) — «не знаємо»: працює запас із картки. */
function validCalcStatus(data: DocumentCalcStatus | null | undefined): DocumentCalcStatus | undefined {
  return data !== null && data !== undefined && Array.isArray(data.activeJobs) && Array.isArray(data.staleMonths) ? data : undefined;
}
