import { Suspense, lazy, useState, type JSX } from 'react';
import { Anchor, Button, Group, Modal, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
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

/**
 * Поле дати (`yyyy-MM-dd`) — за `import()` (`D-132`): `@mantine/dates` важить достатньо, щоб рахуватися в бюджет, а
 * діапазон відкриває лише людина з правом інтеграції. ⛔ Не рідне `type="date"` (`D15-09`).
 */
const DateOnlyInput = lazy(async () => ({ default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput }));

/**
 * Сирі точки, з яких складено значення комірки (`D-463`): згорнутий графік періоду й таблиця точок.
 *
 * ⚠ Типово вікно — рівно вікно комірки (для прив'язаної — вікно прив'язки, `D-603`). ✎ D-603: людина з
 * `Integration.View`/`Integration.Manage` може переглянути інший діапазон (до 366 діб) і відкрити тег у «Дані з PI»
 * на тому самому проміжку (`from`/`to` в адресі — хвіст B);
 * без права ні вибору діапазону, ні посилання немає — сервер однаково відповів би `404`.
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
          {t('cellSource.modalHint', { aggregation: source.aggregation ?? '—', period: String(view.windowPeriodKey) })}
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
