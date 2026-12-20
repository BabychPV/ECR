import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';

/** A downloaded template package: the body and the name the server suggested (or `null`). */
export interface TemplatePackageFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * The `ecr-template-package` v1 template package (a version with dependencies, without database Ids). The `Template.View` right.
 *
 * ⛔ `fetch` → blob, not a link: a refusal (`403`, `404`, `429`) would be shown by the browser as raw JSON for a link;
 * here it becomes `EcrApiError`. The response is a file, the body schema is deliberately absent from the contract.
 *
 * ⚠ `method: 'GET'` is named explicitly: the guard `EndpointCoverageTests` derives the method from the call settings.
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

/** A template package import request (the package, dependency consents, the plan hash). */
export type TemplateImportRequest = components['schemas']['TemplateImportRequest'];

/** The template package import plan report. */
export type TemplateImportReport = components['schemas']['TemplateImportReportDto'];

/**
 * Template package import: a plan (`dryRun=true` — the template, each dependency, blockers, SSRS impact, `planHash`) or writing
 * a draft (`dryRun=false` with the plan's `planHash`). The `Template.Import` right.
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
