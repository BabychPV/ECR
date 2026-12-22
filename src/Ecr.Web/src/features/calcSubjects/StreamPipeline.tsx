import type { JSX, ReactNode } from 'react';
import { Alert, Anchor, Badge, Button, Group, List, Paper, Skeleton, Stack, Text, Title, Tooltip } from '@mantine/core';
import { useMutation, useQuery } from '@tanstack/react-query';
import { PipelineStepCard } from '@/features/pipeline/PipelineStepCard';
import type { PipelineStepKey } from '@/features/pipeline/pipelineSteps';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatDateTime, formatPeriodKey } from '@/shared/format';
import { formatNumber } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError } from '@/shared/ui/notify';
import { useJobTracker, useTrackedJobState, type ActiveJobState } from './jobTracker';
import {
  getCalcSubjectPipeline,
  getCalcSubjectSyncState,
  streamKeys,
  syncCalcSubject,
  type CalcSubjectPipeline,
  type CalcSubjectSyncState,
} from './api';
import { Titles } from './MiniChain';
import { SyncProgress } from './SyncProgress';
import { CHAIN, chainOf, isEmptyChain, isNotStream, stepOf, type ChainKey, type ChainStep } from './streamModel';

/** Where a click on a step leads: a tab of the stream screen. */
export type StreamTab = 'chain' | 'periods' | 'settings';

interface StreamPipelineProps {
  readonly subjectId: number;
  /** ✎ SRC-4: sync needs `Integration.Manage` and `Calculation.ManageSourceBinding` (the server requires both). */
  readonly canSync: boolean;
  /** A click on a step opens its editor / details. */
  readonly onOpen: (tab: StreamTab) => void;
}

/**
 * Bird key of the `features/pipeline` card for a stream step: the component is taken as is (reuse-only), and the key only turns on
 * its frame; the real step is in the wrapper's `data-calc-step`. ⚠ Do not change `features/pipeline` for the sake of five names.
 */
const CardKey: Readonly<Record<ChainKey, PipelineStepKey>> = {
  source: 'source',
  receive: 'collect',
  calc: 'map',
  permit: 'schedule',
  datasets: 'emit',
};

const Hints: Readonly<Record<ChainKey, () => string>> = {
  source: () => t('extcalc.step.source.hint'),
  receive: () => t('extcalc.step.receive.hint'),
  calc: () => t('extcalc.step.calc.hint'),
  permit: () => t('extcalc.step.permit.hint'),
  datasets: () => t('extcalc.step.datasets.hint'),
};

/** «Where we stopped and what to do» — by step state; keys as literals. */
function whatToDo(step: ChainStep): string | undefined {
  if (!step.available) return undefined;
  switch (step.key) {
    case 'source':
      return step.state === 'error' ? t('extcalc.todo.source.error') : step.state === 'idle' ? t('extcalc.todo.source.never') : undefined;
    case 'receive':
      return step.state === 'zero' ? t('extcalc.todo.receive.zero') : step.state === 'warn' ? t('extcalc.todo.receive.warn') : undefined;
    case 'calc':
      return step.state === 'zero' ? t('extcalc.todo.calc.zero') : step.state === 'warn' ? t('extcalc.todo.calc.warn') : undefined;
    default:
      return undefined;
  }
}

/** State of the last sync in words — keys as literals (the catalog guard sees each one). */
function syncStatusText(status: string | undefined): string {
  switch (status) {
    case 'Queued':
      return t('extcalc.syncStatus.Queued');
    case 'Running':
      return t('extcalc.syncStatus.Running');
    case 'Unknown':
      return t('extcalc.syncStatus.Unknown');
    case 'Succeeded':
      return t('extcalc.syncStatus.Succeeded');
    case 'Failed':
      return t('extcalc.syncStatus.Failed');
    case 'Cancelled':
      return t('extcalc.syncStatus.Cancelled');
    default:
      return t('extcalc.syncStatus.Never');
  }
}

function Counter({ label, value }: { readonly label: string; readonly value: number }): JSX.Element {
  return (
    <List.Item>
      <Text span size="sm">
        {label}: <b>{formatNumber(value)}</b>
      </Text>
    </List.Item>
  );
}

