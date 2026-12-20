import type { JSX } from 'react';
import { Alert, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { formatNumber } from '@/shared/format';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { CollectionRunStateBadge } from './CollectionRunStateBadge';
import { DetailDrawer } from '@/shared/ui/DetailDrawer';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';
import {
  collectionRunDetailQueryKey,
  getCollectionRunDetail,
  type CollectionRunDetail,
  type CollectionRunView,
} from './collectionRunsApi';
import { collectionRunErrorText } from './collectionRunMessage';
import { t } from '@/shared/i18n';

/**
 * Details of one collection run (ФВ-5.23): the error (if any) and the covered
 * intervals (up to 500, with a truncation banner).
 *
 * ⚠ The heading and the state badge come from the list row (`run`), which the parent has already
 * loaded: the detail (`errorMessage`/`coverage`) is a separate request by
 * `id`, the same split as in `DataSourceDrawer` (the schedules tab
 * loads only on opening, not the drawer heading).
 */
export function CollectionRunDetailDrawer({
  run,
  panelId,
}: {
  readonly run: CollectionRunView;
  readonly panelId: string;
}): JSX.Element {
  const detail = useQuery({
    queryKey: collectionRunDetailQueryKey(run.id),
    queryFn: () => getCollectionRunDetail(run.id),
  });

  return (
    <DetailDrawer
      panelId={panelId}
      title={run.sourceEntityName ?? run.sourceEntityCode}
      subtitle={run.dataSourceCode}
      badge={<CollectionRunStateBadge state={run.status} />}
      closeLabel={t('collectionRuns.closeDetails')}
    >
      <AsyncBoundary<CollectionRunDetail>
        isPending={detail.isPending}
        error={detail.error}
        data={detail.data}
        onRetry={() => void detail.refetch()}
      >
        {(loaded) => <CollectionRunDetailContent run={run} detail={loaded} />}
      </AsyncBoundary>
    </DetailDrawer>
  );
}

function CollectionRunDetailContent({
  run,
  detail,
}: {
  readonly run: CollectionRunView;
  readonly detail: CollectionRunDetail;
}): JSX.Element {
  const items: KeyValueItem[] = [
    { label: t('collectionRuns.range'), value: <RangeValue run={run} /> },
    { label: t('collectionRuns.duration'), value: durationValue(run.durationMs) },
    { label: t('collectionRuns.points'), value: run.pointsRetrieved },
    {
      label: t('collectionRuns.triggeredBy'),
      value: run.triggeredByUserId ?? t('collectionRuns.system'),
    },
  ];

  return (
    <Stack gap="md" data-collection-run-detail="">
      <KeyValue items={items} />

      {/* `D15-06`: the error text only when it EXISTS — `errorMessage` is not
          shown as a "no errors" placeholder on a successful run. */}
      {detail.errorMessage !== null && (
        <Alert color="statusError" title={t('collectionRuns.error')} role="alert">
          <Text size="sm">{collectionRunErrorText(detail.errorMessage)}</Text>
        </Alert>
      )}

      <Stack gap="xs" data-collection-run-coverage="">
        <Text fw={600} size="sm">
          {t('collectionRuns.coverage')}
        </Text>

        {/* ⚠ The truncation banner goes BEFORE the list, not after: the person must know
            BEFORE they start counting intervals that some of them are not shown. */}
        {detail.coverageTruncated && (
          <Alert color="statusWarning" data-coverage-truncated="">
            {t('collectionRuns.coverageTruncated')}
          </Alert>
        )}

        {detail.coverage.length === 0 ? (
          <Text size="sm" c="dimmed">
            {t('collectionRuns.coverageEmpty')}
          </Text>
        ) : (
          <Stack gap="xs" data-coverage-list="">
            {detail.coverage.map((interval, index) => (
              // ⚠ The key is the index: intervals have no server identifier of their own,
              // and the order (ascending) is stable for one
              // run and is not rearranged by the list.
              <Text key={index} size="xs" ff="monospace">
                <Timestamp value={interval.coveredFrom} /> – <Timestamp value={interval.coveredTo} />
              </Text>
            ))}
          </Stack>
        )}
      </Stack>
    </Stack>
  );
}

function RangeValue({ run }: { readonly run: CollectionRunView }): JSX.Element {
  return (
    <>
      <Timestamp value={run.rangeFrom} /> – <Timestamp value={run.rangeTo} />
    </>
  );
}

function durationValue(durationMs: number | null): string | null {
  if (durationMs === null) return null;

  // ✎ U-7 (audit 2026-11, UX-11/D15-09): the number in the interface language ("12,3" in ru/kz), not `toFixed` with a dot.
  return t('collectionRuns.durationSeconds', {
    value: formatNumber(durationMs / 1000, { minimumFractionDigits: 1, maximumFractionDigits: 1 }),
  });
}
