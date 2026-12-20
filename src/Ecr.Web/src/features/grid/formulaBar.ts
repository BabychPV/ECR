import type { TableSliceDto } from '@/api/types';
import { rowDisplayName } from '@/features/permits/history/rowName';
import { cellText } from './cellValue';
import { cellKey } from './permissions';
import type { FocusedCell } from './selection';
import type { TotalsEdit } from './gridTotals';

/**
 * What the formula bar shows for the cell under the cursor (`UI-08`).
 *
 * ⛔ The expression is taken from the slice contract, not made up: `ColumnDto.expression`
 * (UI-25, B4; `Ecr.Application/Documents/Dto/TableSliceDto.cs`). The server returns
 * `null` when there is no formula or at least one reference in it is not visible to the reader —
 * then the formula bar says so directly (`grid.formulaBarNoExpression`), instead of
 * showing plausible text. ✎ 05.11 (HSE401, human "I don't see the formulas"):
 * the field was in the slice but did not reach here - now it is read directly.
 *
 * ⚠ The module is PURE and knows nothing about RevoGrid or React: it picks the cell
 * by indices from the same arrays the grid received as props. There is deliberately no arithmetic
 * "minus the label column" here — the column index is taken from
 * `columns[i].prop`, i.e. from the same description by which RevoGrid numbers
 * the columns; the label column simply has no code in the slice and gives `null`.
 */

/** The cell under the cursor, as the formula bar shows it. */
interface FormulaBarModel {
  readonly rowKey: string;
  /** Row label from the grid model (`rowLabelOf`); without a label — "row N" (`rowDisplayName`), not the technical key. */
  readonly rowLabel: string;
  readonly columnCode: string;
  readonly columnHeader: string;
  /** Column unit designation; `null` — dimensionless. */
  readonly unitSymbol: string | null;
  /** Whether this is a computed cell (`Formula`/`Calculated`). */
  readonly isCalculated: boolean;
  /** Expression text; `null` — unknown (see the module comment). */
  readonly expression: string | null;
  /** Cell value in canonical form; an empty string — not filled. */
  readonly value: string;
  /**
   * ✎ DOCUX (live pass 27.11): what the cell ITSELF shows when the record is not human text (a reference cell
   * `Lookup` stores the record id: "7", while the screen shows "Generator"). `null` — the display matches the record.
   */
  readonly valueLabel: string | null;
}

/** Where the formula bar gets the cell from. */
interface FormulaBarInput {
  readonly slice: TableSliceDto;
  /** The columns the grid received, in the same order in which it numbers them. */
  readonly columns: readonly { readonly prop?: string | number }[];
  /** The row models the grid received (`gridRows`). */
  readonly rows: readonly Record<string, unknown>[];
  /** The name of the model property under which the row label lies. */
  readonly labelProp: string;
  readonly focus: FocusedCell | null;
  /** Unsaved edits of the slice, key — `rowKey:columnCode`. */
  readonly pending?: ReadonlyMap<string, TotalsEdit>;
  /** Expression texts by column code — from outside; empty until the server returns them. */
  readonly expressionByColumnCode?: ReadonlyMap<string, string>;
  /**
   * ✎ DOCUX: showing the cell value by THE SAME rule as the grid cell template (`lookupCellDisplay` for `Lookup`);
   * `null` — the column shows the record as is.
   */
  readonly displayOf?: (columnCode: string, value: unknown) => string | null;
}

/**
 * Type of a column whose cell is computed, not entered.
 *
 * ⚠ The same two names as in `permissions.decide` (`CalculatedCell`) and
 * `cellValue.NumericColumnTypes`: `Formula` — a template expression, `Calculated` —
 * a methodology output. For the operator there is no difference — the cell is not entered.
 */
function isCalculatedColumn(dataType: string): boolean {
  return dataType === 'Formula' || dataType === 'Calculated';
}

/** The row's own label from the grid model; `null` — no label (empty or it is the technical key itself). */
function labelOf(value: unknown, rowKey: string): string | null {
  if (typeof value !== 'string') return null;
  const label = value.trim();
  return label.length === 0 || label === rowKey ? null : label;
}

/**
 * The cell under the cursor; `null` — there is no cursor, it is outside the slice or
 * stands in a service column (row label) that has no code in the slice.
 */
export function formulaBarModel(input: FormulaBarInput): FormulaBarModel | null {
  const { slice, columns, rows, labelProp, focus } = input;
  if (focus === null) return null;

  const columnProp = columns[focus.columnIndex]?.prop;
  if (columnProp === undefined) return null;

  const columnCode = String(columnProp);
  const column = slice.columns.find((candidate) => candidate.code === columnCode);
  if (column === undefined) return null;

  const row = slice.rows[focus.rowIndex];
  const model = rows[focus.rowIndex];
  if (row === undefined || model === undefined) return null;

  // ⚠ An unsaved edit overrides the model: RevoGrid keeps the typed input in its own
  // copy of the row, so `rows` does not yet know about the number just typed, and a formula
  // bar showing the old value of the cell with the cursor is a hint
  // that contradicts what the person has just typed.
  const edit = input.pending?.get(cellKey(row.rowKey, columnCode));
  const value = edit === undefined ? model[columnCode] : edit.value;

  return {
    rowKey: row.rowKey,
    // p3-1110: a dynamic row has no label, and the grid model carries a key instead (hex GUID, `rowLabelOf`) —
    // the line under "Freeze columns" showed "cd2384a26a4b… · Mass Value". Now — the same rule as j6 (`rowDisplayName`).
    rowLabel: labelOf(model[labelProp], row.rowKey) ?? rowDisplayName(slice, row.rowKey),
    columnCode,
    columnHeader: column.header,
    unitSymbol: column.unitSymbol,
    isCalculated: isCalculatedColumn(column.dataType),
    // UI-25 (B4): the expression arrives in the slice (`ColumnDto.expression`; the server returns `null` when there is no formula or
    // a reference in it is not visible to the reader). The explicit map is only an override for tests and future sources.
    expression: input.expressionByColumnCode?.get(columnCode) ?? column.expression ?? null,

    // ⛔ `cellText`, not `cellDisplay`: the formula bar shows the value's RECORD,
    // like Excel's input field — without digit grouping and without padding
    // with zeros to the column scale. The display format stays in the cell itself.
    value: cellText(value),
    valueLabel: labelOfValue(input.displayOf?.(columnCode, value) ?? null, cellText(value)),
  };
}

/** Cell display, if it differs from the record (`Lookup`: the record name instead of the id); otherwise `null`. */
function labelOfValue(display: string | null, text: string): string | null {
  const label = display?.trim() ?? '';
  return label.length === 0 || label === text ? null : label;
}