function stepBody(
  key: ChainKey,
  pipeline: CalcSubjectPipeline,
  sync: CalcSubjectSyncState | undefined,
  active: ActiveJobState | undefined,
): ReactNode {
  const n = (name: string): number => pipeline.steps.filter((s) => s.step === name).reduce((sum, s) => sum + s.count, 0);
  switch (key) {
    case 'source': {
      const message = stepOf(pipeline, 'source')?.message;
      return (
        <Stack gap="xs">
          <Text size="sm">
            {t('extcalc.syncStatus')}: {syncStatusText(active ?? sync?.lastStatus)}
          </Text>
          {active === undefined && message !== null && message !== undefined && (
            <Text size="sm" c="dimmed">
              {message}
            </Text>
          )}
        </Stack>
      );
    }
    case 'receive':
      return (
        <Stack gap="xs">
          <List listStyleType="none" spacing={2}>
            <Counter label={t('extcalc.recv.stored')} value={n('stored')} />
            {pipeline.steps
              .filter((s) => s.step === 'project')
              .map((s) => (
                <Counter key={s.label ?? ''} label={t('extcalc.recv.project', { project: s.label ?? '' })} value={s.count} />
              ))}
            <Counter label={t('extcalc.recv.outside')} value={n('outsideProjects')} />
            {/* ✎ sync-months-outside-project: which months those are — they are not calculated until a project covers them. */}
            {(stepOf(pipeline, 'outsideProjects')?.label ?? '') !== '' && (
              <List.Item>
                <Text span size="sm" c="dimmed" data-testid="extcalc-outside-months">
                  {t('extcalc.recv.outsideMonths', {
                    months: (stepOf(pipeline, 'outsideProjects')?.label ?? '')
                      .split(',')
                      .map((m) => formatPeriodKey(Number(m)))
                      .join(', '),
                  })}
                </Text>
              </List.Item>
            )}
            <Counter label={t('extcalc.recv.deletesSkipped')} value={n('deletesSkipped')} />
            <Counter label={t('extcalc.recv.slotsDropped')} value={n('slotsDropped')} />
            <Counter label={t('extcalc.recv.approvedConflicts')} value={n('approvedConflicts')} />
            {/* ✎ project-window (stage 4d): project window counters — the server returns them only under the new stream rights. */}
            {stepOf(pipeline, 'withoutProject') !== undefined && (
              <Counter label={t('extcalc.recv.withoutProject')} value={n('withoutProject')} />
            )}
            {stepOf(pipeline, 'frozenPeriods') !== undefined && (
              <Counter label={t('extcalc.recv.frozenPeriods')} value={n('frozenPeriods')} />
            )}
            {stepOf(pipeline, 'deferredChanges') !== undefined && (
              <Counter label={t('extcalc.recv.deferredChanges')} value={n('deferredChanges')} />
            )}
          </List>
          <Text size="xs" c="dimmed">
            {t('extcalc.recv.watermark')}: {sync?.watermarkModified == null ? '—' : formatDateTime(sync.watermarkModified)} ·{' '}
            {t('extcalc.recv.reconcile')}: {sync?.lastReconcileAt == null ? '—' : formatDateTime(sync.lastReconcileAt)}
          </Text>
        </Stack>
      );
    case 'calc':
      return (
        <List listStyleType="none" spacing={2}>
          <Counter label={t('extcalc.calc.open')} value={n('openPeriods')} />
          <Counter label={t('extcalc.calc.calculated')} value={n('calculatedPeriods')} />
          <Counter label={t('extcalc.calc.approved')} value={n('approvedPeriods')} />
          <Counter label={t('extcalc.calc.rejected')} value={n('rejectedRows')} />
          <Counter label={t('extcalc.calc.results')} value={n('results')} />
        </List>
      );
    case 'permit': {
      const flag = stepOf(pipeline, 'permitMatched')?.label;
      return (
        <List listStyleType="none" spacing={2}>
          <Counter label={t('extcalc.permit.matched')} value={n('permitMatched')} />
          <Counter label={t('extcalc.permit.unknown')} value={n('permitUnknown')} />
          <List.Item>
            <Text span size="sm" c="dimmed">
              {t('extcalc.permit.flag')}: {flag === null || flag === undefined ? t('extcalc.permit.noRule') : flag}
            </Text>
          </List.Item>
        </List>
      );
    }
    case 'datasets':
      return (
        <Text size="sm">
          {t('extcalc.datasets.view')}:{' '}
          <Text span ff="monospace" size="sm" data-testid="extcalc-report-view">
            {stepOf(pipeline, 'reportView')?.label ?? '—'}
          </Text>
        </Text>
      );
    default:
      return null;
  }
}

/**
 * Stream state chain (AC-3): Source → Receipt → Calculation → Permit → Report sets — components of the «Data pipeline».
 * The «Permit» and «Report sets» steps appear as soon as the server returns their steps in `…/pipeline`; until then they are «not available yet».
 * The «Synchronize» action (AC-4) is a queued job with a state; the reconciliation range is taken from the stream's project periods.
 */
