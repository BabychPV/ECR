import type { QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ DOCUX L6-клієнт (контракт doc-ux-server): порожні обов'язкові входи методологій таблиці — з СЕРВЕРА, по ВСІХ рядках
 * (і тих, яких людина не правила), і для таблиць, ще не змонтованих прокруткою. Модель сітки (`needsInput.ts`) лишається
 * для миттєвого відгуку під час введення; цей перелік — правда для лічильника, F8 і «Submit».
 */
export type RequiredInputs = components['schemas']['RequiredInputsDto'];
export type RequiredInputCellDto = components['schemas']['RequiredInputCellDto'];

export const requiredInputsKey = (documentId: number, tableInstanceId: number) =>
  ['required-inputs', documentId, tableInstanceId] as const;

/** `GET /documents/{id}/tables/{tableInstanceId}/required-inputs` — одна таблиця (перечитати після збереження її рядка). */
export function getRequiredInputs(documentId: number, tableInstanceId: number): Promise<RequiredInputs> {
  return apiFetch<RequiredInputs>(`/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/required-inputs`);
}

export type DocumentRequiredInputs = components['schemas']['DocumentRequiredInputsDto'];

/**
 * ✎ perf-missing-inputs-panel: перелік УСІХ таблиць документа за період одним запитом. Той самий префікс
 * `['required-inputs', documentId]`, що й у таблиці, — `refreshAllRequiredInputs` перечитує і його.
 */
export const documentRequiredInputsKey = (documentId: number, periodKey: number) =>
  ['required-inputs', documentId, 'period', periodKey] as const;

/**
 * ✎ perf-missing-inputs-panel: `GET /documents/{id}/required-inputs?periodKey=` — порожні обов'язкові входи всіх видимих
 * таблиць документа за період одним запитом (doc 96: доти ~83 запити на період, по одному на таблицю).
 */
export function getDocumentRequiredInputs(documentId: number, periodKey: number): Promise<DocumentRequiredInputs> {
  return apiFetch<DocumentRequiredInputs>(`/api/v1/documents/${String(documentId)}/required-inputs?periodKey=${String(periodKey)}`);
}

/**
 * ✎ perf-missing-inputs-panel: розкласти перелік документа в кеш таблиць (`requiredInputsKey`) — сітка й вузол аркуша читають
 * саме його. Свіжіший запис таблиці (перечитаний після збереження) старішим переліком документа не затирається.
 */
export function seedRequiredInputs(
  queryClient: QueryClient,
  documentId: number,
  data: DocumentRequiredInputs,
  updatedAt: number,
): void {
  for (const table of data.tables) {
    const key = requiredInputsKey(documentId, table.tableInstanceId);
    const own = queryClient.getQueryState(key)?.dataUpdatedAt ?? 0;
    if (own < updatedAt) queryClient.setQueryData(key, table, { updatedAt });
  }
}

/**
 * Після збереження рядків: перечитати перелік таблиці, якщо збережений рядок у ньому є (заповнили вимогу). Інші
 * збереження запиту не дають — автозбереження не платить переліком за кожну правку.
 * ✎ perf-missing-inputs-panel: запис таблиці читають лише спостерігачі без власного запиту (`enabled: false`), тож
 * перечитується явно (`fetchQuery`) — лише ця таблиця, не весь документ.
 */
export function refreshRequiredInputsAfterSave(
  queryClient: QueryClient,
  documentId: number,
  tableInstanceId: number,
  rowKeys: readonly string[],
  columnCodes: readonly string[] = [],
): void {
  const key = requiredInputsKey(documentId, tableInstanceId);
  const cached = queryClient.getQueryData<RequiredInputs>(key);
  if (cached === undefined) return;
  const saved = new Set(rowKeys);
  // ✎ R3 row-active-condition F2 (AC-5): зміна статусу (Running ↔ Inactive) змінює, ЧИ рядок рахується, — перелік
  // перечитується одразу, навіть якщо рядка в ньому не було (Inactive → Running повертає «Required» без ручного Refresh).
  const exclusion = new Set(cached.exclusionColumns ?? []);
  if (cached.cells.some((cell) => saved.has(cell.rowKey)) || columnCodes.some((code) => exclusion.has(code))) {
    void queryClient.invalidateQueries({ queryKey: key, exact: true });
    // Збій перечитування лишає попередній перелік (як доти з `retry: false`).
    void queryClient
      .fetchQuery({ queryKey: key, queryFn: () => getRequiredInputs(documentId, tableInstanceId), staleTime: 0, retry: false })
      .catch(() => undefined);
  }
}

/** Відмова подання через порожні обов'язкові входи (`ECR-SUB-4221` validationBlocked / `ECR-CALC-0437`). */
export function isRequiredInputsRefusal(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return false;
  const code = error.problem.errorCode;
  const messageKey = error.problem.extensions2?.['messageKey'];

  return code === 'ECR-CALC-0437' || (code === 'ECR-SUB-4221' && typeof messageKey === 'string' && messageKey.includes('validationBlocked'));
}

/** Перечитати переліки всіх таблиць документа (після відмови сервера в поданні). */
export function refreshAllRequiredInputs(queryClient: QueryClient, documentId: number): Promise<void> {
  return queryClient.invalidateQueries({ queryKey: ['required-inputs', documentId] });
}
