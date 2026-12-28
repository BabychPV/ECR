import type { JSX } from 'react';
import { Button, Group, Stack, Text, Title } from '@mantine/core';
import { useInfiniteQuery } from '@tanstack/react-query';
import {
  CoverageEventStatuses,
  coverageEventsQueryKey,
  listCoverageEvents,
  type CoverageEventStatus,
  type CoverageEventView,
} from './collectionRunsApi';
import { collectionRunErrorText } from './collectionRunMessage';
import { periodNameOfKinds } from '@/features/documents/documentPeriod';
import { DataTable } from '@/shared/ui/DataTable';
import { FilterBar, type FilterOption } from '@/shared/ui/FilterBar';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';

/**
 * Coverage log events (FR-5.23, ІНТ-3.3, `D-118`) — a section of `/admin/sources`.
 *
 * ⛔ This is what collection COLLECTED but did NOT put into the cells: the period is closed, a manual
 * value is stored, too many points per field, the row was changed during the write,
 * the period rule requires a human confirmation. Such rows are not tied to a
 * run (`CollectionRunId = null`, Q-186), so the run drawer does not
 * show them — and before this section nobody saw them. A silent skip here is
 * the most expensive: the report is built, but the number for the late interval is not in it.
 *
 * ⚠ The filter address parameter is `coverageStatus`, not `status`/`state`: on this
 * same page `state` already belongs to the run log (`CollectionRunsPanel`),
 * and a shared name would narrow both sections with one choice.
 *
 * ⚠ The period is shown by its name in the projects the entity gives values to: an event has only the key, and the same key is
 * a month in one project and a quarter in another (`periodKinds`).
 */
const StatusParam = 'coverageStatus';

export function CoverageEventsPanel(): JSX.Element {
  const [status] = useUrlState(StatusParam);

  const events = useInfiniteQuery({
    queryKey: coverageEventsQueryKey(status),
    queryFn: ({ pageParam }: { pageParam: string | null }) => listCoverageEvents(status, pageParam),
    initialPageParam: null as string | null,
    // ⚠ `last?.` — for the same reason as in `CollectionRunsPanel`: other tests of the
    // page answer `null` to addresses outside their interest.
    getNextPageParam: (last) => last?.nextCursor ?? null,
  });

  const rows: readonly CoverageEventView[] = (events.data?.pages ?? []).flatMap((page) => page?.items ?? []);

  const statusOptions: readonly FilterOption[] = CoverageEventStatuses.map((value) => ({
    value,
    label: statusFilterLabel(value),
  }));

  return (
    <Stack gap="sm" data-coverage-events-panel="">
      <Title order={2} size="h4">
        {t('coverageEvents.title')}
      </Title>
      <Text size="sm" c="dimmed">
        {t('coverageEvents.hint')}
      </Text>

      <FilterBar filters={[{ id: StatusParam, label: t('coverageEvents.filterStatus'), options: statusOptions }]} />

      <DataTable<CoverageEventView>
        columns={[
          {
            key: 'entity',
            label: t('coverageEvents.entity'),
            minWidth: 200,
            sortValue: (row) => row.sourceEntityName ?? row.sourceEntityCode,
            render: (row) => (
              <Stack gap="xs">
                <Text size="sm">{row.sourceEntityName ?? row.sourceEntityCode}</Text>
                <Text size="xs" c="dimmed" ff="monospace">
                  {row.dataSourceCode}
                </Text>
              </Stack>
            ),
          },
          {
            key: 'periodKey',
            label: t('coverageEvents.period'),
            render: (row) => <Text size="sm">{row.periodKey == null ? '—' : periodNameOfKinds(row.periodKey, row.periodKinds)}</Text>,
          },
          {
            key: 'status',
            label: t('coverageEvents.status'),
            render: (row) => <StatusBadge kind="coverage" state={row.status} />,
          },
          {
            key: 'details',
            label: t('coverageEvents.details'),
            sortable: false,
            minWidth: 260,
            // ⚠ The same technique as `errorMessage` in `CollectionRunDetailDrawer`:
            // the envelope (`SourceDataRefused` — key, interval and the nested adapter
            // reason) is resolved in the interface language, the rest — the server text as
            // is, without stacks (FR-6.11).
            render: (row) => (
              <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>
                {row.details == null ? '—' : collectionRunErrorText(row.details, row.periodKinds)}
              </Text>
            ),
          },
          {
            key: 'at',
            label: t('coverageEvents.at'),
            render: (row) => <Timestamp value={row.at} />,
          },
        ]}
        rows={rows}
        rowKey={(row) => String(row.id)}
        isPending={events.isPending}
        error={events.error}
        onRetry={() => void events.refetch()}
        emptyTitle={t('coverageEvents.empty')}
        emptyHint={t('coverageEvents.emptyHint')}
      />

      {events.hasNextPage && (
        <Group justify="center">
          <Button
            variant="default"
            loading={events.isFetchingNextPage}
            onClick={() => void events.fetchNextPage()}
            data-coverage-events-more=""
          >
            {t('coverageEvents.more')}
          </Button>
        </Group>
      )}
    </Stack>
  );
}

/**
 * The filter variant label — the same strings as in the badge (`status.coverage.*`),
 * but with literal `t(...)`: a key from a variable would require an entry in
 * `EndpointCoverageTests.DynamicKeySites`.
 */
function statusFilterLabel(status: CoverageEventStatus): string {
  switch (status) {
    case 'SkippedPointCeiling':
      return t('status.coverage.SkippedPointCeiling');
    case 'SkippedPeriodClosed':
      return t('status.coverage.SkippedPeriodClosed');
    case 'SkippedWriteConflict':
      return t('status.coverage.SkippedWriteConflict');
    case 'SkippedNeedsConfirmation':
      return t('status.coverage.SkippedNeedsConfirmation');
    case 'ConflictKeptManual':
      return t('status.coverage.ConflictKeptManual');
    case 'RegistryDiverged':
      return t('status.coverage.RegistryDiverged');
    case 'RegistryConflictKeptManual':
      return t('status.coverage.RegistryConflictKeptManual');
    case 'RegistrySourceMissing':
      return t('status.coverage.RegistrySourceMissing');
    case 'RegistryElementUnlinked':
      return t('status.coverage.RegistryElementUnlinked');
    case 'RegistryValueRejected':
      return t('status.coverage.RegistryValueRejected');
    case 'RegistryPendingUpdate':
      return t('status.coverage.RegistryPendingUpdate');
    case 'SourceDataRefused':
      return t('status.coverage.SourceDataRefused');
    case 'RegistryAutoCreated':
      return t('status.coverage.RegistryAutoCreated');
    case 'RegistryDeactivated':
      return t('status.coverage.RegistryDeactivated');
    case 'RegistryReactivated':
      return t('status.coverage.RegistryReactivated');
    case 'RegistryRuleViolation':
      return t('status.coverage.RegistryRuleViolation');
    case 'RegistryExternalKeyRelinked':
      return t('status.coverage.RegistryExternalKeyRelinked');
    case 'SkippedDependency':
      return t('status.coverage.SkippedDependency');
    case 'PartialCoverage':
      return t('status.coverage.PartialCoverage');
    case 'SkippedNoData':
      return t('status.coverage.SkippedNoData');
    default:
      return status;
  }
}
