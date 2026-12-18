import type { TableSliceDto } from '@/api/types';
import type { BindingMonthColumn, BindingTarget } from './bindingModel';

/*
 * ✎ D-603: «Прив'язати до PI…» з сітки документа — ціль діалогу для виділеної місячної комірки.
 *
 * ⛔ Бюджет чанка сітки (`check-bundle-budget.mjs`): модуль статично імпортує `DocumentGrid`, тож тут лише типи
 * (`import type`) і чисті функції — без React, Mantine і `bindingModel`/`bindingApi` під час виконання.
 */

/** Право дії — те саме, що «Прив'язати до PI…» у вкладці «PI» конструктора (`TemplateVersionPage` → `canManagePiBindings`). */
export const PiBindPermission = 'Integration.Manage';

const NumericTypes: readonly string[] = ['Decimal', 'Int'];
const FormulaTypes: readonly string[] = ['Formula', 'Calculated'];

/** Виділення сітки (індекси СІТКИ: колонка підпису рядка, якщо є, — нульова). */
export interface GridBindingRange {
  readonly fromRow: number;
  readonly toRow: number;
  readonly fromColumn: number;
  readonly toColumn: number;
}

export interface GridBindingInput {
  readonly slice: Pick<TableSliceDto, 'rows' | 'columns' | 'sourceCells'>;
  readonly tableDefId: number;
  /** Код колонки → місяць колонки (`useMonthColumnMonths`); колонки поза ним — не місячні. */
  readonly columnMonths: ReadonlyMap<string, { readonly monthNumber: number }>;
  readonly range: GridBindingRange | null;
  /** Зсув колонки підпису рядка (0 або 1). */
  readonly labelOffset: number;
  readonly rowLabel: (rowKey: string) => string;
}

/** Місячні колонки зрізу (M1..M12) у порядку місяців — те саме, що `monthColumnsOf` для шаблону. */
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
 * Ціль діалогу для ОДНІЄЇ виділеної місячної комірки без прив'язки; інакше `null` (дії немає): кілька комірок,
 * колонка підпису чи не місячна колонка, або комірка вже бере значення з PI (її прив'язку правлять у конструкторі).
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
