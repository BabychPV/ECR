import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';

/** Downloaded methodology package: body and the name proposed by the server (or `null`). */
export interface MethodologyPackageFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/** Methodology package import request (package, choice of methodologies, plan hash). */
export type MethodologyImportRequest = components['schemas']['MethodologyPackageImportRequest'];

/** Methodology package import plan report. */
export type MethodologyImportReport = components['schemas']['MethodologyPackageImportReportDto'];

/** A methodology in the import report. */
export type MethodologyImportItem = components['schemas']['MethodologyPackageImportItemDto'];

/** Report row: blocker or warning. */
export type MethodologyPackageIssue = components['schemas']['MethodologyPackageIssueDto'];

/**
 * `ecr-methodology-package` v2 package: selected script versions in one file. Right `Calculation.View`.
 *
 * ⛔ `fetch` → blob, not a link: a refusal (`403`, `404`, `422`, `429`) becomes an `EcrApiError` with localised text, not
 * raw JSON in a tab. The response is a file, the body schema is deliberately absent from the contract.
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
 * Methodology package import: a plan (`dryRun=true`) or writing the selected ones as drafts (`dryRun=false` with the plan's `planHash`).
 * Right `Calculation.EditFormula`.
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
