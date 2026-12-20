import type { QueryClient } from '@tanstack/react-query';
import { localized } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import type { ApproverRoleDto, ScopedApprovalRouteDto } from './approvalRoutesApi';

/**
 * ✎ B155 (variant C): client-side rules for scope route steps, cache keys and role names.
 *
 * ⚠ The server checks both step rules itself (`422 ECR-DOC-0422` `approvalRouteTooLong` /
 * `approvalRouteConsecutiveRole`). They are here so that a person does not build a route that would be rejected anyway, and so that the
 * preliminary restart count (`preview`) is not computed for an impossible set.
 */
export const MaxApprovalSteps = 20;

/** Why the step set cannot be saved; `null` — it can. */
export type StepsProblem = 'tooLong' | 'consecutiveRole' | null;

/** Check of the whole set: length and the same role twice in a row (deleting a step can create that too). */
export function stepsProblem(roleIds: readonly number[]): StepsProblem {
  if (roleIds.length > MaxApprovalSteps) return 'tooLong';

  for (let index = 1; index < roleIds.length; index += 1) {
    if (roleIds[index] === roleIds[index - 1]) return 'consecutiveRole';
  }

  return null;
}

/** Whether a step with this role can be appended at the end. */
export function appendProblem(roleIds: readonly number[], roleId: number): StepsProblem {
  return stepsProblem([...roleIds, roleId]);
}

/**
 * The scope route response in a safe shape. ⚠ The route section is a neighbour on other people's pages (template card,
 * security, project settings): a response of the wrong shape (another server version, proxy, stub) renders "no route,
 * read-only" rather than bringing down the whole page with `undefined.map`.
 */
export function normalizeRoute(raw: unknown): ScopedApprovalRouteDto {
  const value = (typeof raw === 'object' && raw !== null && !Array.isArray(raw) ? raw : {}) as Partial<ScopedApprovalRouteDto>;
  const steps = Array.isArray(value.steps) ? value.steps : [];

  return {
    projectId: typeof value.projectId === 'number' ? value.projectId : null,
    templateId: typeof value.templateId === 'number' ? value.templateId : null,
    hasRoute: value.hasRoute === true,
    steps,
    effectiveSource: typeof value.effectiveSource === 'string' ? value.effectiveSource : 'none',
    effectiveSteps: Array.isArray(value.effectiveSteps) ? value.effectiveSteps : steps,
    generalApproverAlsoApproves: value.generalApproverAlsoApproves === true,
    generalApproverRoleId: typeof value.generalApproverRoleId === 'number' ? value.generalApproverRoleId : null,
    canEdit: value.canEdit === true,
    workflowModeNone: value.workflowModeNone === true,
  };
}

/** A list in a safe shape: not an array — empty; elements — objects only. */
export function normalizeList<T>(raw: unknown): T[] {
  return Array.isArray(raw) ? (raw.filter((item) => typeof item === 'object' && item !== null) as T[]) : [];
}

/** Roles for steps. Under `['roles']`: a role change on the security page (invalidating `['roles']`) refreshes this list too. */
export const approverRolesKey = ['roles', 'approvers'] as const;

/** Project templates with the effective route. Under `['approval-route']`: saving any scope refreshes them too. */
export function projectTemplateRoutesKey(projectId: number): readonly unknown[] {
  return ['approval-route', 'project-templates', projectId];
}

/**
 * Catalog key for the route source (`effectiveSource`); an unknown value — "no route", not a raw string.
 * ⚠ Keys are literals: the `EndpointCoverageTests` guard (a key via a variable) must see which strings reach `t`.
 */
export function sourceLabel(source: string): string {
  switch (source) {
    case 'own':
      return t('approvalRoutes.source.own');
    case 'template':
      return t('approvalRoutes.source.template');
    case 'project':
      return t('approvalRoutes.source.project');
    case 'default':
      return t('approvalRoutes.source.default');
    default:
      return t('approvalRoutes.source.none');
  }
}

/** Role name: the localized name, otherwise the code; a mark for the general `Approver`. */
export function roleLabel(role: ApproverRoleDto): string {
  const name = localized(role.nameL10n);
  const base = name.length > 0 ? name : role.code;

  return role.isGeneralApprover ? t('approvalRoutes.generalApproverOption', { role: base }) : base;
}

/**
 * The name of a step's role by id. Roles may not arrive (a reader with only `Template.View` has no right to
 * `GET /roles/approvers`) — then "Role #id", not an empty place.
 */
export function roleNameOf(roles: readonly ApproverRoleDto[] | undefined, roleId: number): string {
  const role = roles?.find((candidate) => candidate.id === roleId);

  return role === undefined ? t('approvalRoutes.roleId', { id: roleId }) : roleLabel(role);
}

/**
 * What to refetch after a route change: all scope and project template routes (`['approval-route']`, and the project
 * route of `ApprovalRouteEditor` is under it too), the approval queue and returned items (sheets restarted from the first step),
 * the document summary (the sheet's step state).
 */
export async function invalidateAfterRouteChange(client: QueryClient): Promise<void> {
  await client.invalidateQueries({ queryKey: ['approval-route'] });
  void client.invalidateQueries({ queryKey: ['approval-queue'] });
  void client.invalidateQueries({ queryKey: ['returned-sheets'] });
  void client.invalidateQueries({ queryKey: ['document'] });
}
