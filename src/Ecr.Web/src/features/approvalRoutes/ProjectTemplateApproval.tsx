import { useId, useState, type JSX, type ReactNode } from 'react';
import { Button, Group, Stack, Text, VisuallyHidden } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { ApprovalRouteDto } from '@/api/types';
import { ApprovalRouteEditor } from '@/features/projects/ApprovalRouteEditor';
import type { ProjectTemplateExtension } from '@/features/projects/ProjectTemplatesSection';
import { t } from '@/shared/i18n';
import { fetchApproverRoles, fetchProjectTemplateRoutes, type ApproverRoleDto, type ProjectTemplateRouteDto } from './approvalRoutesApi';
import { approverRolesKey, normalizeList, projectTemplateRoutesKey, roleNameOf, sourceLabel } from './approvalRouteModel';
import { ScopedApprovalRouteEditor } from './ScopedApprovalRouteEditor';

/** Route steps as role names joined with "→"; empty — `null`. */
function stepsText(roles: readonly ApproverRoleDto[] | undefined, steps: ReadonlyArray<{ roleId: number }>): string | null {
  return steps.length === 0 ? null : steps.map((step) => roleNameOf(roles, step.roleId)).join(' → ');
}

/**
 * ✎ 24.11 (human decision "One table of templates"): approval on the project's Templates tab — without a second table.
 *
 * - `toolbar` — the row "Approval route for all templates: <steps> [Edit approval route…]" (the PROJECT route,
 *   `GET /projects/{id}/approval-route`, the same cache key as in the `ApprovalRouteEditor` dialog);
 * - `extension` — the "Approval" column (the source of the effective route and its steps from `GET /projects/{id}/template-routes`),
 *   the "Edit exception" action and the project × template exception editor under the row (B155, variant C).
 *
 * ⚠ The server is unchanged: both requests already exist; matching to a templates table row is by `templateId`. A template
 * that is not yet in the routes response (just attached, refetch in flight) shows an empty cell rather than
 * someone else's route.
 *
 * ⛔ Only for `Project.Manage` + the Manage grant (as with the earlier "Approval route" and "Templates: approval" sections):
 * `enabled=false` — reads nothing and returns no extension.
 */
export function useProjectTemplateApproval(
  projectId: number,
  enabled: boolean,
): { readonly toolbar: ReactNode; readonly extension: ProjectTemplateExtension | undefined } {
  const queryClient = useQueryClient();
  const [open, setOpen] = useState<number | null>(null);
  const routeDescriptionId = useId();

  const routes = useQuery({
    queryKey: projectTemplateRoutesKey(projectId),
    queryFn: async () =>
      normalizeList<ProjectTemplateRouteDto>(await fetchProjectTemplateRoutes(projectId)).map((row) => ({
        ...row,
        effectiveSteps: Array.isArray(row.effectiveSteps) ? row.effectiveSteps : [],
      })),
    enabled,
  });
  const roles = useQuery({
    queryKey: approverRolesKey,
    queryFn: async () => normalizeList<ApproverRoleDto>(await fetchApproverRoles()),
    enabled,
  });
  // The same key and URL as in `ApprovalRouteEditor`: saving there refetches this row too.
  const projectRoute = useQuery({
    queryKey: ['approval-route', projectId],
    queryFn: () => apiFetch<ApprovalRouteDto>(`/api/v1/projects/${String(projectId)}/approval-route`),
    enabled,
  });

  if (!enabled) return { toolbar: null, extension: undefined };

  const routeOf = (templateId: number): ProjectTemplateRouteDto | undefined =>
    routes.data?.find((candidate) => candidate.templateId === templateId);

  const rawSteps: unknown = projectRoute.data?.steps;
  const projectSteps = Array.isArray(rawSteps) ? (rawSteps as ApprovalRouteDto['steps']) : [];
  const toolbar = (
    <Group gap="sm" wrap="wrap" align="center" data-project-route="">
      <Text size="sm">
        {t('projects.templates.routeForAll')}{' '}
        <Text span fw={600} data-project-route-steps="">
          {projectRoute.isSuccess ? (stepsText(roles.data, projectSteps) ?? t('workflow.routeNone')) : '…'}
        </Text>
      </Text>
      {/* The action description is for the screen reader (`aria-describedby`), as in `SettingsAction`; on screen the row already says it is a route. */}
      <VisuallyHidden id={routeDescriptionId}>{t('projectSettings.routeActionDesc')}</VisuallyHidden>
      <ApprovalRouteEditor
        projectId={projectId}
        openerLabel={t('projectSettings.routeAction')}
        describedBy={routeDescriptionId}
        // The project route is the source of "From the project" in the column: after saving, refetch it as well.
        onSaved={() => void queryClient.invalidateQueries({ queryKey: projectTemplateRoutesKey(projectId) })}
      />
    </Group>
  );

  const extension: ProjectTemplateExtension = {
    header: t('projects.templates.approval'),
    cell: (row) => {
      const route = routeOf(row.templateId);
      if (route === undefined) return null;
      const steps = stepsText(roles.data, route.effectiveSteps);

      return (
        <Stack gap="xs" data-template-route-source={route.effectiveSource}>
          <Text size="sm" data-testid="project-template-route-source">
            {sourceLabel(route.effectiveSource)}
          </Text>
          {steps !== null && (
            <Text size="xs" c="dimmed">
              {steps}
            </Text>
          )}
          {route.generalApproverAlsoApproves && (
            <Text size="xs" c="dimmed">
              {t('approvalRoutes.generalApproverHint')}
            </Text>
          )}
          {route.workflowModeNone && (
            <Text size="xs" c="dimmed">
              {t('approvalRoutes.workflowModeNone')}
            </Text>
          )}
        </Stack>
      );
    },
    action: (row) => {
      const expanded = open === row.templateId;

      return (
        <Button
          size="xs"
          variant="default"
          aria-expanded={expanded}
          aria-label={t('approvalRoutes.editExceptionFor', { template: row.templateCode })}
          onClick={() => setOpen(expanded ? null : row.templateId)}
        >
          {t('approvalRoutes.editException')}
        </Button>
      );
    },
    expansion: (row): JSX.Element | null =>
      open === row.templateId ? (
        <ScopedApprovalRouteEditor
          scope={{ kind: 'projectTemplate', projectId, templateId: row.templateId }}
          onSaved={() => setOpen(null)}
        />
      ) : null,
  };

  return { toolbar, extension };
}
