import { useMemo, type JSX } from 'react';
import { Stack, Text } from '@mantine/core';
import { RevoGrid } from '@revolist/react-datagrid';
import type { ColumnRegular } from '@revolist/revogrid';
import type { TableSliceDto } from '@/api/types';
import { RevoGridDefaults } from './revoGridDefaults';
import { columnWidth } from './columnWidths';
import { cellDisplay } from './cellValue';
import { gridRows, RowLabelProp } from './gridRowModels';
import { t } from '@/shared/i18n';
import './sliceHeadPreview.css';

/**
 * ✎ perf-doc93: перший екран великої таблиці, поки читається весь зріз (HSE401, 6 430 рядків: перші рядки за ~0,6 с
 * замість ~2,7 с зрізу цілком). Лише ПОКАЗ: сітка тільки для читання, без підсумків, рядка стану, пошуку й вставки —
 * усе це з'являється разом зі зрізом цілком у `DocumentGrid` (кеш `table-slice`), тож завжди рахується по ВСІХ рядках.
 */
export function SliceHeadPreview({ slice, totalRows }: { slice: TableSliceDto; totalRows: number }): JSX.Element {
  const columns = useMemo<ColumnRegular[]>(
    () => [
      { prop: RowLabelProp, name: '', size: 220, readonly: true, pin: 'colPinStart' },
      ...slice.columns.map(
        (column): ColumnRegular => ({
          prop: column.code,
          name: column.header,
          size: columnWidth(undefined, column.widthPx, column.header),
          readonly: true,
        }),
      ),
    ],
    [slice.columns],
  );

  const source = useMemo(() => {
    const byCode = new Map(slice.columns.map((column) => [column.code, column]));
    return gridRows(slice).map((row) => {
      const shown: Record<string, unknown> = { ...row };
      for (const [code, column] of byCode) shown[code] = cellDisplay(row[code], column);
      return shown;
    });
  }, [slice]);

  return (
    <Stack gap="xs" data-slice-head-preview="" aria-busy="true">
      <Text size="sm" c="dimmed" role="status">
        {t('common.loading')} {slice.rows.length} / {totalRows}
      </Text>
      <RevoGrid
        {...RevoGridDefaults}
        theme="compact"
        readonly
        columns={columns}
        source={source}
        className="ecr-slice-head-preview-grid"
      />
    </Stack>
  );
}
