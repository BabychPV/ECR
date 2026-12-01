import type { QueryClient } from '@tanstack/react-query';

/**
 * Ключ заповненості й помилок таблиць документа (`GET …/tables/status`, `useTableStatus`).
 *
 * ⚠ Окремий модуль без залежностей: ключ інвалідують і чанк сітки (кінець перерахунку), і сторінка (кінець перевірки).
 */
export const tableStatusKey = (documentId: number, periodKey: number) => ['document-tables-status', documentId, periodKey] as const;

/**
 * ✎ integ-issues-freshness (в): червоний лічильник помилок таблиці (останній збережений підсумок ПЕРЕВІРКИ) і крапки
 * заповненості дерева таблиць застарівали до перезавантаження — ключ інвалідувала лише смуга копій аркуша. Тепер — після
 * кожної перевірки (ручної й тихої після збереження) і після кінця перерахунку; усі періоди документа.
 */
export function refreshTableStatus(queryClient: QueryClient, documentId: number): void {
  void queryClient.invalidateQueries({ queryKey: ['document-tables-status', documentId] });
}
