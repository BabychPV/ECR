import type { QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { projectTemplateRoutesKey } from '@/features/approvalRoutes/approvalRouteModel';

/**
 * ✎ B74 P4 (D-576, human decision 13.11): templates of a "year · object" project — the consumer of
 * `GET|POST /api/v1/projects/{id}/templates` and `DELETE /api/v1/projects/{id}/templates/{templateId}`.
 *
 * ⚠ The type comes straight from the schema: `api/types.ts` is a shared file.
 */
export type ProjectTemplateDto = components['schemas']['ProjectTemplateDto'];

/**
 * Key of the project template list. The prefix `['projects', id]` is the same as in the `document-template` of the document
 * wizard: attaching or detaching re-reads both with one `invalidateQueries`.
 */
export function projectTemplatesKey(projectId: number): readonly unknown[] {
  return ['projects', projectId, 'templates'];
}

/** `GET /api/v1/projects/{id}/templates` — the primary template and the attached ones. */
export async function fetchProjectTemplates(projectId: number): Promise<ProjectTemplateDto[]> {
  const rows = await apiFetch<ProjectTemplateDto[] | null>(`/api/v1/projects/${String(projectId)}/templates`);

  // ⚠ An empty body (`204`, proxy) — an empty list, not a render crash on `.map`.
  return Array.isArray(rows) ? rows : [];
}

/** `POST /api/v1/projects/{id}/templates` — attach a template version. */
export function attachProjectTemplate(projectId: number, templateVersionId: number): Promise<ProjectTemplateDto> {
  return apiFetch<ProjectTemplateDto>(`/api/v1/projects/${String(projectId)}/templates`, {
    method: 'POST',
    body: JSON.stringify({ templateVersionId }),
  });
}

/** `DELETE /api/v1/projects/{id}/templates/{templateId}` — detach a template (without documents, not the primary). */
export function detachProjectTemplate(projectId: number, templateId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/projects/${String(projectId)}/templates/${String(templateId)}`, { method: 'DELETE' });
}

/**
 * What to re-read after a change of the template set: everything under `['projects', id]` (the template list, the new document's composition
 * by template) and "Templates — approval" (B155) — there is a row per project template.
 */
export async function invalidateProjectTemplates(client: QueryClient, projectId: number): Promise<void> {
  await Promise.all([
    client.invalidateQueries({ queryKey: ['projects', projectId] }),
    client.invalidateQueries({ queryKey: projectTemplateRoutesKey(projectId) }),
  ]);
}
