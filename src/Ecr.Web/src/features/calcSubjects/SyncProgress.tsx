import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Group, Progress, Stack, Text } from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { useCancelJob } from '@/features/jobs/api';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { errorCodeText } from '@/shared/ui/problemText';
import { useLastTrackedJobId, useTrackedJob } from './jobTracker';

/*
 * ✎ all1217-pi-data-flow (human defect 17.12, stream FLERT_CONT_SG_PI): stream sync progress on the panel instead of an endless
 * toast spinner. Reads the same `GET /api/v1/jobs/{id}` (polling — `jobTracker`) as the drawer: percentage and the progress text
 * already resolved by the server (`jobs.calcSubjectSync.step` — «month 3 of 12 (2026-03): 420 rows»), time since queuing,
 * «Cancel» (own job — no separate right, `CancelJobHandler`). After the end — a summary: done / failure with text /
 * cancelled; closed with the cross.
 */

/** «hh:mm:ss» — no words, the same for ru/en/kz. */
export function elapsedText(ms: number): string {
  const total = Math.max(0, Math.floor(ms / 1000));
  const pad = (n: number): string => String(n).padStart(2, '0');
  return `${pad(Math.floor(total / 3600))}:${pad(Math.floor((total % 3600) / 60))}:${pad(total % 60)}`;
}

/** Clock once per second, only while the job is running. */
function useNow(active: boolean): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!active) return undefined;
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, [active]);
  return now;
}

function resultTitle(state: string): string {
  switch (state) {
    case 'Succeeded':
      return t('extcalc.syncResult.Succeeded');
    case 'Cancelled':
      return t('extcalc.syncResult.Cancelled');
    case 'Unknown':
      return t('extcalc.syncResult.Unknown');
    default:
      return t('extcalc.syncResult.Failed');
  }
}

export function SyncProgress({ subjectId }: { readonly subjectId: number }): JSX.Element | null {
  const [jobId, dismiss] = useLastTrackedJobId(`sync:${String(subjectId)}`);
  const job = useTrackedJob(jobId);
  // ✎ review L #1312 MED-1: state cannot be read (404 — job removed / restart; network) — final «state unknown», not
  // «queued» forever. The tracker key is removed by the Watcher (outcomeOf(…, isError)); here is an honest summary without «Cancel».
  const state = job.isError ? 'Unknown' : (job.data?.state ?? (jobId === undefined ? undefined : 'Queued'));
  const running = state === 'Queued' || state === 'Running';
  const now = useNow(running);
  const queryClient = useQueryClient();
  const cancel = useCancelJob(() => void queryClient.invalidateQueries({ queryKey: ['job', jobId] }));
  const cancelLoading = usePendingLoading(cancel.isPending);

  if (jobId === undefined || state === undefined) return null;

  if (running) {
    const createdAt = job.data?.createdAt;
    const percent = job.data?.percent ?? 0;
    const message = job.data?.message ?? null;
    return (
      <Stack gap="xs" data-testid="extcalc-sync-progress" data-sync-state={state} aria-live="polite">
        <Group justify="space-between" wrap="nowrap">
          <Text size="sm" fw={600}>
            {t('extcalc.syncProgress.title')}
          </Text>
          <Button
            size="xs"
            variant="default"
            loading={cancelLoading}
            disabled={cancel.isSuccess}
            onClick={() => {
              if (cancel.isPending) return;
              cancel.mutate(jobId);
            }}
            data-testid="extcalc-sync-cancel"
          >
            {t('extcalc.syncProgress.cancel')}
          </Button>
        </Group>
        <Progress
          value={state === 'Queued' ? 0 : percent}
          animated
          striped
          aria-label={t('extcalc.syncProgress.title')}
          data-testid="extcalc-sync-bar"
          data-percent={percent}
        />
        <Group justify="space-between" wrap="wrap" gap="xs">
          <Text size="sm" data-testid="extcalc-sync-message">
            {state === 'Queued' ? t('extcalc.syncProgress.queued') : (message ?? t('jobs.calcSubjectSync.starting'))}
          </Text>
          {createdAt !== undefined && createdAt !== null && (
            <Text size="sm" c="dimmed" data-testid="extcalc-sync-elapsed">
              {t('extcalc.syncProgress.elapsed', { time: elapsedText(now - new Date(createdAt).getTime()) })}
            </Text>
          )}
        </Group>
        {cancel.isSuccess && (
          <Text size="sm" c="dimmed" data-testid="extcalc-sync-cancel-asked">
            {t('extcalc.syncProgress.cancelAsked')}
          </Text>
        )}
      </Stack>
    );
  }

  const unknown = state === 'Unknown';
  const failed = !unknown && state !== 'Succeeded' && state !== 'Cancelled';
  const detail = unknown
    ? t('extcalc.syncResult.unknownDetail')
    : failed
      ? (job.data?.error ?? errorCodeText(job.data?.errorCode, t('extcalc.syncFailed')))
      : (job.data?.message ?? null);
  return (
    <Alert
      color={failed ? 'statusError' : unknown ? 'statusWarning' : 'gray'}
      variant="light"
      title={resultTitle(state)}
      withCloseButton
      onClose={dismiss}
      data-testid="extcalc-sync-result"
      data-sync-state={state}
    >
      {detail !== null && detail.length > 0 && (
        <Text size="sm" style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>
          {detail}
        </Text>
      )}
    </Alert>
  );
}
