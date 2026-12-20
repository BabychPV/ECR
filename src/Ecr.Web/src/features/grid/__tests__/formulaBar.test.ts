import { describe, expect, it } from 'vitest';
import type { ColumnDto, RowDto, TableSliceDto } from '@/api/types';
import { formulaBarModel } from '../formulaBar';

/**
 * Formula bar (`UI-08`): what exactly is shown for the cell under the cursor.
 *
 * ⛔ Why the expression is PASSED IN from outside rather than taken from the slice — see the header of
 * `formulaBar.ts`: `ColumnDto` has no expression field, and the only route that returns
 * `FormulaDto.expression` is the response to `PUT` of a template version. So both
 * branches are checked here: the expression is known and the expression is unknown.
 *
 * ⚠ The column index is taken from the `columns` array that the grid received — it is what
 * RevoGrid uses to number columns. The row-label column shifts the rest by
 * one, and this is verified by a separate assertion: without such a check the formula bar
 * would show the neighbouring column exactly on the tables that have labels,
 * i.e. on all forms with fixed rows.
 */

function column(overrides: Partial<ColumnDto> = {}): ColumnDto {
  return {
    id: 1,
    code: 'C1',
    header: 'Викиди',
    dataType: 'Decimal',
    ordinal: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    displayFormat: null,
    defaultValue: null,
    lookupRegistryDefId: null,
    unitId: null,
    unitSymbol: null,
    ...overrides,
  };
}

function row(rowKey: string, cells: Record<string, unknown>, label: string | null = null): RowDto {
  return { rowKey, ordinal: 1, rowKind: 'Item', label, rowVersion: '0x01', cells, isOrphaned: false };
}

const Columns = [column({ id: 1, code: 'C1' }), column({ id: 2, code: 'F1', dataType: 'Formula', unitSymbol: 'т' })];

const Slice: TableSliceDto = {
  tableInstanceId: 1,
  periodKey: 202609,
  columns: Columns,
  rows: [row('r1', { C1: '5.0000000000', F1: '12.5' }, 'Діоксид вуглецю')],
  cellPermissions: {},
  cellConfirmations: {},
};

/** Columns as the grid sees them: the service label column is first. */
const GridColumns = [{ prop: '__rowLabel' }, { prop: 'C1' }, { prop: 'F1' }];

/** Row model as `gridRows` builds it. */
const GridRows = [{ __rowKey: 'r1', __rowLabel: 'Діоксид вуглецю', C1: '5.0000000000', F1: '12.5' }];

function ask(
  focus: { rowIndex: number; columnIndex: number } | null,
  extra: Partial<Parameters<typeof formulaBarModel>[0]> = {},
): ReturnType<typeof formulaBarModel> {
  return formulaBarModel({
    slice: Slice,
    columns: GridColumns,
    rows: GridRows,
    labelProp: '__rowLabel',
    focus,
    ...extra,
  });
}

