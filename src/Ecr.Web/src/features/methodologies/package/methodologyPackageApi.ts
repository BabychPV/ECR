import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';

/** Завантажений пакет методологій: тіло й ім'я, яке запропонував сервер (або `null`). */
export interface MethodologyPackageFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/** Запит імпорту пакета методологій (пакет, вибір методологій, хеш плану). */
export type MethodologyImportRequest = components['schemas']['MethodologyPackageImportRequest'];

/** Звіт-план імпорту пакета методологій. */
export type MethodologyImportReport = components['schemas']['MethodologyPackageImportReportDto'];

/** Методологія у звіті імпорту. */
export type MethodologyImportItem = components['schemas']['MethodologyPackageImportItemDto'];

/** Рядок звіту: блокер або попередження. */
export type MethodologyPackageIssue = components['schemas']['MethodologyPackageIssueDto'];

/**
 * Пакет `ecr-methodology-package` v2: вибрані скриптові версії одним файлом. Право `Calculation.View`.
 *
 * ⛔ `fetch` → blob, а не посилання: відмова (`403`, `404`, `422`, `429`) стає `EcrApiError` з локалізованим текстом, а не
 * сирим JSON у вкладці. Відповідь — файл, схеми тіла в контракті немає навмисно.
 */
export async function fetchMethodologyPackage(
  versionIds: readonly number[],
  includeLibraries: boolean,
): Promise<MethodologyPackageFile> {
  const response = await apiFetchResponse('/api/v1/methodologies/package/export', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ versionIds, includeLibraries }),
  });

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/**
 * Імпорт пакета методологій: план (`dryRun=true`) або запис вибраних чернетками (`dryRun=false` з `planHash` плану).
 * Право `Calculation.EditFormula`.
 */
export function planMethodologyImport(request: MethodologyImportRequest, dryRun = true): Promise<MethodologyImportReport> {
  return apiFetch<MethodologyImportReport>(
    `/api/v1/methodologies/package/import?dryRun=${dryRun ? 'true' : 'false'}`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    },
  );
}
