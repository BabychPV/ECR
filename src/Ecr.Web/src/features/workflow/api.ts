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
export { submissionTargetKey, type SubmissionTarget };

/** Стан аркуша за період місячної колонки — `Submitted`/`Approved` позначаються в заголовку. */
export type MonthColumnStatus = components['schemas']['MonthColumnStatusDto'];

/** Ціль подання одного аркуша окремим запитом (точна відмова сервера, якщо вона є). */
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

/** Елемент компактної пакетної відповіді `GET …/submission-targets/compact`. */
type CompactTargetItem = components['schemas']['CompactSubmissionTargetItemDto'];
type CompactTarget = components['schemas']['CompactSubmissionTargetDto'];

/**
 * ✎ perf-doc93: повна ціль (та сама, що `GET …/submission-target`) з компактної: стан місяця сервер віддає раз на місяць
 * (`monthStates`), а колонки місяців — у `monthColumnCodes`; `monthColumns` — колонки таблиць `monthTables` зі станом свого
 * місяця, у порядку `monthColumnCodes` (так само, як збирає сервер, `CompactSubmissionTargetDto.Expand`).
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
 * ✎ perf-live-doc96: ціль подання аркуша — запити, зроблені в одному такті (вкладки, сітка, Issues річного документа
 * питають ВСІ аркуші разом), ідуть ОДНИМ `GET …/submission-targets/compact`, а не по запиту на аркуш. Ключі кешу, відповіді й
 * відмови для кожного аркуша — ті самі, що й раніше: аркуш без цілі в пакеті (сервер відмовив би) і будь-який збій
 * пакета питаються окремо, тож людина бачить ту саму помилку. Один аркуш — одразу окремий запит.
 *
 * ⚠ Причина: Land (20 аркушів) на відкритті слав 20 запитів через фонову чергу (≤ 2 одночасно) — ~2,8 с хвоста мережі на
 * live (тестер b59c).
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
      // Мікрозадача, а не таймер: збирає запити того самого такту рендера й не залежить від фальшивих таймерів тестів.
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

  // ✎ perf-phase2 (огляд #1077): частинами по `SubmissionTargetsChunk` аркушів — сотня аркушів у рядку запиту не впирається
  // в межу довжини URL і не падає мовчки в N окремих запитів. Частини йдуть паралельно; збій частини — лише її аркуші окремо.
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

/** Найбільше аркушів в одному `GET …/submission-targets/compact` (сервер приймає ≤ 200; рядок запиту лишається коротким). */
export const SubmissionTargetsChunk = 50;

/** Одна частина пакета; збій чи не-масив — порожньо (ці аркуші питаються окремо). */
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
    // ✎ perf-doc93: компактна форма (Land, 20 аркушів: 3,0 МБ → 0,9 МБ), розгорнута в ту саму ціль.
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
    // будь-який збій частини — її аркуші окремо (та сама відмова, що й раніше)
  }

  return byKey;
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
