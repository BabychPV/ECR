import { apiEnqueue, apiFetch, apiFetchResponse, type AcceptedJob } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';

/**
 * Calculations without a document — subjects (✎ integ-flert-ui, DESIGN-pi-composition-methodology §4.6): flare calculations
 * FLERT_* as separate entities. Server — `CalcSubjectsController` (`/api/v1/calc-subjects/*`): rights, «approved period
 * is immutable» (409) and recalculation on gas composition change are there.
 *
 * ⛔ Address and method are literals side by side: the guard `EndpointCoverageTests` looks for the `/api/v1/…` literal in client code together with
 * the method.
 */
export type CalcSubjectList = components['schemas']['CalcSubjectListDto'];
export type CalcSubject = components['schemas']['CalcSubjectDto'];
export type CalcSubjectPeriod = components['schemas']['CalcSubjectPeriodDto'];
export type CalcSubjectResults = components['schemas']['CalcSubjectResultsDto'];
export type CalcSubjectResult = components['schemas']['CalcSubjectResultDto'];
export type CalcSubjectRejections = components['schemas']['CalcSubjectRejectionsDto'];
export type CalcSubjectRejection = components['schemas']['CalcSubjectRejectionDto'];
export type CalcSubjectStream = components['schemas']['CalcSubjectStreamDto'];
export type CalcSubjectPipeline = components['schemas']['CalcSubjectPipelineDto'];
export type CalcSubjectPipelineStep = components['schemas']['CalcSubjectPipelineStepDto'];
export type CalcSubjectSyncState = components['schemas']['CalcSubjectSyncStateDto'];
export type CalcSubjectViewPreview = components['schemas']['CalcSubjectViewPreviewDto'];
export type CalcSubjectRule = components['schemas']['CalcSubjectRuleDto'];
export type CalcSubjectPermitRule = components['schemas']['CalcSubjectPermitRuleDto'];
export type CalcSubjectSlot = components['schemas']['CalcSubjectSlotDto'];
export type CalcSubjectProjectLink = components['schemas']['CalcSubjectProjectLinkDto'];
export type CalcSubjectViewColumn = components['schemas']['CalcSubjectViewColumnDto'];
export type CalcSubjectSourceYears = components['schemas']['CalcSubjectSourceYearsDto'];
export type CalcSubjectSourceYear = components['schemas']['CalcSubjectSourceYearDto'];
export type CalcSubjectSourceCandidate = components['schemas']['CalcSubjectSourceCandidateDto'];

/**
 * Cache keys of the «External calculations» section — under the prefix `['calcSubjects', 'subject', id]`, so invalidation
 * `queryKeys.calcSubjects.subject(id)` after sync, run or approval refreshes both the chain and the settings.
 */
export const streamKeys = {
  stream: (id: number) => ['calcSubjects', 'subject', id, 'stream'] as const,
  pipeline: (id: number) => ['calcSubjects', 'subject', id, 'pipeline'] as const,
  syncState: (id: number) => ['calcSubjects', 'subject', id, 'sync-state'] as const,
  sourceYears: (id: number) => ['calcSubjects', 'subject', id, 'source-years'] as const,
  sourceCandidates: (id: number, year: number) => ['calcSubjects', 'subject', id, 'source-candidates', year] as const,
  dataSources: () => ['calcSubjects', 'editor', 'data-sources'] as const,
  sources: () => ['calcSubjects', 'editor', 'sources'] as const,
  methodologies: () => ['calcSubjects', 'editor', 'methodologies'] as const,
  projects: () => ['calcSubjects', 'editor', 'projects'] as const,
  // ⛔ No `rangeColumn` in the key: the view column set does not depend on it, and typing in the field would wipe the preview and hints.
  preview: (dataSourceId: number, view: string) => ['calcSubjects', 'editor', 'preview', dataSourceId, view] as const,
};

