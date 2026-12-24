import type { JSX } from 'react';
import { Alert, Anchor, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { PeriodCalendarDto } from '@/api/types';
import { projectTabPath } from '@/features/projects/projectPaths';
import { formatDateTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { errorCodeText } from '@/shared/ui/problemText';

/**
 * Documents of the project that a failed job left without a recalculation: what happened, when, and what to do. Nothing is left -
 * no message. When the answer cannot be read, that is said too: silence would mean that no document waits. The list of jobs opens only
 * with `System.ViewHealth`, so only such a reader gets the link; the text sends everybody else to the administrator.
 *
 * ⚠ The key lies under the calendar key `['periods', id]`: whatever refreshes the calendar refreshes this answer too. The flag is set
 * only here - the other readers of the calendar do not pay for the question.
 */
export function ProjectRecalculationFailure({ projectId }: { readonly projectId: number }): JSX.Element | null {
  const me = useSession().data;
  const query = useQuery({
    queryKey: ['periods', projectId, 'recalculationFailure'],
    queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(projectId)}/periods?withRecalculationFailure=true`),
    retry: false,
  });
  const failure = query.data?.recalculationFailure ?? null;
  if (failure === null) {
    // `isError`, not "no data": the first read and a repeated one are not a failure yet.
    if (!query.isError) return null;

    return (
      <Alert color="statusWarning" variant="light" mb="sm" title={t('projects.recalcUnknown.title')} data-project-recalculation-unknown="">
        <Text size="sm">{t('projects.recalcUnknown.what')}</Text>
        <Text size="sm">
          {t('projects.recalcUnknown.next')}{' '}
          <Anchor component="button" type="button" size="sm" onClick={() => void query.refetch()}>
            {t('common.retry')}
          </Anchor>
          {can(me, 'System.ViewHealth') && (
            <>
              {' · '}
              <Anchor component={Link} to="/admin/jobs" size="sm">
                {t('nav.jobs')}
              </Anchor>
            </>
          )}
        </Text>
      </Alert>
    );
  }

  return (
    <Alert color="statusWarning" variant="light" mb="sm" title={t('projects.recalcFailed.title', { count: failure.documents })} data-project-recalculation-failed="">
      <Text size="sm">
        {t('projects.recalcFailed.what', {
          at: formatDateTime(failure.failedAt),
          reason: errorCodeText(failure.errorCode, t('workflow.recalcFailed')),
        })}
      </Text>
      <Text size="sm">
        {t('projects.recalcFailed.next')}{' '}
        <Anchor component={Link} to={projectTabPath(projectId, 'periods')} size="sm">
          {t('projects.tab.periods')}
        </Anchor>
      </Text>
    </Alert>
  );
}
