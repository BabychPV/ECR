import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (stage 2): typed calls for actions on the project window, the template rule in the project, the owner and
 * the system default. There are no screens yet (§5.3 of the plan — a separate portion); rights are checked by the server.
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of responses here.
 */
export type ProjectWindowPreview = Schemas['ProjectWindowPreview'];
export type ProjectWindowChangeResult = Schemas['ProjectWindowChangeResult'];
export type ProjectOwnerView = Schemas['ProjectOwnerView'];
export type SetProjectTemplateRuleRequest = Schemas['SetProjectTemplateRuleRequest'];
export type ProjectWindowSettingsView = Schemas['ProjectWindowSettingsView'];
export type ProjectWindowSettingsInput = Schemas['ProjectWindowSettingsInput'];
export type SaveProjectWindowSettingsRequest = Schemas['SaveProjectWindowSettingsRequest'];
export type ProjectWindowSettingsPreview = Schemas['ProjectWindowSettingsPreview'];

/** `POST /api/v1/projects/{id}/window/preview` — consequences of a window change; `null` — "as in the system". Changes nothing. */
export function previewProjectWindow(projectId: number, offsetDays: number | null): Promise<ProjectWindowPreview> {
  return apiFetch<ProjectWindowPreview>(`/api/v1/projects/${String(projectId)}/window/preview`, {
    method: 'POST',
    body: JSON.stringify({ offsetDays } satisfies Schemas['ProjectWindowPreviewRequest']),
  });
}

/** `PUT /api/v1/projects/{id}/window` — change the project window with a reason (`Project.Manage` and the Manage grant). */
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

/** `PUT /api/v1/projects/{id}/templates/{projectTemplateId}/rule` — the template rule in the project. */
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

/** `PUT /api/v1/projects/{id}/owner` — the project owner; `null` — remove. */
export function setProjectOwner(projectId: number, userId: number | null): Promise<ProjectOwnerView> {
  return apiFetch<ProjectOwnerView>(`/api/v1/projects/${String(projectId)}/owner`, {
    method: 'PUT',
    body: JSON.stringify({ userId } satisfies Schemas['SetProjectOwnerRequest']),
  });
}

/** `GET /api/v1/settings/project-window` — the system default offset and the auto-return switch (global `Project.Manage`). */
export function fetchProjectWindowSettings(): Promise<ProjectWindowSettingsView> {
  return apiFetch<ProjectWindowSettingsView>('/api/v1/settings/project-window');
}

/**
 * `POST /api/v1/settings/project-window/preview` — which projects will shift, which will be pinned and which templates block
 * the change (`blocking`). Changes nothing.
 */
export function previewProjectWindowSettings(input: ProjectWindowSettingsInput): Promise<ProjectWindowSettingsPreview> {
  return apiFetch<ProjectWindowSettingsPreview>('/api/v1/settings/project-window/preview', {
    method: 'POST',
    body: JSON.stringify(input),
  });
}

/**
 * `PUT /api/v1/settings/project-window` — save the system default (and, if passed, the switch) with a reason. A template
 * wider than the new window of its project — 409 `err.ECR-PRD-0409.templateWindowWider`.
 */
export function saveProjectWindowSettings(
  input: SaveProjectWindowSettingsRequest,
): Promise<ProjectWindowSettingsPreview> {
  return apiFetch<ProjectWindowSettingsPreview>('/api/v1/settings/project-window', {
    method: 'PUT',
    body: JSON.stringify(input),
  });
}
