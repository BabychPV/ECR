import { Suspense, useState, type JSX } from 'react';
import { Anchor, Button, Group, Modal, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import {
  fetchCellPoints,
  fetchCellSeries,
  type CellRef,
  type CellSourceItem,
  type CellSourceView,
  type RawSeriesView,
  type RawWindow,
} from './api';
import { MaxRangeDays, dateOf, piDataHref, rangeOfDates } from './cellSourceRange';
import { RawPointsTable } from './RawPointsTable';
import { SeriesChart } from './SeriesChart';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * The date field (`yyyy-MM-dd`) is behind `import()` (`D-132`): `@mantine/dates` weighs enough to count against the budget, and the
 * range is opened only by a person with the integration right. ⛔ Not native `type="date"` (`D15-09`).
 */
const DateOnlyInput = lazyPart(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput }));

/**
 * Raw points the cell value was built from (`D-463`): a collapsed period chart and a points table.
 *
 * ⚠ By default the window is exactly the cell window (for a bound one — the binding window, `D-603`). ✎ D-603: a person with
 * `Integration.View`/`Integration.Manage` can view another range (up to 366 days) and open the tag in «PI data»
 * on the same span (`from`/`to` in the address — tail B);
 * without the right there is neither range choice nor the link — the server would answer `404` anyway.
 */
export function CellSourceModal({
  cell,
  view,
  source,
  onClose,
}: {
  readonly cell: CellRef;
  readonly view: CellSourceView;
  readonly source: CellSourceItem;
  readonly onClose: () => void;
}): JSX.Element {
  const me = useSession();
  const periodName = usePeriodName();
  const canRange = can(me.data, 'Integration.View') || can(me.data, 'Integration.Manage');
  const [range, setRange] = useState<RawWindow | null>(null);

  const key = ['cellSource', cell.documentId, cell.tableInstanceId, cell.rowKey, cell.columnDefId, source.mapId, range] as const;
  const series = useQuery({ queryKey: [...key, 'series'], queryFn: () => fetchCellSeries(cell, source.mapId, range) });
  const initial =
    view.periodFromUtc != null && view.periodToUtc != null ? { fromUtc: view.periodFromUtc, toUtc: view.periodToUtc } : null;

  return (
    <Modal opened onClose={onClose} size="xl" title={t('cellSource.modalTitle', { tag: source.sourcePath })}>
      <Stack gap="md" data-cell-source-modal="">
        <Text size="xs" c="dimmed">
          {t('cellSource.modalHint', { aggregation: source.aggregation ?? '—', period: periodName(view.windowPeriodKey) })}
        </Text>
        {canRange && (
          <Group justify="space-between" align="flex-end">
            <Suspense fallback={null}>
              <RangePicker initial={initial} custom={range !== null} onApply={setRange} onReset={() => setRange(null)} />
            </Suspense>
            <Anchor component={Link} to={piDataHref(source, range ?? initial)} size="sm" data-cell-source-pi-data="">
              {t('cellSource.openInPiData')}
            </Anchor>
          </Group>
        )}
        <AsyncBoundary<RawSeriesView>
          isPending={series.isPending}
          error={series.error}
          data={series.data}
          isEmpty={(data) => data.totalPoints === 0}
          emptyTitle={t('piData.pointsEmpty')}
          emptyHint={t('piData.pointsEmptyHint')}
          onRetry={() => void series.refetch()}
        >
          {(data) => <SeriesChart series={data} unit={source.sourceUnitCode} height={200} />}
        </AsyncBoundary>
        <RawPointsTable
          queryKey={[...key, 'points']}
          load={(cursor) => fetchCellPoints(cell, source.mapId, cursor, range)}
        />
      </Stack>
    </Modal>
  );
}

function RangePicker({
  initial,
  custom,
  onApply,
  onReset,
}: {
  readonly initial: RawWindow | null;
  readonly custom: boolean;
  readonly onApply: (range: RawWindow) => void;
  readonly onReset: () => void;
}): JSX.Element {
  const [from, setFrom] = useState(initial === null ? '' : dateOf(initial.fromUtc, false));
  const [to, setTo] = useState(initial === null ? '' : dateOf(initial.toUtc, true));
  const range = rangeOfDates(from, to);

  return (
    <Stack gap="xs" data-cell-source-range="">
      <Group gap="xs" align="flex-end">
        <DateOnlyInput size="xs" clearable={false} label={t('cellSource.rangeFrom')} value={from} onChange={setFrom} />
        <DateOnlyInput size="xs" clearable={false} label={t('cellSource.rangeTo')} value={to} onChange={setTo} />
        <Button
          size="xs"
          variant="light"
          disabled={range === null}
          onClick={() => {
            if (range !== null) onApply(range);
          }}
          data-cell-source-range-apply=""
        >
          {t('cellSource.rangeApply')}
        </Button>
        {custom && (
          <Button size="xs" variant="subtle" onClick={onReset}>
            {t('cellSource.rangeReset')}
          </Button>
        )}
      </Group>
      <Text size="xs" c={range === null && from !== '' && to !== '' ? 'statusError' : 'dimmed'}>
        {t('cellSource.rangeHint', { maxDays: MaxRangeDays })}
      </Text>
    </Stack>
  );
}
