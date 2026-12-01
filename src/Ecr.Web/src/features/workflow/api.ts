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

/** Подія журналу переходів стану аркуша (`BE-11b`); тип — зі згенерованої схеми. */
export type WorkflowEvent = components['schemas']['WorkflowEventDto'];

/**
 * Журнал переходів документа за період, найновіші перші.
 *
 * ⚠ Ключ починається з `['document', id, period]` навмисно: `SheetActions`
 * після кожної дії скидає саме цей префікс, тож щойно зроблене подання
 * з'являється в розгорнутій історії без окремого зв'язку між компонентами.
 *
 * @param enabled запит іде лише тоді, коли блок розгорнуто.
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
  };
}

function copyParam(sheetCopyId: number | null): string {
  return sheetCopyId === null ? '' : `&sheetCopyId=${String(sheetCopyId)}`;
}

/** Рядок журналу дій на аркуші (правка комірки людиною або дія процесу); тип - зі згенерованої схеми. */
export type SheetActivityItem = components['schemas']['SheetActivityItem'];

/** Сторінка журналу дій аркуша. */
export type SheetActivityPage = components['schemas']['SheetActivityPage'];

/** Розмір сторінки журналу аркуша в панелі History. */
export const SheetActivityPageSize = 50;

/**
 * Журнал дій на аркуші за період (панель History, режим «Sheet log»): правки значень людьми й дії процесу з
 * коментарем, найновіші перші, keyset по 50.
 *
 * ⚠ Ключ під префіксом `['document', id, period]`: будь-яка дія робочого процесу (`SheetActions`) скидає його,
 * тож щойно зроблене відхилення з'являється в журналі без зв'язку між компонентами.
 *
 * @param includeSystem додати системні зміни значень (перерахунок, інтеграція); типово лише дії людей.
 * @param enabled запит іде лише коли панель показує цей режим.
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

/** Тіло відкликання аркуша (`BE-31`). */
export type RecallSheetRequest = components['schemas']['RecallSheetRequest'];

/**
 * Чи може ПОТОЧНИЙ користувач відкликати аркуш: автор подання, рівень `Submit`,
 * жоден крок маршруту не підписано. Рішення сервера — клієнт його не вгадує.
 *
 * ⚠ Ключ під префіксом `['document', id, period]` — з тієї ж причини, що й
 * історія: будь-яка дія робочого процесу скидає і цю відповідь.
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

/** Чи може поточний користувач правити значення поданого аркуша (D-442/D-445); тип — зі згенерованої схеми. */
export type ApproverEditAvailability = components['schemas']['ApproverEditAvailabilityDto'];

/**
 * ✎ борг D-445: чи правка ПОДАНОГО аркуша цим користувачем пройде на сервері — лише погоджувач
 * поточного кроку маршруту. Рішення сервера тим самим правилом, що й запис; клієнт його не вгадує (роль кроку,
 * маршрут, грант знає лише сервер). Відповідь — лише для форми екрана: запис однаково перевіряє правило.
 *
 * ⚠ Ключ під префіксом `['document', id, period]` — як `useRecallAvailability`: погодження кроку переводить
 * чергу далі, і `SheetActions` після кожної дії скидає саме цей префікс.
 *
 * @param enabled запит іде лише для поданого аркуша (`editsDeferToServer`).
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

/** Що подасть «Подати» на аркуші (D-441); тип — зі згенерованої схеми. */
export type SubmissionTarget = components['schemas']['SubmissionTargetDto'];

/** Стан аркуша за період місячної колонки — `Submitted`/`Approved` позначаються в заголовку. */
export type MonthColumnStatus = components['schemas']['MonthColumnStatusDto'];

/**
 * Ключ відповіді `GET …/submission-target` для аркуша й відкритого на екрані періоду.
 *
 * ⚠ Окремий префікс, а не `['document', id, period]`: подання іде в ІНШИЙ період, ніж відкритий (D-441),
 * і скидання ключа відкритого періоду цю відповідь не оновило б. `SheetActions` скидає
 * `['submission-target', id]` після кожної дії робочого процесу.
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

export function fetchSubmissionTarget(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null = null,
): Promise<SubmissionTarget> {
  return apiFetch<SubmissionTarget>(
    `/api/v1/documents/${String(documentId)}/submission-target?sheetDefId=${String(sheetDefId)}&periodKey=${String(periodKey)}${copyParam(sheetCopyId)}`,
  );
}

/**
 * Цільовий період подання (D-441): найраніший неподаний `Open`/`Grace`, наступний, відкриті періоди для вибору
 * і статуси місячних колонок. Рішення — сервера: стан періоду для подання ЕФЕКТИВНИЙ (за датами).
 *
 * ✎ D-441 «миготіння скелета»: при зміні аркуша чи періоду (новий ключ) лишається відповідь ПОПЕРЕДНЬОГО ключа
 * (`keepPreviousData`), щоб рядок дій не підмінявся скелетом на один запит. ⛔ Ця відповідь — лише для ФОРМИ рядка:
 * `isPlaceholderData === true` означає «ціль ще чужого аркуша/періоду», і подавати за нею не можна —
 * `useSheetActions` тоді вимикає «Подати» (`submit.checking`) і бере ціль лише з непідставних даних.
 */
export function useSubmissionTarget(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  sheetCopyId: number | null = null,
  /** ✎ submitted-months AC-3: річна розкладка — стани ВСІХ місяців перечитуються (опитування стежить лише за якорем). */
  refetchMs: number | false = false,
): UseQueryResult<SubmissionTarget> {
  return useQuery({
    queryKey: submissionTargetKey(documentId, sheetDefId, periodKey, sheetCopyId),
    queryFn: () => fetchSubmissionTarget(documentId, sheetDefId, periodKey, sheetCopyId),
    placeholderData: keepPreviousData,
    refetchInterval: refetchMs,
  });
}
