import { useEffect, useRef, useState, type JSX, type ReactNode } from 'react';
import { Alert, Anchor, Badge, Button, Group, List, Paper, Skeleton, Stack, Text, Title, Tooltip } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { JobStatus } from '@/api/types';
import { PipelineStepCard } from '@/features/pipeline/PipelineStepCard';
import type { PipelineStepKey } from '@/features/pipeline/pipelineSteps';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { jobRefetchInterval, outcomeOf } from '@/features/workflow/jobFollow';
import { formatDateTime } from '@/shared/format';
import { formatNumber } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { notificationCloseButtonProps, showApiError, showDone } from '@/shared/ui/notify';
import { errorCodeText } from '@/shared/ui/problemText';
import {
  getCalcSubjectPipeline,
  getCalcSubjectSyncState,
  streamKeys,
  syncCalcSubject,
  type CalcSubjectPipeline,
  type CalcSubjectSyncState,
} from './api';
import { CHAIN, chainOf, isNotStream, stepOf, type ChainKey, type ChainStep } from './streamModel';

/** Куди веде клік по кроку: вкладка екрана потоку. */
export type StreamTab = 'chain' | 'periods' | 'settings';

interface StreamPipelineProps {
  readonly subjectId: number;
  readonly canRun: boolean;
  /** Клік по кроку відкриває його редактор / деталі. */
  readonly onOpen: (tab: StreamTab) => void;
}

/**
 * Пташиний ключ картки `features/pipeline` для кроку потоку: компонент береться як є (reuse-only), а ключ лише вмикає
 * його рамку; справжній крок — у `data-calc-step` обгортки. ⚠ Не міняти `features/pipeline` заради п'яти імен.
 */
const CardKey: Readonly<Record<ChainKey, PipelineStepKey>> = {
  source: 'source',
  receive: 'collect',
  calc: 'map',
  permit: 'schedule',
  datasets: 'emit',
};

const Titles: Readonly<Record<ChainKey, () => string>> = {
  source: () => t('extcalc.step.source'),
  receive: () => t('extcalc.step.receive'),
  calc: () => t('extcalc.step.calc'),
  permit: () => t('extcalc.step.permit'),
  datasets: () => t('extcalc.step.datasets'),
};
const Hints: Readonly<Record<ChainKey, () => string>> = {
  source: () => t('extcalc.step.source.hint'),
  receive: () => t('extcalc.step.receive.hint'),
  calc: () => t('extcalc.step.calc.hint'),
  permit: () => t('extcalc.step.permit.hint'),
  datasets: () => t('extcalc.step.datasets.hint'),
};

/** «Де зупинились і що зробити» — за станом кроку; ключі літералами. */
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

/** Стан останнього синку словами — ключі літералами (сторож каталогу бачить кожен). */
function syncStatusText(status: string | undefined): string {
  switch (status) {
    case 'Succeeded':
      return t('extcalc.syncStatus.Succeeded');
    case 'Failed':
      return t('extcalc.syncStatus.Failed');
    default:
      return t('extcalc.syncStatus.Never');
  }
}

function stateText(state: ChainStep['state']): string {
  switch (state) {
    case 'ok':
      return t('pipeline.state.ok');
    case 'zero':
      return t('pipeline.state.zero');
    case 'idle':
      return t('pipeline.state.idle');
    case 'warn':
      return t('pipeline.state.warn');
    case 'off':
      return t('pipeline.state.off');
    case 'error':
      return t('pipeline.state.error');
  }
}

/** Підпис стану кроку для підказки; недоступний крок — «ще недоступно». */
function stepLabel(step: ChainStep): string {
  return step.available ? stateText(step.state) : t('extcalc.notAvailable');
}

/** Машинна позначка стану для тестів і знімків (не текст для людини). */
function miniState(step: ChainStep): string {
  return step.available ? step.state : 'unavailable';
}

const Glyph: Readonly<Record<ChainStep['state'], string>> = { ok: '✓', zero: '0', idle: '–', warn: '!', off: '–', error: '✕' };
const GlyphColor: Readonly<Record<ChainStep['state'], string>> = {
  ok: 'gray',
  zero: 'statusError',
  idle: 'gray',
  warn: 'statusWarning',
  off: 'gray',
  error: 'statusError',
};

function Counter({ label, value }: { readonly label: string; readonly value: number }): JSX.Element {
  return (
    <List.Item>
      <Text span size="sm">
        {label}: <b>{formatNumber(value)}</b>
      </Text>
    </List.Item>
  );
}

