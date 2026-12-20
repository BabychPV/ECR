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
 * ✎ perf-doc93: the first screen of a large table while the whole slice is being read (HSE401, 6 430 rows: the first rows in ~0.6 s
 * instead of ~2.7 s for the whole slice). DISPLAY only: a read-only grid, without totals, status line, search and paste —
 * all of this appears together with the whole slice in `DocumentGrid` (cache `table-slice`), so it is always computed over ALL rows.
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
