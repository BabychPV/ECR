import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (stage 4, decision 13.12): strict PI stream rules on a project — "one stream — one object". Rights
 * (`Project.Manage` and the Manage grant) are checked by the server.
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of responses here.
 */
export type StreamEnforcement = Schemas['StreamEnforcement'];
export type ProjectStreamEnforcementPreview = Schemas['ProjectStreamEnforcementPreview'];
export type ProjectStreamEnforcementViolation = Schemas['ProjectStreamEnforcementViolation'];
export type ProjectStreamEnforcementView = Schemas['ProjectStreamEnforcementView'];

/**
 * `POST /api/v1/projects/{id}/stream-enforcement/preview` — the effective level and violations (the project's streams also bound to a
 * project with overlapping dates or in another time zone). Changes nothing.
 */
export function previewStreamEnforcement(projectId: number): Promise<ProjectStreamEnforcementPreview> {
  return apiFetch<ProjectStreamEnforcementPreview>(`/api/v1/projects/${String(projectId)}/stream-enforcement/preview`, {
    method: 'POST',
  });
}

/**
 * `PUT /api/v1/projects/{id}/stream-enforcement` — enable (`Enforced`) or disable (`Legacy`) strict rules with a reason.
 * Enabling with violations — 409 `err.ECR-PRD-0409.streamEnforcementViolations`.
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
