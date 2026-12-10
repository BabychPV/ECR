import { apiEnqueue, apiFetch, apiFetchResponse, type AcceptedJob } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/features/audit/fileName';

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
