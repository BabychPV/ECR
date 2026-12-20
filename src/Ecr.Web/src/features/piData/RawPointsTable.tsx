import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { useInfiniteQuery } from '@tanstack/react-query';
import { DataTable } from '@/shared/ui/DataTable';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import type { RawPointPage, RawPointView } from './api';

/**
 * Table of raw PI points (`D-463`), newest first, in pages by the server cursor.
 *
 * ⛔ «Show more» reads the NEXT page (keyset by timestamp), not the whole window: a year per minute is
 * half a million rows, and the table holds only what the person has actually scrolled to.
 *
 * ⚠ The number is shown VERBATIM (the `decimal` string from the server, `exact`) without trailing zeros of the storage scale
 * (`decimal(34,16)`): this is the raw source value in ITS unit, and rounding would hide exactly the difference
 * people look here for.
 */
export function RawPointsTable({
  queryKey,
  load,
}: {
  readonly queryKey: readonly unknown[];
  readonly load: (cursor: string | null) => Promise<RawPointPage>;
}): JSX.Element {
  const points = useInfiniteQuery({
    queryKey,
    queryFn: ({ pageParam }: { pageParam: string | null }) => load(pageParam),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last?.nextCursor ?? null,
  });

  const rows: readonly RawPointView[] = (points.data?.pages ?? []).flatMap((page) => page?.items ?? []);

  return (
    <DataTable<RawPointView>
      caption={t('piData.pointsCaption')}
      columns={[
        {
          key: 'timestamp',
          label: t('piData.timestamp'),
          render: (row) => <Timestamp value={row.timestamp} precise />,
        },
        {
          key: 'value',
          label: t('piData.value'),
          num: true,
          exact: true,
          sortValue: (row) => row.valueNumeric ?? row.valueString ?? '',
          render: (row) =>
            row.valueNumeric != null ? (
              exactDecimal(row.valueNumeric)
            ) : (
              <Text span ff="monospace">
                {row.valueString ?? '—'}
              </Text>
            ),
        },
        { key: 'unitCode', label: t('piData.unit'), mono: true, render: (row) => row.unitCode ?? '—' },
        { key: 'quality', label: t('piData.quality'), render: (row) => row.quality ?? '—' },
        {
          key: 'retrievedAt',
          label: t('piData.retrievedAt'),
          render: (row) => <Timestamp value={row.retrievedAt} precise />,
        },
        { key: 'collectionRunId', label: t('piData.run'), mono: true, render: (row) => String(row.collectionRunId) },
      ]}
      rows={rows}
      rowKey={(row) => row.timestamp}
      isPending={points.isPending}
      error={points.error}
      onRetry={() => void points.refetch()}
      emptyTitle={t('piData.pointsEmpty')}
      emptyHint={t('piData.pointsEmptyHint')}
      {...(points.hasNextPage
        ? {
            onShowMore: () => void points.fetchNextPage(),
            showMoreLabel: t('piData.more'),
            isFetchingMore: points.isFetchingNextPage,
          }
        : {})}
    />
  );
}

/** Decimal string without trailing fraction zeros: `12.5000000000000000` → `12.5`, `3.0` → `3`. The value does not change. */
export function exactDecimal(value: string): string {
  return value.includes('.') ? value.replace(/0+$/, '').replace(/\.$/, '') : value;
}
