import type { QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { getRequiredInputs, requiredInputsKey, type RequiredInputs } from './requiredInputsServer';

export type DocumentRequiredInputs = components['schemas']['DocumentRequiredInputsDto'];

/**
 * ✎ perf-missing-inputs-panel: перелік УСІХ таблиць документа за період одним запитом. Той самий префікс
 * `['required-inputs', documentId]`, що й у таблиці, — `refreshAllRequiredInputs` (requiredInputsServer) перечитує і його.
 */
export const documentRequiredInputsKey = (documentId: number, periodKey: number) =>
  ['required-inputs', documentId, 'period', periodKey] as const;

/**
 * ✎ perf-missing-inputs-panel: перелік таблиці — з переліку ВСІХ таблиць документа за період
 * (`GET /documents/{id}/required-inputs?periodKey=`): запити таблиць аркуша, що стартують разом, отримують ОДИН спільний
 * запит документа (`fetchQuery` того самого ключа), а не по запиту на таблицю (doc 96: доти ~83 на період). Відповідь без
 * очікуваної форми (старший сервер, заглушка) чи без таблиці — `null`: «не перевірено», а не збій сторінки.
 * Інвалідовано лише таблицю (збережено її рядок — `refreshRequiredInputsAfterSave`) — запит самої таблиці, не всього документа;
 * інвалідовано і документ (`refreshAllRequiredInputs`) — знову один спільний запит документа.
 */
export function getRequiredInputsFromDocument(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  tableInstanceId: number,
): Promise<RequiredInputs | null> {
  const documentKey = documentRequiredInputsKey(documentId, periodKey);
  if (
    queryClient.getQueryState(requiredInputsKey(documentId, tableInstanceId))?.isInvalidated === true &&
    queryClient.getQueryState(documentKey)?.isInvalidated !== true
  ) {
    return getRequiredInputs(documentId, tableInstanceId);
  }
  return queryClient
    .fetchQuery({
      queryKey: documentKey,
      queryFn: () =>
        apiFetch<DocumentRequiredInputs>(`/api/v1/documents/${String(documentId)}/required-inputs?periodKey=${String(periodKey)}`),
      staleTime: 30_000,
      // Перелік документа живе, поки відкрито документ: інакше «перечитати все» після простою пішло б по таблиці.
      gcTime: 3_600_000,
      retry: false,
    })
    .then((data) => (Array.isArray(data.tables) ? data.tables.find((table) => table.tableInstanceId === tableInstanceId) : null) ?? null);
}
