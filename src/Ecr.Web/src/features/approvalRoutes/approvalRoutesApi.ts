import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ B155 (variant C, 16.11): approval routes of a TEMPLATE (all projects), a project exception for a template, the site's default route,
 * roles for steps and project templates with the effective route.
 *
 * ⚠ Only URLs and methods — the screens (the template's "Approval" tab, the templates block in project settings, the dialog with the
 * warning "N submitted will start from the first step") are a separate client portion.
 *
 * ⛔ A template route step is approved by the step's role OR the built-in general `Approver`
 * (`generalApproverAlsoApproves`). A route change returns submitted sheets to the first step: `preview…` first, then `PUT`.
 */
type Schemas = components['schemas'];

/** A scope route with what is in effect in it. */
export type ScopedApprovalRouteDto = Schemas['ScopedApprovalRouteDto'];

/** Submitted sheets that the change will return to the first step. */
export type ApprovalRouteImpactDto = Schemas['ApprovalRouteImpactDto'];

/** The route replacement response. */
export type ApprovalRouteChangeDto = Schemas['ApprovalRouteChangeDto'];

/** A project template with the effective route. */
export type ProjectTemplateRouteDto = Schemas['ProjectTemplateRouteDto'];

/** A role for a route step. */
export type ApproverRoleDto = Schemas['ApproverRoleDto'];

/** Route scope: a template in all projects, a project exception for a template, or the site's default. */
export type ApprovalRouteScope =
  | { kind: 'template'; templateId: number }
  | { kind: 'projectTemplate'; projectId: number; templateId: number }
  | { kind: 'default' };

/** A scope route. */
export function fetchScopedApprovalRoute(scope: ApprovalRouteScope): Promise<ScopedApprovalRouteDto> {
  switch (scope.kind) {
    case 'template':
      return apiFetch<ScopedApprovalRouteDto>(`/api/v1/templates/${String(scope.templateId)}/approval-route`);
    case 'projectTemplate':
      return apiFetch<ScopedApprovalRouteDto>(
        `/api/v1/projects/${String(scope.projectId)}/templates/${String(scope.templateId)}/approval-route`,
      );
    case 'default':
      return apiFetch<ScopedApprovalRouteDto>('/api/v1/approval-route/default');
  }
}

/** Replaces the scope route; an empty set removes the own route (the inherited one takes effect). */
export function replaceScopedApprovalRoute(
  scope: ApprovalRouteScope,
  roleIds: number[],
): Promise<ApprovalRouteChangeDto> {
  switch (scope.kind) {
    case 'template':
      return apiFetch<ApprovalRouteChangeDto>(`/api/v1/templates/${String(scope.templateId)}/approval-route`, {
        method: 'PUT',
        body: JSON.stringify({ roleIds }),
      });
    case 'projectTemplate':
      return apiFetch<ApprovalRouteChangeDto>(
        `/api/v1/projects/${String(scope.projectId)}/templates/${String(scope.templateId)}/approval-route`,
        { method: 'PUT', body: JSON.stringify({ roleIds }) },
      );
    case 'default':
      return apiFetch<ApprovalRouteChangeDto>('/api/v1/approval-route/default', {
        method: 'PUT',
        body: JSON.stringify({ roleIds }),
      });
  }
}

/**
 * How many submitted sheets the change will return to the first step (before saving). `roleIds` — the proposed set; without it —
 * any change. A set equal to the existing one — 0.
 */
export function previewScopedApprovalRoute(
  scope: ApprovalRouteScope,
  roleIds?: number[],
): Promise<ApprovalRouteImpactDto> {
  switch (scope.kind) {
    case 'template':
      return apiFetch<ApprovalRouteImpactDto>(`/api/v1/templates/${String(scope.templateId)}/approval-route/preview`, {
        method: 'POST',
        body: JSON.stringify({ roleIds: roleIds ?? null }),
      });
    case 'projectTemplate':
      return apiFetch<ApprovalRouteImpactDto>(
        `/api/v1/projects/${String(scope.projectId)}/templates/${String(scope.templateId)}/approval-route/preview`,
        { method: 'POST', body: JSON.stringify({ roleIds: roleIds ?? null }) },
      );
    case 'default':
      return apiFetch<ApprovalRouteImpactDto>('/api/v1/approval-route/default/preview', {
        method: 'POST',
        body: JSON.stringify({ roleIds: roleIds ?? null }),
      });
  }
}

/** Project templates (primary and attached) with the effective route for each. */
export function fetchProjectTemplateRoutes(projectId: number): Promise<ProjectTemplateRouteDto[]> {
  return apiFetch<ProjectTemplateRouteDto[]>(`/api/v1/projects/${String(projectId)}/template-routes`);
}

/** Roles for route steps — also for those without `Security.ManageRoles`. */
export function fetchApproverRoles(): Promise<ApproverRoleDto[]> {
  return apiFetch<ApproverRoleDto[]>('/api/v1/roles/approvers');
}

/** Cache key of a scope route (for invalidation after saving). */
export function approvalRouteKey(scope: ApprovalRouteScope): readonly unknown[] {
  switch (scope.kind) {
    case 'template':
      return ['approval-route', 'template', scope.templateId];
    case 'projectTemplate':
      return ['approval-route', 'project-template', scope.projectId, scope.templateId];
    case 'default':
      return ['approval-route', 'default'];
  }
}
