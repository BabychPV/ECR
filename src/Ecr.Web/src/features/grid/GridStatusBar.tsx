import { memo, useDeferredValue, useMemo, type JSX } from 'react';
import { Group, Text } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import type { TotalsEdit } from './gridTotals';
import { useSelectedRange } from './selectionStore';
import { selectionStats } from './selectionStats';

interface GridStatusBarProps {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly slice: TableSliceDto;
  /** Колонки, які отримала сітка (з колонкою підпису, якщо вона є). */
  readonly columns: readonly { readonly prop?: string | number }[];
  /** Моделі рядків, які отримала сітка. */
  readonly rows: readonly Record<string, unknown>[];
  /** Незбережені правки зрізу, ключ — `rowKey:columnCode`. */
  readonly pending?: ReadonlyMap<string, TotalsEdit>;
  /** Сума колонки запиту за ПОКАЗАНИМИ рядками (лише при активному фільтрі): «Σ Назва: 12 of 40 shown». */
  readonly shownSum?: { readonly header: string; readonly sum: string; readonly shown: number; readonly total: number } | null;
}

/**
 * Рядок стану під сіткою (UI-23; макет `screen-document.js`, `.statusbar` /
 * `selstats`): для діапазону з двох і більше чисел — «Average · Count · Sum»,
 * інакше — розмір таблиці.
 *
 * ⚠ Підрахунок відкладено (`useDeferredValue`): рух виділення не чекає на
 * суму великого діапазону, а сама сітка не перемальовується — виділення
 * приходить зі сховища (`selectionStore.ts`), не зі стану `DocumentGrid`.
 *
 * ⚠ Без `aria-live`: читалка не має озвучувати кожен рух курсора (ризик із
 * `UI-ADOPTION-TASKS`, UI-23); рядок читається на вимогу.
 */
function GridStatusBarView(props: GridStatusBarProps): JSX.Element {
  const range = useDeferredValue(useSelectedRange(props.tableInstanceId, props.periodKey));

  // ⛔ C1-05: сума виділення — це прохід по всіх комірках діапазону (до 500×60) з `BigInt`-арифметикою, а тут
  // вона рахувалась на КОЖЕН рендер батька (кожен рух курсора, кожна правка) — навіть коли ні виділення, ні
  // дані не змінились. Тепер — лише при зміні входів.
  const { slice, columns, rows, pending } = props;
  const stats = useMemo(
    () =>
      selectionStats({
        slice,
        columns,
        rows,
        range,
        ...(pending === undefined ? {} : { pending }),
      }),
    [slice, columns, rows, range, pending],
  );

  return (
    <Group
      gap="md"
      justify="flex-end"
      wrap="nowrap"
      px="xs"
      data-testid="grid-status-bar"
    >
      {props.shownSum !== null && props.shownSum !== undefined && (
        <Text size="xs" c="dimmed" data-testid="grid-status-shown-sum">
          {t('grid.query.shownSum', {
            column: props.shownSum.header,
            sum: formatDecimal(props.shownSum.sum) ?? props.shownSum.sum,
            shown: props.shownSum.shown,
            total: props.shownSum.total,
          })}
        </Text>
      )}
      {stats === null ? (
        <Text size="xs" c="dimmed" data-testid="grid-status-size">
          {t('grid.status.size', { rows: props.slice.rows.length, columns: props.slice.columns.length })}
        </Text>
      ) : (
        <>
          <Text size="xs" c="dimmed" data-testid="grid-status-average">
            {t('grid.status.average')} <b>{formatDecimal(stats.average) ?? stats.average}</b>
          </Text>
          <Text size="xs" c="dimmed" data-testid="grid-status-count">
            {t('grid.status.count')} <b>{stats.count}</b>
          </Text>
          <Text size="xs" c="dimmed" data-testid="grid-status-sum">
            {t('grid.status.sum')} <b>{formatDecimal(stats.sum) ?? stats.sum}</b>
          </Text>
        </>
      )}
    </Group>
  );
}

/** Рядок стану; `memo` — перемальовка батька з тими самими входами його не чіпає (C1-05). */
export const GridStatusBar = memo(GridStatusBarView);
