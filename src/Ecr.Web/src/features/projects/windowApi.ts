import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 2): типізовані виклики дій над вікном проєкту, правилом шаблону в проєкті, власником і
 * системним типовим. Екранів ще немає (§5.3 плану — окремою порцією); права перевіряє сервер.
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type ProjectWindowPreview = Schemas['ProjectWindowPreview'];
export type ProjectWindowChangeResult = Schemas['ProjectWindowChangeResult'];
export type ProjectOwnerView = Schemas['ProjectOwnerView'];
export type SetProjectTemplateRuleRequest = Schemas['SetProjectTemplateRuleRequest'];
export type ProjectWindowSettingsView = Schemas['ProjectWindowSettingsView'];
export type ProjectWindowSettingsInput = Schemas['ProjectWindowSettingsInput'];
export type SaveProjectWindowSettingsRequest = Schemas['SaveProjectWindowSettingsRequest'];
export type ProjectWindowSettingsPreview = Schemas['ProjectWindowSettingsPreview'];

/** `POST /api/v1/projects/{id}/window/preview` — наслідки зміни вікна; `null` — «як у системі». Нічого не змінює. */
export function previewProjectWindow(projectId: number, offsetDays: number | null): Promise<ProjectWindowPreview> {
  return apiFetch<ProjectWindowPreview>(`/api/v1/projects/${String(projectId)}/window/preview`, {
    method: 'POST',
    body: JSON.stringify({ offsetDays } satisfies Schemas['ProjectWindowPreviewRequest']),
  });
}

/** `PUT /api/v1/projects/{id}/window` — зміна вікна проєкту з причиною (`Project.Manage` і грант Manage). */
export function changeProjectWindow(
  projectId: number,
  offsetDays: number | null,
  reason: string,
): Promise<ProjectWindowChangeResult> {
  return apiFetch<ProjectWindowChangeResult>(`/api/v1/projects/${String(projectId)}/window`, {
    method: 'PUT',
    body: JSON.stringify({ offsetDays, reason } satisfies Schemas['ChangeProjectWindowRequest']),
  });
}

/** `PUT /api/v1/projects/{id}/templates/{projectTemplateId}/rule` — правило шаблону в проєкті. */
export function setProjectTemplateRule(
  projectId: number,
  projectTemplateId: number,
  rule: SetProjectTemplateRuleRequest,
): Promise<Schemas['ProjectTemplateDto']> {
  return apiFetch<Schemas['ProjectTemplateDto']>(
    `/api/v1/projects/${String(projectId)}/templates/${String(projectTemplateId)}/rule`,
    { method: 'PUT', body: JSON.stringify(rule) },
  );
}

/** `PUT /api/v1/projects/{id}/owner` — власник проєкту; `null` — зняти. */
export function setProjectOwner(projectId: number, userId: number | null): Promise<ProjectOwnerView> {
  return apiFetch<ProjectOwnerView>(`/api/v1/projects/${String(projectId)}/owner`, {
    method: 'PUT',
    body: JSON.stringify({ userId } satisfies Schemas['SetProjectOwnerRequest']),
  });
}

/** `GET /api/v1/settings/project-window` — системне типове зміщення й перемикач автоповернення (глобальне `Project.Manage`). */
export function fetchProjectWindowSettings(): Promise<ProjectWindowSettingsView> {
  return apiFetch<ProjectWindowSettingsView>('/api/v1/settings/project-window');
}

/**
 * `POST /api/v1/settings/project-window/preview` — які проєкти зсунуться, які буде зафіксовано і які шаблони блокують
 * зміну (`blocking`). Нічого не змінює.
 */
export function previewProjectWindowSettings(input: ProjectWindowSettingsInput): Promise<ProjectWindowSettingsPreview> {
  return apiFetch<ProjectWindowSettingsPreview>('/api/v1/settings/project-window/preview', {
    method: 'POST',
    body: JSON.stringify(input),
  });
}

/**
 * `PUT /api/v1/settings/project-window` — зберегти системне типове (і, якщо передано, перемикач) з причиною. Шаблон,
 * ширший за нове вікно свого проєкту, — 409 `err.ECR-PRD-0409.templateWindowWider`.
 */
export function saveProjectWindowSettings(
  input: SaveProjectWindowSettingsRequest,
): Promise<ProjectWindowSettingsPreview> {
  return apiFetch<ProjectWindowSettingsPreview>('/api/v1/settings/project-window', {
    method: 'PUT',
    body: JSON.stringify(input),
  });
}