/** `GET …/{id}/stream` — full stream configuration for the editor. */
export const getCalcSubjectStream = (id: number): Promise<CalcSubjectStream> =>
  apiFetch<CalcSubjectStream>(`/api/v1/calc-subjects/${String(id)}/stream`);

/** `POST …/streams` — a new stream (no code in the client: everything comes from configuration). */
export const createCalcSubjectStream = (body: CalcSubjectStream): Promise<CalcSubjectStream> =>
  apiFetch<CalcSubjectStream>('/api/v1/calc-subjects/streams', { method: 'POST', body: JSON.stringify(body) });

/** `PUT …/{id}/stream` — configuration change. */
export const updateCalcSubjectStream = (id: number, body: CalcSubjectStream): Promise<CalcSubjectStream> =>
  apiFetch<CalcSubjectStream>(`/api/v1/calc-subjects/${String(id)}/stream`, { method: 'PUT', body: JSON.stringify(body) });

/** `GET …/{id}/pipeline` — state chain steps. */
export const getCalcSubjectPipeline = (id: number): Promise<CalcSubjectPipeline> =>
  apiFetch<CalcSubjectPipeline>(`/api/v1/calc-subjects/${String(id)}/pipeline`);

/** `GET …/{id}/sync-state` — sync state (watermark, last reconciliation, range). */
export const getCalcSubjectSyncState = (id: number): Promise<CalcSubjectSyncState> =>
  apiFetch<CalcSubjectSyncState>(`/api/v1/calc-subjects/${String(id)}/sync-state`);

/** «Synchronize»: 202 with `jobId`; the reconciliation range comes from the stream's project periods. */
export const syncCalcSubject = (id: number): Promise<AcceptedJob> => apiEnqueue(`/api/v1/calc-subjects/${String(id)}/sync`);

/** First rows of the source view (`Integration.Manage`); `dataSourceId` — the connection, `view` — the view. */
export const previewSourceView = (dataSourceId: number, view: string, rangeColumn: string | null): Promise<CalcSubjectViewPreview> =>
  rangeColumn === null || rangeColumn === ''
    ? apiFetch<CalcSubjectViewPreview>(`/api/v1/sources/${String(dataSourceId)}/views/${encodeURIComponent(view)}/preview`)
    : apiFetch<CalcSubjectViewPreview>(
        `/api/v1/sources/${String(dataSourceId)}/views/${encodeURIComponent(view)}/preview?rangeColumn=${encodeURIComponent(rangeColumn)}`,
      );

export const listCalcSubjects = (): Promise<CalcSubjectList> => apiFetch<CalcSubjectList>('/api/v1/calc-subjects');

export const listCalcSubjectPeriods = (id: number): Promise<CalcSubjectPeriod[]> =>
  apiFetch<CalcSubjectPeriod[]>(`/api/v1/calc-subjects/${String(id)}/periods`);

export const getCalcSubjectResults = (id: number, periodKey: number): Promise<CalcSubjectResults> =>
  apiFetch<CalcSubjectResults>(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/results`);

/**
 * ✎ fx-flert-sync-months-outside-project (AC-2): rows the methodology rejected in the last finished run of the month, each with
 * its reason (the missing source document, or the rule).
 */
export const getCalcSubjectRejections = (id: number, periodKey: number): Promise<CalcSubjectRejections> =>
  apiFetch<CalcSubjectRejections>(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/rejections`);

/** «Recalculate» / «Calculate period»: 202 with `jobId` (job queued). */
export const runCalcSubjectPeriod = (id: number, periodKey: number): Promise<AcceptedJob> =>
  apiEnqueue(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/run`);

/** «Approve»: after this the period results are immutable. */
export const approveCalcSubjectPeriod = (id: number, periodKey: number): Promise<CalcSubjectPeriod> =>
  apiFetch<CalcSubjectPeriod>(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/approve`, { method: 'POST' });

/**
 * «Return to work» (✎ project-window, stage 4, §7.6): an approved month is open again; the reason is required. Right
 * `Calculation.ReopenSubjectPeriod`; 409 — the month has no owner project, the project window is closed or the project is archived.
 */
