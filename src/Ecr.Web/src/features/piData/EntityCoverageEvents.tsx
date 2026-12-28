import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { useInfiniteQuery } from '@tanstack/react-query';
import { collectionRunErrorText } from '@/features/integration/collectionRunMessage';
import type { CoverageEventView } from '@/features/integration/collectionRunsApi';
import { periodNameOfKinds } from '@/features/documents/documentPeriod';
import { DataTable } from '@/shared/ui/DataTable';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import { fetchEntityCoverageEvents } from './api';

/**
 * Why collected data did not land in documents — coverage journal events of ONE entity (`D-463`), newest first.
 *
 * ⚠ The same server journal and the same badges and envelope expansion as in the `/admin/sources` section
 * (`CoverageEventsPanel`), only filtered by the entity the person is currently viewing.
 */
export function EntityCoverageEvents({
  entityId,
  periodKey = null,
}: {
  readonly entityId: number;
  /** D-465: only events of this period (the «Events» tab — the sync journal for the window period); `null` — all. */
  readonly periodKey?: number | null;
}): JSX.Element {
  const events = useInfiniteQuery({
    queryKey: ['piData', 'coverageEvents', entityId, periodKey],
    queryFn: ({ pageParam }: { pageParam: string | null }) => fetchEntityCoverageEvents(entityId, pageParam, periodKey),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last?.nextCursor ?? null,
  });

  const rows: readonly CoverageEventView[] = (events.data?.pages ?? []).flatMap((page) => page?.items ?? []);

  return (
    <DataTable<CoverageEventView>
      caption={t('piData.eventsTitle')}
      columns={[
        { key: 'periodKey', label: t('coverageEvents.period'), render: (row) => (row.periodKey == null ? '—' : periodNameOfKinds(row.periodKey, row.periodKinds)) },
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
          render: (row) => (
            <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>
              {row.details == null ? '—' : collectionRunErrorText(row.details, row.periodKinds)}
            </Text>
          ),
        },
        { key: 'at', label: t('coverageEvents.at'), render: (row) => <Timestamp value={row.at} /> },
      ]}
      rows={rows}
      rowKey={(row) => String(row.id)}
      isPending={events.isPending}
      error={events.error}
      onRetry={() => void events.refetch()}
      emptyTitle={t('coverageEvents.empty')}
      emptyHint={t('coverageEvents.emptyHint')}
      {...(events.hasNextPage
        ? {
            onShowMore: () => void events.fetchNextPage(),
            showMoreLabel: t('coverageEvents.more'),
            isFetchingMore: events.isFetchingNextPage,
          }
        : {})}
    />
  );
}
