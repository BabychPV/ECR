import type { JSX } from 'react';
import { Progress, Stack, Text } from '@mantine/core';
import type { JobStatus, JobSummary } from '@/api/types';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import { ErrorAlert, TechnicalDetails } from '@/shared/ui/ErrorAlert';
import { KeyValue } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useJobStatus } from './useJobStatus';
import { JobErrorDetails } from './JobErrorDetails';
import { JobFailure, attemptText, jobAuthor } from './JobFacts';
import { jobMessage } from './myTasks';

/**
 * Derived state of a schedule parent (P4): "scheduled N, completed M of N, errors K".
 *
 * ⛔ The stored state of such a parent is `Succeeded`, although the children are not yet calculated;
 * without this line the operator would read "completed" instead of "not yet calculated".
 */
function FanOutSummary({ status }: { readonly status: JobStatus }): JSX.Element | null {
  const fan = status.fanOut;

  if (fan === null || fan === undefined) return null;

  const label =
    status.effectiveState === 'FannedOut'
      ? t('jobs.fanOutPending')
      : status.effectiveState === 'SucceededWithErrors'
        ? t('jobs.fanOutDoneWithErrors', { failed: fan.failed })
        : t('jobs.fanOutDone');

  return (
    <Stack gap="xs" data-job-fanout={status.effectiveState ?? ''}>
      <Text size="sm" fw={600}>
        {label}
      </Text>
      <Text size="xs" c="dimmed">
        {t('jobs.fanOutProgress', {
          total: fan.total,
          done: fan.succeeded,
          failed: fan.failed,
        })}
      </Text>
    </Stack>
  );
}

/**
 * Contents of the job drawer (UI-28; mockup `screens-ops.js` `/admin/jobs`, `drawer`).
 *
 * ⚠ A LAZY chunk: the drawer is closed by default (`L2`, route budget).
 *
 * ⚠ The state comes from `GET /jobs/{id}` (`useJobStatus`, polling while the job runs), not
 * from the list row: the drawer is also opened for a job that is not in the list of
 * recent ones (`?id=` from someone else's message, "Find a job by id").
 *
 * ⚠ The job's document is a button "Open document" in the drawer footer (mockup), not
 * one more link here: two identical links side by side are noise for a screen reader.
 * The job identifier is in the drawer subtitle.
 *
 * ⛔ The mockup sections "What to do", "Steps" and "Attempt 1/2/3" with times are
 * NOT here (`UI-ADOPTION-TASKS` §1.2): `JobStatus` returns neither steps, nor advice,
 * nor an attempt history - only `attempt`/`maxAttempts`. Invented text is worse than
 * none (`D15-06`); what is needed is named a TODO contract.
 */
export default function JobDetailBody({
  jobId,
  summary,
}: {
  readonly jobId: string;
  readonly summary?: JobSummary | undefined;
}): JSX.Element {
  const job = useJobStatus(jobId);

  if (job.error !== null) {
        // ⚠ An unknown identifier is a `404` with a code, not an eternal progress of a job
        // that does not exist.
    return <ErrorAlert error={job.error} onRetry={() => void job.refetch()} />;
  }

  const status = job.data;

  if (status === undefined) {
    return (
      <Text size="sm" c="dimmed" role="status" aria-busy="true">
        {t('common.loading')}
      </Text>
    );
  }

  const message = jobMessage(status.message, summary?.jobCode);
  const createdAt = status.createdAt ?? summary?.createdAt ?? null;

  return (
    <Stack gap="md" data-job-detail={status.jobId}>
      {status.state === 'Failed' && (
        <Banner
          tone="danger"
          title={t('jobs.whyFailed')}
          text={
            <JobFailure
              state={status.state}
              errorCode={status.errorCode}
              correlationId={status.correlationId}
              error={status.error}
            />
          }
        />
      )}

            {/* ⚠ Progress only while the job runs: nothing is said about 100 % for a finished one,
                    and for a failed one the list says "stopped at N %". */}
      {(status.state === 'Running' || status.state === 'Queued') && (
        <Progress
          value={status.percent}
          animated={status.state === 'Running'}
          aria-label={t('jobs.progress')}
        />
      )}

      {message !== null && <Text size="sm">{message}</Text>}

      <FanOutSummary status={status} />

      <KeyValue
        items={[
                    // ⚠ The author comes only from the list (`JobSummary.createdByDisplayName`):
                    // `JobStatus` does not return the name, and "System" for a human's job would be a lie.
          { label: t('jobs.createdBy'), value: summary === undefined ? null : jobAuthor(summary.createdByDisplayName) },
          { label: t('jobs.createdAt'), value: createdAt === null ? null : <Timestamp value={createdAt} /> },
          {
            label: t('jobs.recentStarted'),
            value: summary === undefined ? null : <Timestamp value={summary.startedAt} />,
          },
          { label: t('jobs.attempts'), value: attemptText(status.attempt, status.maxAttempts) },
                    // ⛔ There is no raw error code as a separate line here (the mockup has "Error
                    // code"): the reason is told to the person by `JobFailure` with a catalog string, and a bare
                    // `ECR-…` next to it would read as a second, untranslated failure text
                    // (guard `jobFacts.test.tsx`). For support - correlation by copying.
        ]}
      />

            {/* ⛔ `X-04`: the raw `error` is the server's `ex.Message`, only collapsed under the
                    localized reason (`JobFailure`). No stack (ФВ-6.11). */}
            {/* ✎ C-02b: without a code the text is already shown as the reason (`JobFailure`) - not duplicated in the collapsed block. */}
      {status.error !== null && status.error !== '' && status.errorCode !== null && status.errorCode !== undefined && status.errorCode !== '' && (
        <TechnicalDetails label={t('common.technicalDetails')}>{status.error}</TechnicalDetails>
      )}

      <JobErrorDetails status={status} />
    </Stack>
  );
}