export const reopenCalcSubjectPeriod = (id: number, periodKey: number, reason: string): Promise<CalcSubjectPeriod> =>
  apiFetch<CalcSubjectPeriod>(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/reopen`, {
    method: 'POST',
    body: JSON.stringify({ reason } satisfies components['schemas']['ReopenCalcSubjectPeriodRequest']),
  });

/**
 * Entries «year → document source project» of a calculation (✎ project-window, after stage 4f): a period run takes documents
 * from the project of the period's year; a year without an entry — `409 ECR-CALC-4091`. Reading — `Calculation.View`; `canManage` — whether changes are allowed.
 */
export const getCalcSubjectSourceYears = (id: number): Promise<CalcSubjectSourceYears> =>
  apiFetch<CalcSubjectSourceYears>(`/api/v1/calc-subjects/${String(id)}/source-projects`);

/** Projects the server will accept as a source for a year: visible, not archived, of this year (rights — as for stream change). */
export const listCalcSubjectSourceCandidates = (id: number, year: number): Promise<CalcSubjectSourceCandidate[]> =>
  apiFetch<CalcSubjectSourceCandidate[]>(`/api/v1/calc-subjects/${String(id)}/source-projects/${String(year)}/candidates`);

/**
 * Sets the source project for a year (adds an entry or replaces the project); the reason is REQUIRED (goes to the journal; without it — 422).
 * 409 — the year has approved months, the project is archived or the year entry was just created by someone else.
 */
export const setCalcSubjectSourceYear = (id: number, year: number, projectId: number, reason: string): Promise<CalcSubjectSourceYears> =>
  apiFetch<CalcSubjectSourceYears>(`/api/v1/calc-subjects/${String(id)}/source-projects/${String(year)}`, {
    method: 'PUT',
    body: JSON.stringify({ projectId, reason } satisfies components['schemas']['SetCalcSubjectSourceYearRequest']),
  });

/** Removes a year entry; the reason is REQUIRED (in the request body, goes to the journal). 409 — the year has approved months. */
export const removeCalcSubjectSourceYear = (id: number, year: number, reason: string): Promise<CalcSubjectSourceYears> =>
  apiFetch<CalcSubjectSourceYears>(`/api/v1/calc-subjects/${String(id)}/source-projects/${String(year)}`, {
    method: 'DELETE',
    body: JSON.stringify({ reason } satisfies components['schemas']['RemoveCalcSubjectSourceYearRequest']),
  });

/** Export workbook. */
export interface CalcSubjectExportFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * «Flaring» export to Excel: results of all subjects of a period or of one (`rpt.v_FlaringResults`).
 *
 * ⛔ `fetch` → blob, not a link: with a link the browser would show a refusal (`422`, `403`) as raw JSON.
 */
export async function fetchCalcSubjectExport(periodKey: number, subjectId: number | null): Promise<CalcSubjectExportFile> {
  const params = new URLSearchParams({ periodKey: String(periodKey) });
  if (subjectId !== null) params.set('subjectId', String(subjectId));
  const response = await apiFetchResponse(`/api/v1/calc-subjects/export?${params.toString()}`, { method: 'GET' });
  return { blob: await response.blob(), fileName: fileNameOf(response.headers.get('Content-Disposition')) };
}

/** Period key YYYYMM from a year and month (1–12). */
export function periodKeyOf(year: number, month: number): number {
  return year * 100 + month;
}

/** Period key YYYYMM from a date (picker month). */
export function periodKeyOfDate(date: Date): number {
  return periodKeyOf(date.getFullYear(), date.getMonth() + 1);
}

/** Previous calendar month relative to `now` — the default period for «Calculate period» (report for last month). */
export function previousMonthKey(now: Date = new Date()): number {
  const month = now.getMonth();
  return month === 0 ? periodKeyOf(now.getFullYear() - 1, 12) : periodKeyOf(now.getFullYear(), month);
}
