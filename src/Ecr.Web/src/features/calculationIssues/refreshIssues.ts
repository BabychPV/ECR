import type { QueryClient, QueryKey } from '@tanstack/react-query';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { refreshTableStatus } from '@/features/documents/tableStatusKey';
import type { CalculationIssues } from './api';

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

/**
 * Після перерахунку формул документа (сітка, кінець задачі в `calc-status`): усі переліки проблем документа застаріли — і
 * заповненість/помилки таблиць (✎ integ-issues-freshness (в): дерево таблиць оновлюється разом з Issues).
 */
export function refreshCalcIssues(queryClient: QueryClient, documentId: number): void {
  void queryClient.invalidateQueries({ predicate: (query) => isCalcIssuesKey(query.queryKey, documentId) });
  refreshTableStatus(queryClient, documentId);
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
