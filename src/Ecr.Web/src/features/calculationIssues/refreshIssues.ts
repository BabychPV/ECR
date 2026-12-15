import type { QueryClient, QueryKey } from '@tanstack/react-query';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { refreshTableStatus, tableStatusKey } from '@/features/documents/tableStatusKey';
import type { TableStatus } from '@/features/documents/api';
import type { CalculationIssues } from './api';

/**
 * ✎ fx-cell-commit-3-requests: що сервер уже прочитав ПІСЛЯ кінця задачі правки (`settle`) — ці ключі стають у кеш з відповіді,
 * а не перезапитуються.
 */
export interface FreshAfterSettle {
  /** Перелік проблем розрахунку і ключ, під яким його тримає сторінка. */
  readonly issues?: { readonly key: QueryKey; readonly data: CalculationIssues } | null;
  /** Стан таблиць документа за період. */
  readonly tableStatus?: { readonly periodKey: number; readonly data: TableStatus[] } | null;
}

/** Кладе свіже в кеш, якщо цей ключ саме не читається (старіше читання доїхало б пізніше); повертає, чи покладено. */
function putFresh(queryClient: QueryClient, key: QueryKey, data: unknown): boolean {
  const query = queryClient.getQueryCache().find({ queryKey: key, exact: true });
  if (query?.state.fetchStatus === 'fetching') return false;
  queryClient.setQueryData(key, data);

  return true;
}

function sameKey(left: QueryKey, right: QueryKey): boolean {
  return left.length === right.length && left.every((part, index) => part === right[index]);
}

/**
 * ✎ DOCUX L1 (BUG-6): смуга «Calculation: rows not included…» не оновлювалась після виправлення комірки — запит
 * `calculation-issues` після збереження ніхто не інвалідував (лише картку й результати), і він чекав фокусу вікна.
 *
 * Ключі проблем — `['document', id, період, 'calculation-issues' | 'calculation-issues-year', копія]` (`api.ts`).
 */
function isCalcIssuesKey(key: QueryKey, documentId: number): boolean {
  return (
    key[0] === 'document' &&
    key[1] === documentId &&
    (key[3] === 'calculation-issues' || key[3] === 'calculation-issues-year')
  );
}

/**
 * Після збереження рядків: перечитати ті переліки проблем документа, де є хоч один збережений рядок. Інші збереження
 * (рядки, яких у переліку немає) запиту не дають — автозбереження не платить зайвим `GET` за кожну правку.
 */
export function refreshCalcIssuesAfterSave(queryClient: QueryClient, documentId: number, rowKeys: readonly string[]): void {
  if (rowKeys.length === 0) return;
  const saved = new Set(rowKeys);
  const cached = queryClient.getQueriesData<CalculationIssues>({
    predicate: (query) => isCalcIssuesKey(query.queryKey, documentId),
  });

  for (const [key, data] of cached) {
    if (data === undefined) continue;
    const listed = [...(data.items ?? []), ...(data.formulaErrors ?? [])].some((issue) => saved.has(issue.rowKey));
    if (listed) void queryClient.invalidateQueries({ queryKey: key, exact: true });
  }
}

/** ✎ ux-b48-commit-requests: пауза в правках, після якої перечитуються переліки, яких `settle` не віддав (як зведення переліку документів). */
export const SecondaryIssuesRefetchDelayMs = 15_000;
const secondaryTimers = new WeakMap<QueryClient, Map<number, ReturnType<typeof setTimeout>>>();

function scheduleSecondaryIssuesRefetch(
  queryClient: QueryClient,
  documentId: number,
  others: (query: { queryKey: QueryKey }) => boolean,
): void {
  const timers = secondaryTimers.get(queryClient) ?? new Map<number, ReturnType<typeof setTimeout>>();
  secondaryTimers.set(queryClient, timers);
  const pending = timers.get(documentId);
  if (pending !== undefined) clearTimeout(pending);
  timers.set(
    documentId,
    setTimeout(() => {
      timers.delete(documentId);
      void queryClient.refetchQueries({ predicate: (query) => others(query) && query.isStale(), type: 'active' });
    }, SecondaryIssuesRefetchDelayMs),
  );
}

/**
 * Після перерахунку формул документа (сітка, кінець задачі в `calc-status`): усі переліки проблем документа застаріли — і
 * заповненість/помилки таблиць (✎ integ-issues-freshness (в): дерево таблиць оновлюється разом з Issues).
 */
export function refreshCalcIssues(queryClient: QueryClient, documentId: number, fresh: FreshAfterSettle = {}): void {
  const issues = fresh.issues != null && putFresh(queryClient, fresh.issues.key, fresh.issues.data) ? fresh.issues.key : null;
  const others = (query: { queryKey: QueryKey }): boolean => isCalcIssuesKey(query.queryKey, documentId) && (issues === null || !sameKey(query.queryKey, issues));
  if (issues === null) {
    void queryClient.invalidateQueries({ predicate: others });
  } else {
    // ✎ ux-b48-commit-requests: `settle` віддає ОДИН перелік; інші активні (документ «рік»: місячний ключ дерева таблиць поруч із річним
    // Issues) стають застарілими без запиту й перечитуються ОДИН раз після паузи в правках — на коміт це 0 запитів, а не 1-2.
    void queryClient.invalidateQueries({ predicate: others, refetchType: 'none' });
    scheduleSecondaryIssuesRefetch(queryClient, documentId, others);
  }
  const status = fresh.tableStatus != null ? tableStatusKey(documentId, fresh.tableStatus.periodKey) : null;
  if (status === null || fresh.tableStatus == null || !putFresh(queryClient, status, fresh.tableStatus.data)) {
    refreshTableStatus(queryClient, documentId);
    return;
  }
  // ✎ fx-cell-commit-3-requests: період екрана — з відповіді `settle`; інші періоди документа застарілі без запиту.
  void queryClient.invalidateQueries({
    predicate: (query) => query.queryKey[0] === 'document-tables-status' && query.queryKey[1] === documentId && !sameKey(query.queryKey, status),
    refetchType: 'none',
  });
}

/**
 * ✎ integ-issues-stale-header AC-2 (тестер b48: «Validate не допомагає 35+ с»): ручна «Validate» перечитує й ті джерела Issues,
 * яких сама перевірка не дає, — проблеми розрахунку (шапка «Calculated with issues», «Fill in …») і стан розрахунку
 * (`calc-status`: чип знову опитує, якщо задача правки ще в черзі). Без цього «Validate» оновлювала лише свої знахідки.
 */
export function refreshAfterValidation(queryClient: QueryClient, documentId: number, periodKey: number): void {
  refreshCalcIssues(queryClient, documentId);
  void queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, periodKey), exact: true });
}
