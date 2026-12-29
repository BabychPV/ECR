import type { JSX } from 'react';
import { Anchor, Group, Stack, Text } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { JobSummary } from '@/api/types';
import { JobListCeiling } from '@/features/jobs/api';
import { JobRetry, jobDocumentName } from '@/features/jobs/JobFacts';
import { t } from '@/shared/i18n';
import { errorCodeText } from '@/shared/ui/problemText';
import { ListPartNote } from '@/shared/ui/ListPartNote';

/** How many failed documents to show (more — on the jobs page): one less than the server gives, because one more than is shown is asked. */
export const FailedListLimit = JobListCeiling - 1;

/** URL of the failed OWN child jobs of the schedule; one more than is shown answers whether there are others. */
export function failedChildrenUrl(parentJobId: string): string {
  return `/api/v1/jobs?mine=true&state=Failed&parentJobId=${encodeURIComponent(parentJobId)}&limit=${String(FailedListLimit + 1)}`;
}

/**
 * ✎ UAT recalc-progress (a6): "one child failed — the summary says "finished with errors", lists the failed
 * documents with Retry". Retry is the same `POST /jobs/{id}/restart` (the author of their own job, UX-09); after it
 * the parent is `FannedOut` again, and the banner goes back to "Recalculating…".
 */
export function RecalcFailedDocuments({
  parentJobId,
  onNavigate,
}: {
  readonly parentJobId: string;
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element {
  const queryClient = useQueryClient();
  const failed = useQuery({
    queryKey: ['jobs', 'recalc-failed', parentJobId],
    queryFn: () => apiFetch<JobSummary[]>(failedChildrenUrl(parentJobId)),
    retry: false,
  });

  if (failed.isPending) {
    return (
      <Text size="xs" c="dimmed">
        {t('common.loading')}
      </Text>
    );
  }

  if (failed.isError) {
    return (
      <Text size="xs" c="statusError">
        {t('recalcProgress.failedListError')}
      </Text>
    );
  }

  return (
    <Stack gap="xs" data-recalc-failed-list={parentJobId}>
      {failed.data.slice(0, FailedListLimit).map((job) => (
        <Group key={job.jobId} gap="xs" wrap="nowrap" data-recalc-failed-doc={job.documentId ?? ''}>
          {job.documentId !== null && job.documentId !== undefined && (
            <Anchor component={Link} to={`/documents/${String(job.documentId)}`} size="xs" onClick={onNavigate}>
              {jobDocumentName(job)}
            </Anchor>
          )}
          <Text size="xs" c="dimmed" className="ecr-ellipsis">
            {errorCodeText(job.errorCode, t('workflow.recalcFailed'))}
          </Text>
          <JobRetry
            jobId={job.jobId}
            state={job.state}
            isOwnJob={job.canRepeat === true}
            hasRunJob={false}
            onRestarted={() => void queryClient.invalidateQueries({ queryKey: ['jobs'] })}
          />
        </Group>
      ))}
      <ListPartNote part={failed.data.length > FailedListLimit ? { shown: FailedListLimit, total: null } : null} />
    </Stack>
  );
}