describe('formulaBarModel: комірка під курсором', () => {
  it('без фокуса — нічого: курсора в сітку ще не ставили', () => {
    expect(ask(null)).toBeNull();
  });

  it('колонка підпису рядків комірки не має — рядок формули мовчить', () => {
    // ⚠ The service column is not in `slice.columns`, so its `prop` has no
    // code; showing a "value" for it would mean calling a label data.
    expect(ask({ rowIndex: 0, columnIndex: 0 })).toBeNull();
  });

  it('зсув колонки підпису враховано: індекс 1 — це ПЕРША колонка зрізу', () => {
    /*
     * ⛔ The mutation this catches: `slice.columns[focus.columnIndex]` instead of
     * lookup by `columns[i].prop`. Then index 1 would give `F1` — the neighbouring
     * column — and the formula bar would label the `C1` value with the header
     * "Emissions, t" of the computed column.
     */
    expect(ask({ rowIndex: 0, columnIndex: 1 })?.columnCode).toBe('C1');
    expect(ask({ rowIndex: 0, columnIndex: 2 })?.columnCode).toBe('F1');
  });

  it('фокус поза межами зрізу — нічого, а не перша комірка', () => {
    expect(ask({ rowIndex: 9, columnIndex: 1 })).toBeNull();
    expect(ask({ rowIndex: 0, columnIndex: 9 })).toBeNull();
  });

  it('звичайна комірка: адреса, значення і жодної ознаки обчислюваності', () => {
    const model = ask({ rowIndex: 0, columnIndex: 1 });

    expect(model?.rowLabel).toBe('Діоксид вуглецю');
    expect(model?.columnHeader).toBe('Викиди');
    expect(model?.isCalculated).toBe(false);
    expect(model?.expression).toBeNull();

    // ⛔ `cellText`, not `cellDisplay`: the formula bar shows the RECORD of the
    // value — without digit grouping and without the trailing zeros of the scale.
    expect(model?.value).toBe('5');
  });

  it('обчислювана комірка з ВІДОМИМ виразом показує сам вираз', () => {
    /*
     * ⛔ This is the mutation proof of the requirement "show the formula itself": remove
     * `expression` from the response (or do not pass the map on) — and the assertion
     * fails with `expected null to be 'SUM(C1:C10) * CST.GWP_CO2'`.
     */
    const model = ask(
      { rowIndex: 0, columnIndex: 2 },
      { expressionByColumnCode: new Map([['F1', 'SUM(C1:C10) * CST.GWP_CO2']]) },
    );

    expect(model?.isCalculated).toBe(true);
    expect(model?.expression).toBe('SUM(C1:C10) * CST.GWP_CO2');
  });

  it('вираз береться за КОДОМ колонки, а не «перший-ліпший» із мапи', () => {
    const model = ask({ rowIndex: 0, columnIndex: 2 }, { expressionByColumnCode: new Map([['C1', 'НЕ ТОЙ']]) });

    expect(model?.expression).toBeNull();
  });

  it('обчислювана комірка без виразу лишається обчислюваною — це різні факти', () => {
    // ⚠ "We do not know the expression" does not mean "the cell is ordinary": the
    // `grid.formulaBarNoExpression` label rests exactly on this difference.
    const model = ask({ rowIndex: 0, columnIndex: 2 });

    expect(model?.isCalculated).toBe(true);
    expect(model?.expression).toBeNull();
    expect(model?.unitSymbol).toBe('т');
  });

  it('вираз із зрізу (`ColumnDto.expression`) показується без окремої мапи (HSE401, 05.11)', () => {
    // Mutation: remove `column.expression` in formulaBarModel - red.
    const withExpression: TableSliceDto = {
      ...Slice,
      columns: [column({ code: 'C1', dataType: 'Formula', expression: "REGFIELD([H_POLL], 'COMPONENT')" })],
    };

    const model = formulaBarModel({
      slice: withExpression,
      columns: [{ prop: 'C1' }],
      rows: GridRows,
      labelProp: '__rowLabel',
      focus: { rowIndex: 0, columnIndex: 0 },
    });

    expect(model?.expression).toBe("REGFIELD([H_POLL], 'COMPONENT')");
  });

  it('`Calculated` (вихід методології) — така сама обчислювана комірка, як `Formula`', () => {
    const calculated: TableSliceDto = { ...Slice, columns: [column({ code: 'C1', dataType: 'Calculated' })] };

    const model = formulaBarModel({
      slice: calculated,
      columns: [{ prop: 'C1' }],
      rows: GridRows,
      labelProp: '__rowLabel',
      focus: { rowIndex: 0, columnIndex: 0 },
    });

    expect(model?.isCalculated).toBe(true);
  });

  it('незбережена правка перекриває значення моделі', () => {
    const model = ask(
      { rowIndex: 0, columnIndex: 1 },
      { pending: new Map([['r1:C1', { rowKey: 'r1', columnCode: 'C1', value: '77' }]]) },
    );

    expect(model?.value).toBe('77');
  });

  it('порожня комірка дає порожнє значення, а не `0`', () => {
    const empty: TableSliceDto = { ...Slice, rows: [row('r1', {}, 'Діоксид вуглецю')] };

    const model = formulaBarModel({
      slice: empty,
      columns: GridColumns,
      rows: [{ __rowKey: 'r1', __rowLabel: 'Діоксид вуглецю', C1: '', F1: '' }],
      labelProp: '__rowLabel',
      focus: { rowIndex: 0, columnIndex: 1 },
    });

    expect(model?.value).toBe('');
  });

  it('p3-1110: динамічний рядок без підпису — «row N» (як j6), а не технічний ключ і не порожнеча', () => {
    // ⛔ Mutation: return `String(model[labelProp] ?? row.rowKey)` — under "Freeze columns" the hex GUID is back, red.
    const key = 'cd2384a26a4b4f0e9c1d2b3a4f5e6d7c';
    const unlabelled: TableSliceDto = { ...Slice, rows: [row('r0', { C1: '2' }, 'Labelled'), row(key, { C1: '1' })] };

    for (const model of [{ __rowKey: key, C1: '1' }, { __rowKey: key, __rowLabel: key, C1: '1' }]) {
      const bar = formulaBarModel({
        slice: unlabelled,
        columns: [{ prop: 'C1' }],
        rows: [{ __rowKey: 'r0', __rowLabel: 'Labelled', C1: '2' }, model],
        labelProp: '__rowLabel',
        focus: { rowIndex: 1, columnIndex: 0 },
      });

      expect(bar?.rowLabel).not.toContain('cd2384');
      expect(bar?.rowLabel).toContain('permits.history.rowPosition');
      expect(bar?.rowLabel).toContain('n=2');
    }
  });
});
