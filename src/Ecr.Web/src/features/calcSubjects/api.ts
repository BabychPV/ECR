import { apiEnqueue, apiFetch, apiFetchResponse, type AcceptedJob } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';

/**
 * Розрахунки без документа — суб'єкти (✎ integ-flert-ui, DESIGN-pi-composition-methodology §4.6): факельні розрахунки
 * FLERT_* окремими сутностями. Сервер — `CalcSubjectsController` (`/api/v1/calc-subjects/*`): права, «погоджений період
 * незмінний» (409) і перерахунок за зміною складу газу — там.
 *
 * ⛔ Адреса і метод — літералами поруч: сторож `EndpointCoverageTests` шукає в коді клієнта літерал `/api/v1/…` разом із
 * методом.
 */
export type CalcSubjectList = components['schemas']['CalcSubjectListDto'];
export type CalcSubject = components['schemas']['CalcSubjectDto'];
export type CalcSubjectPeriod = components['schemas']['CalcSubjectPeriodDto'];
export type CalcSubjectResults = components['schemas']['CalcSubjectResultsDto'];
export type CalcSubjectResult = components['schemas']['CalcSubjectResultDto'];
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
 * Ключі кешу розділу «Зовнішні розрахунки» — під префіксом `['calcSubjects', 'subject', id]`, тож інвалідація
 * `queryKeys.calcSubjects.subject(id)` після синку, прогону чи погодження оновлює й ланцюг, і налаштування.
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
  // ⛔ Без `rangeColumn` у ключі: набір колонок вʼюхи від нього не залежить, а набір тексту в полі стирав би перегляд і підказки.
  preview: (dataSourceId: number, view: string) => ['calcSubjects', 'editor', 'preview', dataSourceId, view] as const,
};

/** `GET …/{id}/stream` — повна конфігурація потоку для редактора. */
export const getCalcSubjectStream = (id: number): Promise<CalcSubjectStream> =>
  apiFetch<CalcSubjectStream>(`/api/v1/calc-subjects/${String(id)}/stream`);

/** `POST …/streams` — новий потік (без коду в клієнті: усе з конфігурації). */
export const createCalcSubjectStream = (body: CalcSubjectStream): Promise<CalcSubjectStream> =>
  apiFetch<CalcSubjectStream>('/api/v1/calc-subjects/streams', { method: 'POST', body: JSON.stringify(body) });

/** `PUT …/{id}/stream` — зміна конфігурації. */
export const updateCalcSubjectStream = (id: number, body: CalcSubjectStream): Promise<CalcSubjectStream> =>
  apiFetch<CalcSubjectStream>(`/api/v1/calc-subjects/${String(id)}/stream`, { method: 'PUT', body: JSON.stringify(body) });

/** `GET …/{id}/pipeline` — кроки ланцюга стану. */
export const getCalcSubjectPipeline = (id: number): Promise<CalcSubjectPipeline> =>
  apiFetch<CalcSubjectPipeline>(`/api/v1/calc-subjects/${String(id)}/pipeline`);

/** `GET …/{id}/sync-state` — стан синку (водяний знак, остання звірка, діапазон). */
export const getCalcSubjectSyncState = (id: number): Promise<CalcSubjectSyncState> =>
  apiFetch<CalcSubjectSyncState>(`/api/v1/calc-subjects/${String(id)}/sync-state`);

/** «Синхронізувати»: 202 з `jobId`; діапазон звірки — з періодів проєктів потоку. */
export const syncCalcSubject = (id: number): Promise<AcceptedJob> => apiEnqueue(`/api/v1/calc-subjects/${String(id)}/sync`);

/** Перші рядки вʼюхи джерела (`Integration.Manage`); `dataSourceId` — з'єднання, `view` — вʼюха. */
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

/** «Перерахувати» / «Порахувати період»: 202 з `jobId` (задача в черзі). */
export const runCalcSubjectPeriod = (id: number, periodKey: number): Promise<AcceptedJob> =>
  apiEnqueue(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/run`);

/** «Погодити»: після цього результати періоду незмінні. */
export const approveCalcSubjectPeriod = (id: number, periodKey: number): Promise<CalcSubjectPeriod> =>
  apiFetch<CalcSubjectPeriod>(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/approve`, { method: 'POST' });

