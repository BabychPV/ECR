import { useEffect, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, Modal, Select, Stack, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { AffectedStepsResponse, ApprovalRouteDto, RoleView } from '@/api/types';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { joinedError } from '@/shared/ui/failedRead';
import { showApiError, showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/**
 * Project approval route (`FR-5.17`).
 *
 * ⛔ The `ApprovalRoute` entity and the `wf.ApprovalStep` table have existed since Stage 3,
 * were covered by EF configuration — and had NO way of being populated:
 * the step list is private, there is no endpoint, the seed creates nothing. Two
 * tables nobody uses — the same class that gave `A7-25`.
 *
 * ⚠ An empty route is legitimate and the most common state: approval is single-stage,
 * as it was. A route can be removed with the same button that created it:
 * otherwise a mistakenly created one would stay forever.
 */
export function ApprovalRouteEditor({
  projectId,
  openerLabel,
  describedBy,
  onSaved,
}: {
  projectId: number;
  /** ✎ 24.11: after saving (the Templates tab re-reads the template routes — the "From the project" source). */
  onSaved?: () => void;
  /** ✎ UAT project-settings: full name of the opener button; without it — "Approval route". */
  openerLabel?: string;
  /** Id of the action description next to the button (`aria-describedby`). */
  describedBy?: string;
}): JSX.Element {
  const queryClient = useQueryClient();
  const [opened, setOpened] = useState(false);
  const [steps, setSteps] = useState<number[]>([]);

  const route = useQuery({
    queryKey: ['approval-route', projectId],
    queryFn: () => apiFetch<ApprovalRouteDto>(`/api/v1/projects/${projectId}/approval-route`),
    enabled: opened,
  });

  const roles = useQuery({
    queryKey: ['roles'],
    queryFn: () => apiFetch<RoleView[]>('/api/v1/roles'),
    enabled: opened,
  });

  // ⚠ The form state is filled with what is ALREADY configured. An empty list on
  // opening would look like "no route", and saving would silently erase the
  // existing route.
  useEffect(() => {
    if (route.data !== undefined) {
      setSteps(route.data.steps.map((step) => step.roleId));
    }
  }, [route.data]);

  const save = useMutation({
    mutationFn: () =>
      apiFetch<AffectedStepsResponse>(`/api/v1/projects/${projectId}/approval-route`, {
        method: 'PUT',
        body: JSON.stringify({ roleIds: steps }),
      }),
    onSuccess: async (result) => {
      await queryClient.invalidateQueries({ queryKey: ['approval-route', projectId] });
      onSaved?.();
      setOpened(false);
      showDone(
        result.steps === 0 ? t('workflow.routeCleared') : t('workflow.routeSaved', { count: result.steps }),
      );
    },

    // ⚠ Two identical roles in a row and a non-existent role arrive as an explanation, not as
    // "could not save": both errors are fixable right here.
    onError: showApiError,
  });

  const roleName = (roleId: number): string =>
    (roles.data ?? []).find((r) => r.id === roleId)?.code ?? String(roleId);

  const options = (roles.data ?? []).map((r) => ({ value: String(r.id), label: r.code }));

  return (
    <>
      <Button variant="default" onClick={() => setOpened(true)} aria-describedby={describedBy}>
        {openerLabel ?? t('workflow.route')}
      </Button>

      <Modal opened={opened} onClose={() => setOpened(false)} title={t('workflow.route')} size="lg">
        <Alert color="gray" title={t('workflow.routeHint')}>
          {t('workflow.routeEmptyHint')}
        </Alert>

        {/*
         * ⛔ A failed route or roles request used to look EXACTLY like
         * an empty route: both — an empty `Stack` with the same text
         * "no steps", and there was nowhere to get the reason from (`Q-254`, the same
         * defect class as `A7-04`). `AsyncBoundary` draws the error separately.
         */}
        <AsyncBoundary<ApprovalRouteDto>
          isPending={opened && (route.isPending || roles.isPending)}
          error={joinedError(route, roles)}
          data={opened ? route.data : undefined}
          isEmpty={() => steps.length === 0}
          emptyTitle={t('workflow.routeNone')}
          onRetry={() => {
            void route.refetch();
            void roles.refetch();
          }}
        >
          {() => (
            <Stack gap="xs" mt="md">
              {steps.map((roleId, index) => (
                // The step order IS the route, so the key is the position: the same
                // role may legitimately stand on two different steps.
                <Group key={`${index}:${roleId}`} gap="xs">
                  <Badge variant="light">{index + 1}</Badge>
                  <Text style={{ flex: 1 }}>{roleName(roleId)}</Text>
                  <Button
                    size="xs"
                    variant="subtle"
                    color="statusError"
                    onClick={() => setSteps(steps.filter((_, i) => i !== index))}
                  >
                    {t('common.delete')}
                  </Button>
                </Group>
              ))}
            </Stack>
          )}
        </AsyncBoundary>

        <Select
          mt="md"
          label={t('workflow.routeAddStep')}
          description={t('workflow.routeAddStepHint')}
          data={options}
          value={null}
          onChange={(value) => {
            if (value !== null) {
              setSteps([...steps, Number(value)]);
            }
          }}
          searchable
        />

        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setOpened(false)}>
            {t('common.cancel')}
          </Button>
          {/* ⛔ Blocked until `route` has confirmed exactly the current
              route: PUT here is a full replacement (an empty `roleIds` removes
              the whole route), and a failed request leaves `steps` empty — without
              this, saving would silently erase the existing route after
              an ordinary network failure. */}
          <Button
            loading={save.isPending}
            disabled={route.isPending || Boolean(route.error)}
            onClick={() => {
              // ⛔ B145b: a closing dialog (still ~200 ms in the DOM) and a request in flight do not save
              // a second time — probe: a second click sent a second `PUT` (a full route replacement) with the same body.
              if (!opened || save.isPending) return;

              save.mutate();
            }}
          >
            {t('common.save')}
          </Button>
        </Group>
      </Modal>
    </>
  );
}
