import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/features/audit/fileName';

/** Завантажений пакет шаблону: тіло й ім'я, яке запропонував сервер (або `null`). */
export interface TemplatePackageFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * Пакет шаблону `ecr-template-package` v1 (версія з залежностями, без Id бази). Право `Template.View`.
 *
 * ⛔ `fetch` → blob, а не посилання: відмову (`403`, `404`, `429`) браузер за посиланням показав би сирим JSON;
 * тут вона стає `EcrApiError`. Відповідь — файл, схеми тіла в контракті немає навмисно.
 *
 * ⚠ `method: 'GET'` названо явно: сторож `EndpointCoverageTests` виводить метод із налаштувань виклику.
 */
export async function fetchTemplatePackage(templateVersionId: number): Promise<TemplatePackageFile> {
  const response = await apiFetchResponse(
    `/api/v1/template-versions/${String(templateVersionId)}/export`,
    { method: 'GET' },
  );

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/** Запит імпорту пакета шаблону (пакет, згоди на залежності, хеш плану). */
export type TemplateImportRequest = components['schemas']['TemplateImportRequest'];

/** Звіт-план імпорту пакета шаблону. */
export type TemplateImportReport = components['schemas']['TemplateImportReportDto'];

/**
 * План імпорту пакета шаблону (`dryRun=true`): шаблон, кожна залежність, блокери, вплив на SSRS і `planHash`. Право
 * `Template.Import`. Запис (`dryRun=false`) сервер у цій збірці ще не виконує.
 */
export function planTemplateImport(request: TemplateImportRequest, dryRun = true): Promise<TemplateImportReport> {
  return apiFetch<TemplateImportReport>(
    `/api/v1/templates/import?dryRun=${dryRun ? 'true' : 'false'}`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(request),
    },
  );
}