/**
 * «Повернути в роботу» (✎ project-window, етап 4, §7.6): погоджений місяць знову відкритий; причина обов'язкова. Право
 * `Calculation.ReopenSubjectPeriod`; 409 — місяць не має проєкту-власника, вікно проєкту закрите або проєкт в архіві.
 */
export const reopenCalcSubjectPeriod = (id: number, periodKey: number, reason: string): Promise<CalcSubjectPeriod> =>
  apiFetch<CalcSubjectPeriod>(`/api/v1/calc-subjects/${String(id)}/periods/${String(periodKey)}/reopen`, {
    method: 'POST',
    body: JSON.stringify({ reason } satisfies components['schemas']['ReopenCalcSubjectPeriodRequest']),
  });

/**
 * Записи «рік → проєкт-джерело документів» розрахунку (✎ project-window, після етапу 4f): запуск періоду бере документи
 * з проєкту року періоду; року без запису — `409 ECR-CALC-4091`. Читання — `Calculation.View`; `canManage` — чи можна змінювати.
 */
export const getCalcSubjectSourceYears = (id: number): Promise<CalcSubjectSourceYears> =>
  apiFetch<CalcSubjectSourceYears>(`/api/v1/calc-subjects/${String(id)}/source-projects`);

/** Проєкти, які сервер прийме джерелом на рік: видимі, не в архіві, цього року (права — як у зміни потоку). */
export const listCalcSubjectSourceCandidates = (id: number, year: number): Promise<CalcSubjectSourceCandidate[]> =>
  apiFetch<CalcSubjectSourceCandidate[]>(`/api/v1/calc-subjects/${String(id)}/source-projects/${String(year)}/candidates`);

/**
 * Ставить проєкт-джерело на рік (додає запис або заміняє проєкт); причина ОБОВ'ЯЗКОВА (йде в журнал; без неї — 422).
 * 409 — рік має погоджені місяці, проєкт в архіві або запис на рік щойно створив хтось інший.
 */
export const setCalcSubjectSourceYear = (id: number, year: number, projectId: number, reason: string): Promise<CalcSubjectSourceYears> =>
  apiFetch<CalcSubjectSourceYears>(`/api/v1/calc-subjects/${String(id)}/source-projects/${String(year)}`, {
    method: 'PUT',
    body: JSON.stringify({ projectId, reason } satisfies components['schemas']['SetCalcSubjectSourceYearRequest']),
  });

/** Прибирає запис року; причина ОБОВ'ЯЗКОВА (у тілі запиту, йде в журнал). 409 — рік має погоджені місяці. */
export const removeCalcSubjectSourceYear = (id: number, year: number, reason: string): Promise<CalcSubjectSourceYears> =>
  apiFetch<CalcSubjectSourceYears>(`/api/v1/calc-subjects/${String(id)}/source-projects/${String(year)}`, {
    method: 'DELETE',
    body: JSON.stringify({ reason } satisfies components['schemas']['RemoveCalcSubjectSourceYearRequest']),
  });

/** Книга вивантаження. */
export interface CalcSubjectExportFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * Вивантаження «Flaring» у Excel: результати всіх суб'єктів періоду або одного (`rpt.v_FlaringResults`).
 *
 * ⛔ `fetch` → blob, а не посилання: за посиланням браузер показав би відмову (`422`, `403`) сирим JSON.
 */
export async function fetchCalcSubjectExport(periodKey: number, subjectId: number | null): Promise<CalcSubjectExportFile> {
  const params = new URLSearchParams({ periodKey: String(periodKey) });
  if (subjectId !== null) params.set('subjectId', String(subjectId));
  const response = await apiFetchResponse(`/api/v1/calc-subjects/export?${params.toString()}`, { method: 'GET' });
  return { blob: await response.blob(), fileName: fileNameOf(response.headers.get('Content-Disposition')) };
}

/** Ключ періоду РРРРММ із року й місяця (1–12). */
export function periodKeyOf(year: number, month: number): number {
  return year * 100 + month;
}

/** Ключ періоду РРРРММ із дати (місяць пікера). */
export function periodKeyOfDate(date: Date): number {
  return periodKeyOf(date.getFullYear(), date.getMonth() + 1);
}

/** Попередній календарний місяць від `now` — типовий період для «Порахувати період» (звіт за минулий місяць). */
export function previousMonthKey(now: Date = new Date()): number {
  const month = now.getMonth();
  return month === 0 ? periodKeyOf(now.getFullYear() - 1, 12) : periodKeyOf(now.getFullYear(), month);
}
