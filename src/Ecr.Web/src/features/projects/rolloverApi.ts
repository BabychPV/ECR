import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { hasText, t } from '@/shared/i18n';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 5): типізовані виклики переходу проєкту на наступний рік — стан і дія «Створити чернетку
 * наступного року». Екрани — `NextYearPanel` (Lifecycle) і `ProjectRolloverSection` (General); права перевіряє сервер.
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type ProjectRolloverView = Schemas['ProjectRolloverView'];
export type ProjectRolloverNeighbour = Schemas['ProjectRolloverNeighbour'];
export type ProjectRolloverStatus = Schemas['ProjectRolloverStatus'];
export type ProjectRolloverCopySummary = Schemas['ProjectRolloverCopySummary'];

/**
 * ✎ §8.5: ключ стану переходу року проєкту — ПОЗА префіксом `['projects']` (сторож `projectsQueryKey.guard`). Екрани
 * інвалідують його самі після активації, створення наступника й зміни налаштувань.
 */
export const projectRolloverKey = (projectId: number): readonly ['project-rollover', number] => ['project-rollover', projectId];

/**
 * ✎ 15.12: пояснення рядка переходу (що не перенесено, чому не створено) мовою інтерфейсу — за `messageKey` з
 * параметрами; старий рядок без ключа (записаний до 15.12) або ключ, якого ще немає в каталозі, — запасний `message`.
 */
export function rolloverMessageText(
  view: Pick<ProjectRolloverView, 'message' | 'messageKey' | 'messageParams'>,
): string | null {
  if (view.messageKey === null || view.messageKey === undefined || view.messageKey === '' || !hasText(view.messageKey)) {
    return view.message ?? null;
  }
  return t(view.messageKey, view.messageParams ?? undefined);
}

/** Ключ системних налаштувань переходу року. */
export const projectRolloverDefaultsKey = ['project-rollover-defaults'] as const;

/**
 * `GET /api/v1/projects/{id}/rollover` — попередній і наступний рік, стан переходу, пропонований код, чи можна
 * створити чернетку (`Project.Manage` і грант Manage на проєкт).
 */
export function fetchProjectRollover(projectId: number): Promise<ProjectRolloverView> {
  return apiFetch<ProjectRolloverView>(`/api/v1/projects/${String(projectId)}/rollover`);
}

/**
 * `POST /api/v1/projects/{id}/rollover` — створити проєкт наступного року чернеткою. `code` не передано — код за
 * правилом (рік у коді замінюється, інакше суфікс `_РРРР`). Наступник уже є, код зайнятий, проєкт не на один
 * календарний рік — 409 (`rolloverSuccessorExists`, `rolloverCodeTaken`, `rolloverNotSingleYear`); код не за правилом —
 * 422 `rolloverCodeInvalid`.
 */
export function createNextYearProject(projectId: number, code?: string | null): Promise<ProjectRolloverView> {
  return apiFetch<ProjectRolloverView>(`/api/v1/projects/${String(projectId)}/rollover`, {
    method: 'POST',
    body: JSON.stringify({ code: code ?? null } satisfies Schemas['CreateNextYearProjectRequest']),
  });
}

export type ProjectRolloverSettingsView = Schemas['ProjectRolloverSettingsView'];

/**
 * ✎ етап 5b. `PUT /api/v1/projects/{id}/rollover/settings` — налаштування переходу року на проєкті: чи створювати
 * чернетку саму і за скільки днів до кінця року. `null` — «як у системі». Число поза межами — 422
 * `rolloverDaysOutOfRange`.
 */
export function saveProjectRolloverSettings(
  projectId: number,
  settings: { enabled: boolean | null; leadDays: number | null },
): Promise<ProjectRolloverView> {
  return apiFetch<ProjectRolloverView>(`/api/v1/projects/${String(projectId)}/rollover/settings`, {
    method: 'PUT',
    body: JSON.stringify(settings satisfies Schemas['SaveProjectRolloverSettingsRequest']),
  });
}

/**
 * `GET /api/v1/settings/project-rollover` — системні типові переходу року: перемикач завдання, N (днів до кінця року)
 * і K (днів до 1 січня для нагадування), з межами. Право — глобальне `Project.Manage`.
 */
export function fetchProjectRolloverSettings(): Promise<ProjectRolloverSettingsView> {
  return apiFetch<ProjectRolloverSettingsView>('/api/v1/settings/project-rollover');
}

/** `PUT /api/v1/settings/project-rollover` — зберегти системні типові переходу року. */
export function saveProjectRolloverDefaults(
  settings: Schemas['SaveProjectRolloverDefaultsRequest'],
): Promise<ProjectRolloverSettingsView> {
  return apiFetch<ProjectRolloverSettingsView>('/api/v1/settings/project-rollover', {
    method: 'PUT',
    body: JSON.stringify(settings),
  });
}
