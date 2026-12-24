import type { ColumnDto, RowDto } from '@/api/types';

/**
 * ✎ B175: default value of an unfilled cell - the template ROW default (`RowDto.defaults`),
 * otherwise the column default (`ColumnDto.defaultValue`, FR-3.8). An empty string in `defaults` means "this row
 * has no column default" (not a `??` emptiness: `''` overrides `defaultValue`). The same rule as on the server
 * (`ColumnDefaultSet.OfRow`): written cell > row default > column default. Display only - not written (D-283).
 */
export function effectiveDefault(
  row: Pick<RowDto, 'defaults'>,
  column: Pick<ColumnDto, 'code' | 'defaultValue'>,
): unknown {
  return row.defaults?.[column.code] ?? column.defaultValue;
}

/**
 * Value of a cell as it is stored, or its default if nobody filled it. `null` under the key is a cell left empty on purpose (02b §6.3):
 * the calculation and the files have no default there, so it is shown empty.
 */
export function storedOrDefault(
  row: Pick<RowDto, 'cells' | 'defaults'>,
  column: Pick<ColumnDto, 'code' | 'defaultValue'>,
): unknown {
  const stored: unknown = row.cells[column.code];

  return (stored === undefined ? effectiveDefault(row, column) : stored) ?? '';
}
