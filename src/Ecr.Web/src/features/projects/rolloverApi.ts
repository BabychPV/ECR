import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 5): типізовані виклики переходу проєкту на наступний рік — стан і дія «Створити чернетку
 * наступного року». Екранів ще немає (§8.5 плану — окремою порцією); права перевіряє сервер.
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type ProjectRolloverView = Schemas['ProjectRolloverView'];
export type ProjectRolloverNeighbour = Schemas['ProjectRolloverNeighbour'];
export type ProjectRolloverStatus = Schemas['ProjectRolloverStatus'];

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
