import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { showApiError, showDone } from '@/shared/ui/notify';

type Orphans = components['schemas']['OrphanedEditAssignmentsDto'];
type ReassignResult = components['schemas']['OrphanedReassignResultDto'];

const OrphansKey = ['health', 'orphaned-edit-assignments'] as const;

/**
 * ✎ access-gaps AC-19: delegations whose issuer is disabled — under R7 they do not apply, and assignees silently lose access.
 * "System health" shows their count and gives the administrator one action: re-bind all to the document owners
 * (the server writes an audit event for each; the `Document.AdministerAll` right is checked by the server). Zero or no
 * `System.ViewHealth` right for this request — no banner.
 */
export function OrphanedAssignmentsBanner(): JSX.Element | null {
  const queryClient = useQueryClient();
  const orphans = useQuery({
    queryKey: OrphansKey,
    queryFn: () => apiFetch<Orphans>('/api/v1/health/orphaned-edit-assignments'),
    retry: false,
  });
  const reassign = useMutation({
    meta: { handled: true },
    mutationFn: () => apiFetch<ReassignResult>('/api/v1/health/orphaned-edit-assignments/reassign', { method: 'POST' }),
    onSuccess: (result) => {
      showDone(
        t('health.orphanedAssignments.done', {
          reassigned: result.reassigned,
          skipped: result.skippedOwnerInactive + result.skippedChanged,
        }),
      );
    },
    onError: showApiError,
    onSettled: () => queryClient.invalidateQueries({ queryKey: OrphansKey }),
  });

  const count = orphans.data?.count ?? 0;
  if (count === 0) return null;

  return (
    <Banner
      tone="warning"
      testId="health-orphaned-assignments"
      title={t('health.orphanedAssignments.title', { count })}
      text={<Text size="sm">{t('health.orphanedAssignments.text')}</Text>}
      actions={[
        {
          label: t('health.orphanedAssignments.reassign'),
          onClick: () => reassign.mutate(),
        },
      ]}
    />
  );
}