function stepBody(key: ChainKey, pipeline: CalcSubjectPipeline, sync: CalcSubjectSyncState | undefined): ReactNode {
  const n = (name: string): number => pipeline.steps.filter((s) => s.step === name).reduce((sum, s) => sum + s.count, 0);
  switch (key) {
    case 'source': {
      const message = stepOf(pipeline, 'source')?.message;
      return (
        <Stack gap="xs">
          <Text size="sm">
            {t('extcalc.syncStatus')}: {syncStatusText(sync?.lastStatus)}
          </Text>
          {message !== null && message !== undefined && (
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
            <Counter label={t('extcalc.recv.deletesSkipped')} value={n('deletesSkipped')} />
            <Counter label={t('extcalc.recv.slotsDropped')} value={n('slotsDropped')} />
            <Counter label={t('extcalc.recv.approvedConflicts')} value={n('approvedConflicts')} />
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
    default:
      return null;
  }
}

/**
 * Ланцюг стану потоку (AC-3): Джерело → Отримання → Розрахунок → Дозвіл → Звітні набори — компоненти «Конвеєра даних».
 * Кроки «Дозвіл» і «Звітні набори» з'являються, щойно сервер віддасть їхні кроки в `…/pipeline`; доти це «ще недоступно».
 * Дія «Синхронізувати» (AC-4) — задача в черзі зі станом; діапазон звірки береться з періодів проєктів потоку.
 */
export function StreamPipeline({ subjectId, canRun, onOpen }: StreamPipelineProps): JSX.Element {
  const queryClient = useQueryClient();
  const [jobId, setJobId] = useState<string | null>(null);
  const pipeline = useQuery({ queryKey: streamKeys.pipeline(subjectId), queryFn: () => getCalcSubjectPipeline(subjectId) });
  const syncState = useQuery({ queryKey: streamKeys.syncState(subjectId), queryFn: () => getCalcSubjectSyncState(subjectId) });

  const sync = useMutation({
    mutationFn: () => syncCalcSubject(subjectId),
    onSuccess: (job) => {
      setJobId(job.jobId);
      notifications.show({ id: `extcalc-sync-${job.jobId}`, message: t('extcalc.syncQueued'), loading: true });
    },
    onError: showApiError,
  });
  const job = useQuery({
    queryKey: ['job', jobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId ?? '')}`),
    enabled: jobId !== null,
    refetchInterval: (query) => jobRefetchInterval(query),
    retry: false,
  });
  const outcome = jobId === null ? null : outcomeOf(job.data?.state, job.isError);

  const reported = useRef<string | null>(null);
  useEffect(() => {
    if (jobId === null || outcome === null || outcome === 'running' || reported.current === jobId) return;
    reported.current = jobId;
    notifications.hide(`extcalc-sync-${jobId}`);
    void queryClient.invalidateQueries({ queryKey: queryKeys.calcSubjects.subject(subjectId) });
    if (outcome === 'succeeded') showDone(t('extcalc.syncDone'));
    else notifications.show({ color: 'statusError', message: errorCodeText(job.data?.errorCode, t('extcalc.syncFailed')), closeButtonProps: notificationCloseButtonProps });
  }, [jobId, outcome, job.data?.errorCode, queryClient, subjectId]);

  const syncLoading = usePendingLoading(sync.isPending);
  const busy = sync.isPending || outcome === 'running';
  const reason = !canRun ? t('flaring.noRunRight') : busy ? t('extcalc.syncRunning') : null;

  if (pipeline.isPending) return <Skeleton h={320} data-testid="extcalc-chain-loading" />;
  if (isNotStream(pipeline.error)) {
    return (
      <Alert color="gray" title={t('extcalc.notStream.title')} data-testid="extcalc-not-stream">
        {t('extcalc.notStream.text')}
      </Alert>
    );
  }
  if (pipeline.error !== null) return <ErrorAlert error={pipeline.error} onRetry={() => void pipeline.refetch()} />;

  const chain = chainOf(pipeline.data, syncState.data);
  const openTab: Readonly<Record<ChainKey, StreamTab>> = { source: 'settings', receive: 'settings', calc: 'periods', permit: 'settings', datasets: 'chain' };

  return (
    <Stack gap="md" data-testid="extcalc-chain">
      <Group justify="space-between" align="center" wrap="wrap">
        <Text size="sm" c="dimmed" maw={560}>
          {t('extcalc.syncHint')}
        </Text>
        <Tooltip label={reason ?? ''} disabled={reason === null} multiline w={240}>
          <Button disabled={reason !== null} loading={syncLoading} data-testid="extcalc-sync" onClick={() => !sync.isPending && sync.mutate()}>
            {t('extcalc.sync')}
          </Button>
        </Tooltip>
      </Group>
      {CHAIN.map((key, i) => {
        const step = chain.find((c) => c.key === key);
        if (step === undefined) return null;
        const todo = whatToDo(step);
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
              step={{ key: CardKey[key], state: step.state, points: step.points }}
              index={i + 1}
              title={Titles[key]()}
              hint={Hints[key]()}
              zeroHint={todo}
            >
              <Stack gap="xs">
                {stepBody(key, pipeline.data, syncState.data)}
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

/**
 * Міні-ланцюг у списку потоків: п'ять компактних позначок станів (знак + підказка + `aria-label`; колір не єдиний носій).
 * ⚠ Повні `PipelineStepBadge` п'ять разів у рядку таблиці не вміщаються на 1366 px.
 */
export function MiniChain({ pipeline, failed = false }: { readonly pipeline: CalcSubjectPipeline | undefined; readonly failed?: boolean }): JSX.Element {
  if (failed) {
    return (
      <Text span size="sm" c="dimmed" data-testid="extcalc-minichain-none" title={t('extcalc.notStream.title')}>
        —
      </Text>
    );
  }
  if (pipeline === undefined) return <Skeleton h={22} w={140} />;
  const chain = chainOf(pipeline);
  return (
    <Group gap="xs" wrap="nowrap" data-testid="extcalc-minichain" role="group" aria-label={t('extcalc.miniChain')}>
      {chain.map((s) => {
        const text = `${Titles[s.key]()}: ${stepLabel(s)}`;
        return (
          <Tooltip key={s.key} label={text}>
            <Badge
              size="sm"
              circle
              variant="light"
              color={s.available ? GlyphColor[s.state] : 'gray'}
              tabIndex={0}
              role="img"
              aria-label={text}
              data-mini-step={s.key}
              data-mini-state={miniState(s)}
            >
              {s.available ? Glyph[s.state] : '·'}
            </Badge>
          </Tooltip>
        );
      })}
    </Group>
  );
}
