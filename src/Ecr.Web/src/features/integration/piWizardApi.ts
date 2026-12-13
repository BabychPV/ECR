import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Пробне читання по місяцях (майстер «Add PI data», крок 4). */
export type PiDryRunRequest = components['schemas']['SourceDryRunRequest'];
export type PiDryRun = components['schemas']['SourceDryRunDto'];
export type PiDryRunMonth = components['schemas']['SourceDryRunMonthDto'];
/** Поля потоку розрахунку з ролей колонок сутності (призначення A). */
export type PiStreamFromRoles = components['schemas']['SourceStreamFromRolesDto'];
export type CalcSubjectStream = components['schemas']['CalcSubjectStreamDto'];

/*
 * ✎ integ-pi-source-wizard (lanes 4–5): контракт для клієнтської ланки майстра (екрани 4 і 7 макета 11.12).
 * ⛔ Адреси записані повністю — сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі` шукає літерал `/api/v1/…`
 * разом із методом поруч (той самий прийом, що `piObjectsApi.ts`).
 */

/**
 * Пробне читання сутності по місяцях (`yyyy-MM`, не більше 12): подій, суми колонок ролі Value, незіставлені значення
 * колонок ролі Dimension (для колонок зі словником у запиті). Місяць — за Start у поясі майданчика. Нічого не зберігає.
 */
export function dryRunPiSource(sourceEntityId: number, request: PiDryRunRequest): Promise<PiDryRun> {
  return apiFetch<PiDryRun>(`/api/v1/sources/${sourceEntityId}/dry-run`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** Поля потоку з ролей сутності (Key → ID події й ключ, Start → діапазон і дата, ChangedAt → водяний знак). Без запису. */
export function fetchPiStreamFromRoles(sourceEntityId: number): Promise<PiStreamFromRoles> {
  return apiFetch<PiStreamFromRoles>(`/api/v1/sources/${sourceEntityId}/stream-config`);
}

/**
 * ✎ integ-pi-wizard-inline-create: «+ New stream» на кроці 3 — той самий `POST …/streams`, що й редактор потоків.
 * ⚠ Тут, а не імпорт з `features/calcSubjects/api`: інакше спільний модуль виносився окремим чанком у статичний граф
 * маршруту ExternalCalculationsPage (бюджет D-132).
 */
export function createPiStream(body: CalcSubjectStream): Promise<CalcSubjectStream> {
  return apiFetch<CalcSubjectStream>('/api/v1/calc-subjects/streams', { method: 'POST', body: JSON.stringify(body) });
}

/** «Add input from PI»: сутність стає входом потоку; решта конфігурації потоку без змін. */
export function addPiInputToStream(calcSubjectId: number, sourceEntityId: number): Promise<CalcSubjectStream> {
  return apiFetch<CalcSubjectStream>(`/api/v1/calc-subjects/${calcSubjectId}/inputs`, {
    method: 'POST',
    body: JSON.stringify({ sourceEntityId }),
  });
}
