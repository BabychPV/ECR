import type { TableSliceDto } from '@/api/types';
import type { BindingMonthColumn, BindingTarget } from './bindingModel';

/*
 * ✎ D-603: «Bind to PI…» from the document grid — the dialog target for a selected monthly cell.
 *
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the module statically imports `DocumentGrid`, so here only types
 * (`import type`) and pure functions — no React, Mantine, or `bindingModel`/`bindingApi` at run time.
 */

/** The action's right — the same as «Bind to PI…» in the builder's «PI» tab (`TemplateVersionPage` → `canManagePiBindings`). */
export const PiBindPermission = 'Integration.Manage';

const NumericTypes: readonly string[] = ['Decimal', 'Int'];
const FormulaTypes: readonly string[] = ['Formula', 'Calculated'];

/** Grid selection (GRID indexes: the row label column, if present, is zero). */
export interface GridBindingRange {
  readonly fromRow: number;
  readonly toRow: number;
  readonly fromColumn: number;
  readonly toColumn: number;
}

export interface GridBindingInput {
  readonly slice: Pick<TableSliceDto, 'rows' | 'columns' | 'sourceCells'>;
  readonly tableDefId: number;
  /** Column code → column month (`useMonthColumnMonths`); columns outside it are not monthly. */
  readonly columnMonths: ReadonlyMap<string, { readonly monthNumber: number }>;
  readonly range: GridBindingRange | null;
  /** Offset of the row label column (0 or 1). */
  readonly labelOffset: number;
  readonly rowLabel: (rowKey: string) => string;
}

/** Monthly columns of the slice (M1..M12) in month order — the same as `monthColumnsOf` for the template. */
export function sliceMonthColumns(
  columns: TableSliceDto['columns'],
  columnMonths: GridBindingInput['columnMonths'],
): BindingMonthColumn[] {
  const result: BindingMonthColumn[] = [];
  for (const column of columns) {
    const month = columnMonths.get(column.code)?.monthNumber;
    if (month === undefined || month < 1 || month > 12) continue;
    result.push({
      id: column.id,
      code: column.code,
      monthNumber: month,
      isFormula: (column.expression ?? null) !== null || FormulaTypes.includes(column.dataType),
      isNumeric: NumericTypes.includes(column.dataType),
    });
  }

  return result.sort((a, b) => a.monthNumber - b.monthNumber);
}

/**
 * Dialog target for ONE selected monthly cell without a binding; otherwise `null` (no action): several cells,
 * the label column or a non-monthly column, or the cell already takes its value from PI (its binding is edited in the builder).
 */
export function gridBindingTargetOf(input: GridBindingInput): BindingTarget | null {
  const { slice, range } = input;
  if (range === null || range.fromRow !== range.toRow || range.fromColumn !== range.toColumn) return null;

  const row = slice.rows[range.fromRow];
  const column = slice.columns[range.fromColumn - input.labelOffset];
  if (row === undefined || column === undefined || !input.columnMonths.has(column.code)) return null;
  if (slice.sourceCells?.[`${row.rowKey}:${column.code}`] !== undefined) return null;

  const monthColumns = sliceMonthColumns(slice.columns, input.columnMonths);
  if (!monthColumns.some((month) => month.id === column.id)) return null;

  return {
    tableDefId: input.tableDefId,
    rowKey: row.rowKey,
    rowLabel: input.rowLabel(row.rowKey),
    monthColumns,
    columnDefId: column.id,
  };
}