export function StreamPipeline({ subjectId, canSync, onOpen }: StreamPipelineProps): JSX.Element {
  const pipeline = useQuery({
    queryKey: streamKeys.pipeline(subjectId),
    queryFn: () => getCalcSubjectPipeline(subjectId),
  });
  const syncState = useQuery({
    queryKey: streamKeys.syncState(subjectId),
    queryFn: () => getCalcSubjectSyncState(subjectId),
    // Without a stream (empty chain) the sync state is also 404 — do not query.
    enabled: pipeline.data !== undefined && !isEmptyChain(pipeline.data),
  });

  const tracker = useJobTracker();
  const sync = useMutation({
    mutationFn: () => syncCalcSubject(subjectId),
    onSuccess: (job) =>
      tracker.track(`sync:${String(subjectId)}`, job.jobId, {
        subjectId,
        // ✎ all1217-pi-data-flow: a short «started» toast; progress is in the panel (`SyncProgress`), not a spinner in the toast.
        queuedText: t('extcalc.syncStarted'),
        doneText: t('extcalc.syncDone'),
        failedText: t('extcalc.syncFailed'),
        cancelledText: t('extcalc.syncCancelled'),
      }),
    onError: showApiError,
  });
  // «Running» comes from the job state on the server (see `jobTracker.tsx`), not from the tab's local state.
  const running = tracker.isRunning(`sync:${String(subjectId)}`);
  // ✎ integ-pi-sync-b71 (AC-3): the «Source» step immediately shows «queued / running», not the result of the previous sync.
  const active = useTrackedJobState(`sync:${String(subjectId)}`);

  const syncLoading = usePendingLoading(sync.isPending);
  const busy = sync.isPending || running;
  const reason = !canSync ? t('extcalc.noStreamWriteRight') : busy ? t('extcalc.syncRunning') : null;

  if (pipeline.isPending) return <Skeleton h={320} data-testid="extcalc-chain-loading" />;
  if (isNotStream(pipeline.error) || isEmptyChain(pipeline.data)) {
    return (
      <Alert color="gray" title={t('extcalc.notStream.title')} data-testid="extcalc-not-stream">
        {t('extcalc.notStream.text')}
      </Alert>
    );
  }
  if (pipeline.error !== null) return <ErrorAlert error={pipeline.error} onRetry={() => void pipeline.refetch()} />;

  // ✎ all1217-pi-data-flow: a sync is running even when it was queued not by this screen (schedule, another tab) — state from the server.
  const syncing = active !== undefined || syncState.data?.lastStatus === 'Running' || syncState.data?.lastStatus === 'Queued';
  const chain = chainOf(pipeline.data, syncState.data, syncing);
  const openTab: Readonly<Record<ChainKey, StreamTab>> = {
    source: 'settings',
    receive: 'settings',
    calc: 'periods',
    permit: 'settings',
    datasets: 'chain',
  };

  return (
    <Stack gap="md" data-testid="extcalc-chain">
      <Group justify="space-between" align="center" wrap="wrap">
        <Text size="sm" c="dimmed" maw={560}>
          {t('extcalc.syncHint')}
        </Text>
        <Tooltip label={reason ?? ''} disabled={reason === null} multiline w={240}>
          <Button
            disabled={reason !== null}
            loading={syncLoading}
            data-testid="extcalc-sync"
            onClick={() => !sync.isPending && sync.mutate()}
          >
            {t('extcalc.sync')}
          </Button>
        </Tooltip>
      </Group>
      <SyncProgress subjectId={subjectId} />
      {CHAIN.map((key, i) => {
        const step = chain.find((c) => c.key === key);
        if (step === undefined) return null;
        // ✎ fx-live-b72-meds (AC-1): a sync is running — «what to do» based on the previous source state is not shown.
        const todo = key === 'source' && active !== undefined ? undefined : whatToDo(step);
        const action = (
          <Anchor component="button" type="button" size="sm" onClick={() => onOpen(openTab[key])} data-testid={`extcalc-open-${key}`}>
            {key === 'calc' ? t('extcalc.openPeriods') : t('extcalc.openSettings')}
          </Anchor>
        );
        if (!step.available) {
          return (
            <Paper key={key} component="section" withBorder p="md" data-calc-step={key} data-available="false" aria-label={Titles[key]()}>
              <Group justify="space-between" wrap="nowrap" align="start">
                <Stack gap="xs">
                  <Title order={2} size="h4">
                    {i + 1}. {Titles[key]()}
                  </Title>
                  <Text size="sm" c="dimmed">
                    {Hints[key]()}
                  </Text>
                </Stack>
                <Badge size="sm" miw="fit-content" variant="light" color="gray" data-step-state="unavailable">
                  {t('extcalc.notAvailable')}
                </Badge>
              </Group>
            </Paper>
          );
        }
        return (
          <div key={key} data-calc-step={key} data-available="true">
            <PipelineStepCard
              step={{
                key: CardKey[key],
                state: step.state,
                points: step.points,
              }}
              index={i + 1}
              title={Titles[key]()}
              hint={Hints[key]()}
              zeroHint={todo}
            >
              <Stack gap="xs">
                {stepBody(key, pipeline.data, syncState.data, active)}
                {todo !== undefined && step.state !== 'zero' && (
                  <Text size="sm" data-testid={`extcalc-todo-${key}`}>
                    {todo}
                  </Text>
                )}
                {key !== 'datasets' && key !== 'permit' && <Group>{action}</Group>}
              </Stack>
            </PipelineStepCard>
          </div>
        );
      })}
    </Stack>
  );
}
