import type { ColumnDto, RowDto } from '@/api/types';

/**
 * ✎ B175: default value of an unfilled cell - the template ROW default (`RowDto.defaults`),
 * otherwise the column default (`ColumnDto.defaultValue`, ФВ-3.8). An empty string in `defaults` means "this row
 * has no column default" (not a `??` emptiness: `''` overrides `defaultValue`). The same rule as on the server
 * (`ColumnDefaultSet.OfRow`): written cell > row default > column default. Display only - not written (D-283).
 */
export function effectiveDefault(
  row: Pick<RowDto, 'defaults'>,
  column: Pick<ColumnDto, 'code' | 'defaultValue'>,
): unknown {
  return row.defaults?.[column.code] ?? column.defaultValue;
}
