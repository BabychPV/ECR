import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 4, рішення 13.12): суворі правила потоків PI на проєкті — «один потік — один об'єкт». Права
 * (`Project.Manage` і грант Manage) перевіряє сервер.
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type StreamEnforcement = Schemas['StreamEnforcement'];
export type ProjectStreamEnforcementPreview = Schemas['ProjectStreamEnforcementPreview'];
export type ProjectStreamEnforcementViolation = Schemas['ProjectStreamEnforcementViolation'];
export type ProjectStreamEnforcementView = Schemas['ProjectStreamEnforcementView'];

/**
 * `POST /api/v1/projects/{id}/stream-enforcement/preview` — чинний рівень і порушення (потоки проєкту, прив'язані ще й до
 * проєкту з перетином дат чи в іншому поясі). Нічого не змінює.
 */
export function previewStreamEnforcement(projectId: number): Promise<ProjectStreamEnforcementPreview> {
  return apiFetch<ProjectStreamEnforcementPreview>(`/api/v1/projects/${String(projectId)}/stream-enforcement/preview`, {
    method: 'POST',
  });
}

/**
 * `PUT /api/v1/projects/{id}/stream-enforcement` — увімкнути (`Enforced`) чи вимкнути (`Legacy`) суворі правила з причиною.
 * Увімкнення з порушеннями — 409 `err.ECR-PRD-0409.streamEnforcementViolations`.
 */
export function changeStreamEnforcement(
  projectId: number,
  level: StreamEnforcement,
  reason: string,
): Promise<ProjectStreamEnforcementView> {
  return apiFetch<ProjectStreamEnforcementView>(`/api/v1/projects/${String(projectId)}/stream-enforcement`, {
    method: 'PUT',
    body: JSON.stringify({ level, reason } satisfies Schemas['ChangeStreamEnforcementRequest']),
  });
}
