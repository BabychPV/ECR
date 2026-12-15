import type { QueryClient, QueryKey } from '@tanstack/react-query';
import type { JobSettleResponse, TableSliceDto } from '@/api/types';
import type { FreshAfterSettle } from '@/features/calculationIssues/refreshIssues';
import { tableStatusKey } from '@/features/documents/tableStatusKey';
import { visibleSlicesOf } from './sliceCache';
import { expandCompactSlice } from './sliceFetch';

/**
 * ✎ fx-cell-commit-3-requests (коміт комірки ≤ 3 запити): що сторінка перечитувала ОКРЕМИМИ запитами по кінцю задачі правки —
 * видимі зрізи (`GET …/compact`), перелік проблем розрахунку (`calculation-issues`), стан таблиць (`tables/status`) — `settle`
 * читає на сервері сам, після кінця задачі, і віддає в тій самій відповіді.
 *
 * ⚠ Проситься лише ЗМОНТОВАНЕ й видиме зараз (те, що перечитала б інвалідація); чого відповідь не покрила — перечитується,
 * як доти (`settleRecalculation`).
 */

/** Найбільше зрізів в одній відповіді `settle` (`DocumentAfterSaveController.MaxSettleTables`). */
export const MaxSettleTables = 8;

/** Що попрошено в `settle`. */
export interface SettleAsked {
  /** Хвіст рядка запиту (`&tables=…&issues=true…`), порожньо — нічого понад стан задачі. */
  readonly query: string;
  /** Ключ кешу переліку проблем, який просили; `null` — не просили. */
  readonly issuesKey: QueryKey | null;
  /** Чи просили стан таблиць. */
  readonly tableStatus: boolean;
  /** Попрошені зрізи → лічильник змін їхніх даних у кеші в мить запиту (огляд #1166: запис без задачі між читанням і відповіддю). */
  readonly sliceUpdates: ReadonlyMap<number, number>;
}

/** Відповідь `settle`, готова до кешу. */
export interface SettleFresh extends FreshAfterSettle {
  /** Зрізи (розгорнуті з компактної форми); `null` — сервер їх не віддав (задача нічого не записала чи не просили). */
  readonly slices: readonly TableSliceDto[] | null;
  /** `SettleAsked.sliceUpdates` запиту, що приніс `slices`. */
  readonly sliceUpdates: ReadonlyMap<number, number>;
}

/**
 * Активний перелік проблем документа за період — коли він ОДИН (оригінал або одна копія, місяць або рік); кілька різних —
 * `null`: просити нічого, перечитуються, як доти.
 */
function activeIssuesKey(queryClient: QueryClient, documentId: number, periodKey: number): QueryKey | null {
  const keys = queryClient
    .getQueryCache()
    .findAll({
      predicate: (query) =>
        query.isActive() &&
        query.queryKey[0] === 'document' &&
        query.queryKey[1] === documentId &&
        (query.queryKey[3] === 'calculation-issues' || query.queryKey[3] === 'calculation-issues-year'),
    })
    .map((query) => query.queryKey);
  // ✎ ux-b48-commit-requests: документ «рік» тримає поруч місячний ключ (дерево таблиць) і річний (Issues) ТОГО Ж періоду й копії —
  // просимо річний (повний перелік року); місячний лишається поза відповіддю (`refreshCalcIssues` перечитає його після паузи в правках).
  const first = keys.find((key) => key[3] === 'calculation-issues-year') ?? keys[0];
  if (first === undefined) return null;
  const sameScope = (key: QueryKey): boolean => key[2] === first[2] && key[4] === first[4];
  if (!keys.every(sameScope) || first[2] !== periodKey) return null;
  const copy = first[4];

  return copy === null || typeof copy === 'number' ? first : null;
}

/** Що попросити в `settle` задачі правки документа за період. */
export function settleQueryOf(queryClient: QueryClient, documentId: number, periodKey: number): SettleAsked {
  const parts: string[] = [];
  const sliceUpdates = visibleSlicesOf(queryClient, documentId, periodKey, MaxSettleTables);
  for (const id of sliceUpdates.keys()) parts.push(`tables=${String(id)}`);
  const issuesKey = activeIssuesKey(queryClient, documentId, periodKey);
  if (issuesKey !== null) {
    parts.push('issues=true');
    if (typeof issuesKey[4] === 'number') parts.push(`sheetCopyId=${String(issuesKey[4])}`);
    if (issuesKey[3] === 'calculation-issues-year') parts.push('year=true');
  }
  const tableStatus = queryClient.getQueryCache().find({ queryKey: tableStatusKey(documentId, periodKey), exact: true })?.isActive() === true;
  if (tableStatus) parts.push('tableStatus=true');

  return { query: parts.map((part) => `&${part}`).join(''), issuesKey, tableStatus, sliceUpdates };
}

/** Відповідь `settle` → те, що стане в кеш (лише попрошене). */
export function freshOfSettle(settled: JobSettleResponse, asked: SettleAsked, periodKey: number): SettleFresh {
  return {
    slices: settled.slices == null ? null : settled.slices.map(expandCompactSlice),
    sliceUpdates: asked.sliceUpdates,
    issues: asked.issuesKey !== null && settled.calculationIssues != null ? { key: asked.issuesKey, data: settled.calculationIssues } : null,
    tableStatus: asked.tableStatus && settled.tableStatus != null ? { periodKey, data: settled.tableStatus } : null,
  };
}
