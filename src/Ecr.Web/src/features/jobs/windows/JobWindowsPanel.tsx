import { useState, type JSX } from 'react';
import { Badge, Button, Group, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { permissionLabel } from '@/features/security/permissionLabel';
import { hasText, t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TwoLine } from '@/shared/ui/TwoLine';
import { DeploymentWindowsDialog } from './DeploymentWindowsDialog';
import { JobWindowDialog } from './JobWindowDialog';
import { fetchJobWindows, jobWindowsKey, type DeploymentWindowsView, type JobWindowView } from './jobWindowsApi';

/** Право зміни часу (`JobWindowHandlers.ManagePermission`); без нього вкладка лише показує. */
export const ManageJobWindowsPermission = 'System.ManageJobSchedules';

/** Підпис джерела значення: екран, файл конфігурації чи вбудоване. */
function sourceLabel(source: string): string {
  switch (source) {
    case 'System':
      return t('jobWindows.sourceSystem');
    case 'Configuration':
      return t('jobWindows.sourceConfiguration');
    default:
      return t('jobWindows.sourceDefault');
  }
}

/** Назва задачі — з каталогу рядків за ключем від сервера; нової задачі без рядка — її код, а не `⟦ключ⟧`. */
export function jobLabelOf(job: Pick<JobWindowView, 'code' | 'labelKey'>): string {
  return hasText(job.labelKey) ? t(job.labelKey) : job.code;
}

/** Тривалість прогону: до хвилини — секундами, далі — хвилинами. */
export function durationLabel(seconds: number): string {
  return seconds < 60
    ? t('jobWindows.durationSeconds', { seconds })
    : t('jobWindows.durationMinutes', { minutes: Math.round(seconds / 60) });
}

/** Стан журналу обслуговування → стан значка задачі (`Degraded` — «з проблемами», не «невідомо»). */
function runState(status: string): string {
  return status === 'Degraded' ? 'SucceededWithIssues' : status;
}

/**
 * ✎ огляд #1307 (HIGH): вікна викладки майданчика — дані екрана, не код: перелік, хто задав, «Change…» з правом зміни.
 * Порожній перелік — вікон немає, попереджень про перетин теж.
 */
function DeploymentWindows({
  view,
  canManage,
  onChange,
}: {
  readonly view: DeploymentWindowsView;
  readonly canManage: boolean;
  readonly onChange: () => void;
}): JSX.Element {
  return (
    <Stack gap="xs" data-deployment-windows="">
      <Text size="sm" fw={600}>
        {t('jobWindows.deploymentTitle')}
      </Text>
      <Text size="sm" c="dimmed">
        {t('jobWindows.deploymentHint')}
      </Text>
      <Group gap="sm" wrap="wrap">
        {view.windows.length === 0 ? (
          <Text size="sm" data-deployment-windows-value="">
            {t('jobWindows.deploymentNone')}
          </Text>
        ) : (
          <Text size="sm" ff="monospace" data-deployment-windows-value="">
            {view.value}
          </Text>
        )}
        <Text size="sm" c="dimmed" data-deployment-windows-source={view.source}>
          {sourceLabel(view.source)}
          {view.modifiedAt == null ? null : (
            <>
              {', '}
              <Timestamp value={view.modifiedAt} />
              {view.modifiedBy == null ? null : ` ${t('jobWindows.modifiedBy', { user: view.modifiedBy })}`}
            </>
          )}
        </Text>
        {canManage && (
          <Button size="xs" variant="default" onClick={onChange} data-deployment-windows-change="">
            {t('jobWindows.deploymentChange')}
          </Button>
        )}
      </Group>
    </Stack>
  );
}

/**
 * ✎ integ-job-windows-screen (рішення людини 17.12): вкладка «Schedules» екрана задач — фонові задачі з часовим вікном чи
 * розкладом, чинне значення і хто його задав, наступний запуск, остання тривалість; «Change time…» відкриває діалог із
 * попереднім переглядом і обов'язковою причиною. Перелік задач — із сервера (`GET /settings/job-windows`).
 */
export default function JobWindowsPanel(): JSX.Element {
  const windows = useQuery({ queryKey: jobWindowsKey, queryFn: fetchJobWindows });
  const canManage = can(useSession().data, ManageJobWindowsPermission);
  const [editing, setEditing] = useState<JobWindowView | null>(null);
  const [editingDeployment, setEditingDeployment] = useState<DeploymentWindowsView | null>(null);

  const columns: DataTableColumn<JobWindowView>[] = [
    {
      key: 'job',
      label: t('jobWindows.colJob'),
      sortable: false,
      render: (row) => <TwoLine primary={jobLabelOf(row)} secondary={row.code} />,
    },
    {
      key: 'time',
      label: t('jobWindows.colTime'),
      sortable: false,
      render: (row) => (
        <Group gap="xs" wrap="nowrap">
          <Text ff="monospace" size="sm" data-job-window-value={row.code}>
            {row.value}
          </Text>
          {row.deploymentOverlaps.length > 0 && (
            <Badge color="statusWarning" variant="light" size="sm" title={row.deploymentOverlaps.join(', ')}>
              {t('jobWindows.overlapBadge')}
            </Badge>
          )}
        </Group>
      ),
    },
    {
      key: 'source',
      label: t('jobWindows.colSource'),
      sortable: false,
      render: (row) => (
        <TwoLine
          primary={<span data-job-window-source={row.source}>{sourceLabel(row.source)}</span>}
          secondary={
            row.modifiedAt == null ? (
              row.source === 'Configuration' ? row.configKey : undefined
            ) : (
              <>
                <Timestamp value={row.modifiedAt} />
                {row.modifiedBy == null ? null : ` ${t('jobWindows.modifiedBy', { user: row.modifiedBy })}`}
              </>
            )
          }
        />
      ),
    },
    {
      key: 'next',
      label: t('jobWindows.colNextRun'),
      sortable: false,
      render: (row) => <Timestamp value={row.nextRunUtc} />,
    },
    {
      key: 'last',
      label: t('jobWindows.colLastRun'),
      sortable: false,
      render: (row) =>
        row.lastRun == null ? (
          <Text size="sm" c="dimmed">
            {t('jobWindows.never')}
          </Text>
        ) : (
          <Group gap="xs" wrap="nowrap">
            <Timestamp value={row.lastRun.startedAt} />
            <StatusBadge kind="job" state={runState(row.lastRun.status)} />
          </Group>
        ),
    },
    {
      key: 'duration',
      label: t('jobWindows.colDuration'),
      sortable: false,
      render: (row) =>
        row.lastRun == null ? null : row.lastRun.durationSeconds == null ? (
          t('jobWindows.running')
        ) : (
          durationLabel(row.lastRun.durationSeconds)
        ),
    },
    {
      key: 'actions',
      label: '',
      sortable: false,
      render: (row) =>
        canManage ? (
          <Button size="xs" variant="default" onClick={() => setEditing(row)} data-job-window-change={row.code}>
            {t('jobWindows.change')}
          </Button>
        ) : null,
    },
  ];

  return (
    <Stack gap="md" data-job-windows-panel="">
      <AsyncBoundary
        isPending={windows.isPending}
        error={windows.error}
        data={windows.data}
        onRetry={() => void windows.refetch()}
      >
        {(value) => (
          <Stack gap="sm">
            <Text size="sm" c="dimmed">
              {t('jobWindows.hint', { zone: value.serverTimeZone })}
            </Text>
            {!canManage && (
              <Text size="sm" c="dimmed" data-job-windows-readonly="">
                {t('jobWindows.readOnly', { permission: permissionLabel(ManageJobWindowsPermission) })}
              </Text>
            )}
            <DataTable<JobWindowView> columns={columns} rows={value.items} rowKey={(row) => row.code} />
            <DeploymentWindows
              view={value.deploymentWindows}
              canManage={canManage}
              onChange={() => setEditingDeployment(value.deploymentWindows)}
            />
          </Stack>
        )}
      </AsyncBoundary>
      <JobWindowDialog job={editing} onClose={() => setEditing(null)} />
      <DeploymentWindowsDialog view={editingDeployment} onClose={() => setEditingDeployment(null)} />
    </Stack>
  );
}
