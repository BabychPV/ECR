import { useEffect, useRef, type JSX } from 'react';
import { Menu, Progress, Text, UnstyledButton } from '@mantine/core';
import { useMutation, useQuery, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { refreshAfterDataChange } from '@/features/grid/refreshAfterDataChange';
import { invalidateSlicesForPeriods } from '@/features/grid/sliceCache';
import { formatPeriodKey } from '@/shared/format';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';
import { calcStatusKey, getCalcStatus, refreshRuns } from '../calcStatus/useDocumentCalcStatus';

type Option = components['schemas']['SourceRefreshOptionDto'];
type Started = components['schemas']['SourceRefreshStartedDto'];

interface SourceRefreshProps {
  readonly documentId: number;
  readonly sheetDefId: number;
  readonly sheetCopyId: number | null;
  /** Month to read again. */
  readonly periodKey: number;
  /** Month of the calculation state on the screen: in the yearly layout it is the first one, whatever month is chosen. */
  readonly statusPeriodKey: number;
}

/** The state the chip has already asked for; no request of its own. */
function useRefreshState({ documentId, statusPeriodKey }: SourceRefreshProps) {
  return useQuery({
    queryKey: calcStatusKey(documentId, statusPeriodKey),
    queryFn: () => getCalcStatus(documentId, statusPeriodKey),
    enabled: false,
  }).data?.sourceRefresh;
}

function useStart({ documentId, sheetDefId, sheetCopyId, periodKey, statusPeriodKey }: SourceRefreshProps): UseMutationResult<Started, unknown, void> {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: () =>
      apiFetch<Started>(`/api/v1/documents/${String(documentId)}/source-refresh`, {
        method: 'POST',
        body: JSON.stringify({ sheetDefId, periodKey, sheetCopyId }),
      }),
    // The state comes with the calculation state, which is asked every second from now on.
    onSuccess: () => queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, statusPeriodKey) }),
    onError: showApiError,
  });
}

/** Item of «More»: what it does, how old the values are, or why it is not possible. */
export function SourceRefreshItem(props: SourceRefreshProps): JSX.Element {
  const { documentId, sheetDefId, sheetCopyId, periodKey } = props;
  const running = refreshRuns(useRefreshState(props));
  const start = useStart(props);
  const option = useQuery({
    queryKey: ['document', documentId, periodKey, 'source-refresh', sheetDefId, sheetCopyId],
    queryFn: () =>
      apiFetch<Option>(
        `/api/v1/documents/${String(documentId)}/source-refresh?sheetDefId=${String(sheetDefId)}&periodKey=${String(periodKey)}${sheetCopyId === null ? '' : `&sheetCopyId=${String(sheetCopyId)}`}`,
      ),
    staleTime: 0,
  });
  const denied = option.data?.deniedKey ?? null;
  const blocked = denied !== null || running || start.isPending;
  const month = formatPeriodKey(periodKey);
  const hint = running
    ? t('workflow.sourceRefresh.holds')
    : denied !== null
      ? t(denied)
      : option.data?.lastValuesAt != null
        ? t('workflow.sourceRefresh.lastValues', { date: formatDateTime(option.data.lastValuesAt), month })
        : t('workflow.sourceRefresh.noLastValues', { month });

  return (
    <Menu.Item
      {...(blocked ? { 'data-disabled': true, 'aria-disabled': true } : {})}
      onClick={() => {
        if (!blocked) start.mutate();
      }}
      data-testid="document-source-refresh"
      aria-labelledby="menu-source-refresh-title"
      aria-describedby="menu-source-refresh-hint"
    >
      <Text size="sm" id="menu-source-refresh-title">
        {t('workflow.sourceRefresh.action')}
      </Text>
      <Text size="xs" c="dimmed" maw={280} id="menu-source-refresh-hint">
        {hint}
      </Text>
    </Menu.Item>
  );
}

/**
 * One line between the head and the table for everybody who has the sheet open: the newest values are on their way and approval waits, or they
 * did not come and from whom. It takes no place of its own (`docHead.css`).
 */
export function SourceRefreshLine(props: SourceRefreshProps): JSX.Element | null {
  const { documentId, periodKey, statusPeriodKey } = props;
  const refresh = useRefreshState(props);
  const start = useStart(props);
  const running = refreshRuns(refresh);
  const queryClient = useQueryClient();
  const ran = useRef(false);
  useEffect(() => {
    if (ran.current && !running) {
      // The values are written: the tables, the history and the list of issues are read again.
      void invalidateSlicesForPeriods(queryClient, documentId, [statusPeriodKey, periodKey]);
      void refreshAfterDataChange(queryClient, documentId, { kind: 'document' });
    }
    ran.current = running;
  }, [running, queryClient, documentId, statusPeriodKey, periodKey]);
  if (refresh == null) return null;

  const text = running
    ? t(
        refresh.state === 'Reading'
          ? 'workflow.sourceRefresh.reading'
          : refresh.state === 'Writing'
            ? 'workflow.sourceRefresh.writing'
            : 'workflow.sourceRefresh.waiting',
      )
    : refresh.sources !== null
      ? t('workflow.sourceRefresh.failed', { sources: refresh.sources })
      : t('workflow.sourceRefresh.failedUnknown');
  const whole = running ? `${text}, ${String(refresh.percent)} %. ${t('workflow.sourceRefresh.holds')}` : text;

  return (
    <div className="ecr-refresh-line" data-testid="source-refresh-line" data-state={refresh.state} role="status" title={whole}>
      {running && <Progress className="ecr-refresh-bar" size="xs" value={refresh.percent} aria-hidden="true" />}
      <span className="ecr-refresh-text">{whole}</span>
      {!running && (
        <UnstyledButton className="ecr-head-link" disabled={start.isPending} onClick={() => start.mutate()} data-testid="source-refresh-again">
          {t('workflow.sourceRefresh.again')}
        </UnstyledButton>
      )}
    </div>
  );
}
