import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { addDays, siteDateOf, utcMidnight } from '../policyPreviewDates';
import { windowLastDay } from '../windowModel';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 7, порція 2, P8b, §10.5): «Повернути з архіву» — `POST /api/v1/projects/{id}/unarchive`
 * (`Project.Unarchive` + `Project.Manage` із грантом Manage) і стан поставленого нічного повернення (`GET` того ж шляху).
 *
 * ⚠ Типи — прямо зі схеми. Нове вікно сервер приймає ЗМІЩЕННЯМ від кінця року (`windowOffsetDays`); людина обирає
 * ДАТУ — останній день вікна, і зміщення рахується тут тією самою арифметикою, що `YearGraceWindow.For`
 * (останній день = кінець року + зміщення).
 */
export type UnarchiveStateView = Schemas['UnarchiveStateView'];
export type UnarchiveProjectRequest = Schemas['UnarchiveProjectRequest'];
export type UnarchiveProjectResult = Schemas['UnarchiveProjectResult'];

/** Найменше продовження вікна від сьогодні (рішення власника П9) — та сама межа, що в сервера. */
export const MinDaysAhead = 7;

/** Запропонована дата в діалозі (П9: «у діалозі пропонувати +30»). */
export const SuggestedDaysAhead = 30;

/** Найбільше зміщення вікна (`ProjectWindowSettings.MaxOffsetDays`). */
export const MaxOffsetDays = 3660;

/**
 * ✎ restore-retry: скільки нічних спроб повернення робить сервер, перш ніж здатися (`ArchiveRestoreRetry.MaxAttempts`) —
 * для позначки «повторна спроба N з 3».
 */
export const MaxRestoreAttempts = 3;

/** Ключ стану — під префіксом проєкту: перечитування переліку проєктів (`['projects']`) перечитує й його. */
export function unarchiveStateKey(projectId: number): readonly unknown[] {
  return ['projects', projectId, 'unarchive'];
}

/** `GET /api/v1/projects/{id}/unarchive`. */
export function fetchUnarchiveState(projectId: number): Promise<UnarchiveStateView> {
  return apiFetch<UnarchiveStateView>(`/api/v1/projects/${String(projectId)}/unarchive`);
}

/** `POST /api/v1/projects/{id}/unarchive`. */
export function unarchiveProject(projectId: number, request: UnarchiveProjectRequest): Promise<UnarchiveProjectResult> {
  return apiFetch<UnarchiveProjectResult>(`/api/v1/projects/${String(projectId)}/unarchive`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/**
 * ✎ archive-tails: `DELETE /api/v1/projects/{id}/unarchive` — скасувати поставлене нічне повернення (204; права — як у
 * `POST`; 409 `unarchiveNotPending` / `unarchiveCancelTooLate`).
 */
export function cancelUnarchive(projectId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/projects/${String(projectId)}/unarchive`, { method: 'DELETE' });
}

/** Сьогодні датою майданчика (`yyyy-MM-dd`). */
export function siteToday(timeZoneId: string, now: Date = new Date()): string | null {
  return siteDateOf(now.toISOString(), timeZoneId);
}

/**
 * Останній день року проєкту (`yyyy-MM-dd`) з чинного вікна сервера: останній день вікна мінус чинне зміщення.
 * `null` — старіший сервер без полів вікна.
 */
export function projectYearLastDay(project: {
  readonly windowEndsAtUtc?: string | undefined;
  readonly effectiveWindowOffsetDays?: number | undefined;
  readonly timeZoneId: string;
}): string | null {
  const last = windowLastDay(project.windowEndsAtUtc, project.timeZoneId);
  const offset = project.effectiveWindowOffsetDays;
  if (last === null || offset === undefined) return null;

  return addDays(last, -offset);
}

/** Днів від `from` до `to` (обидві `yyyy-MM-dd`); `null` — не дата. */
export function daysBetween(from: string, to: string): number | null {
  const a = utcMidnight(from);
  const b = utcMidnight(to);
  if (a === null || b === null) return null;

  return Math.round((b.getTime() - a.getTime()) / 86_400_000);
}

/**
 * Найраніший дозволений останній день вікна: сьогодні + 7 (П9), але не раніше кінця року (від'ємного зміщення немає).
 * `null` — дат не знаємо.
 */
export function minWindowLastDay(today: string | null, yearLastDay: string | null): string | null {
  if (today === null || yearLastDay === null) return null;
  const min = addDays(today, MinDaysAhead);

  return min < yearLastDay ? yearLastDay : min;
}

/** Що не так з обраним останнім днем вікна — або `null`. */
export type WindowEndProblem = 'unknown' | 'missing' | 'tooEarly' | 'tooLate';

/** Перевірка обраного дня (ті самі межі перевіряє сервер): ≥ сьогодні + 7 і зміщення від 0 до межі. */
export function windowEndProblem(lastDay: string, today: string | null, yearLastDay: string | null): WindowEndProblem | null {
  const min = minWindowLastDay(today, yearLastDay);
  if (min === null || yearLastDay === null) return 'unknown';
  if (lastDay === '' || utcMidnight(lastDay) === null) return 'missing';
  if (lastDay < min) return 'tooEarly';
  const offset = daysBetween(yearLastDay, lastDay);
  if (offset === null || offset > MaxOffsetDays) return 'tooLate';

  return null;
}
